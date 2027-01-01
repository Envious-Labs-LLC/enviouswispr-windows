using System.Buffers.Binary;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnviousWispr.Core.IO;
using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Services.Meetings;

/// <summary>
/// File-backed store for EnviousMeet recordings under <c>&lt;dataDir&gt;/Meetings/&lt;uuid&gt;/</c>,
/// holding crash-safe <c>meeting.json</c>, <c>notes.md</c>, <c>summary.md</c>, comparison candidates,
/// and crash-recovery helpers for interrupted segments.
/// </summary>
public sealed class MeetingStore : IMeetingStore, IDisposable
{
    public const string RecordFileName = "meeting.json";
    public const string NotesFileName = "notes.md";
    public const string SummaryFileName = "summary.md";
    public const string SummaryCandidateFileName = "summary-pending-candidate.json";
    public const string SummaryLineFileName = "summary-line.json";
    public const string ProgressFileName = "transcript-progress.json";
    public const string CallSpeakersFileName = "call-speakers.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly string[] AudioFilePatterns = ["*.wav", "*.wav.partial"];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<Guid> _deletedIds = [];
    private bool _disposed;

    public MeetingStore(string meetingsRootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(meetingsRootDirectory);
        MeetingsRootDirectory = Path.GetFullPath(meetingsRootDirectory);
    }

    public string MeetingsRootDirectory { get; }

    public string GetMeetingDirectory(Guid meetingId)
    {
        if (meetingId == Guid.Empty)
        {
            throw new ArgumentException("Meeting ID must not be empty.", nameof(meetingId));
        }

        return Path.Combine(MeetingsRootDirectory, meetingId.ToString("D"));
    }

    public async Task<IReadOnlyList<MeetingRecord>> LoadAllAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return LoadAllCore();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MeetingRecord?> TryGetAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (meetingId == Guid.Empty)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_deletedIds.Contains(meetingId))
            {
                return null;
            }

            var record = TryReadRecordCore(GetMeetingDirectory(meetingId));
            return record is { DeletionRequested: false } ? record : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveRecordAsync(MeetingRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SaveRecordCore(record);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MeetingRecord?> UpdateAsync(
        Guid meetingId,
        Func<MeetingRecord, MeetingRecord?> change,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_deletedIds.Contains(meetingId) ||
                TryReadRecordCore(GetMeetingDirectory(meetingId)) is not { DeletionRequested: false } record ||
                change(record) is not { } updated)
            {
                return null;
            }

            return SaveRecordCore(updated) ? updated : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The saved notes, or empty when there are none. Notes that are there and cannot be read throw.</summary>
    public async Task<string> LoadNotesAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (meetingId == Guid.Empty)
        {
            return string.Empty;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // ONLY NOT FOUND IS EMPTY (#644): notes shown as empty would be replaced by the next typed letter.
            return File.ReadAllText(Path.Combine(GetMeetingDirectory(meetingId), NotesFileName), Encoding.UTF8);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return string.Empty;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> SaveNotesAsync(Guid meetingId, string notes, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(notes);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = GetMeetingDirectory(meetingId);
            if (_deletedIds.Contains(meetingId) || TryReadRecordCore(directory) is not { DeletionRequested: false } record)
            {
                return 0;
            }

            Directory.CreateDirectory(directory);
            var notesPath = Path.Combine(directory, NotesFileName);
            var existing = ReadTextIfPresent(notesPath);
            if (string.Equals(existing, notes, StringComparison.Ordinal))
            {
                return record.NotesRevision;
            }

            _ = AtomicFileWriter.WriteText(notesPath, notes, flushToDisk: true);
            var updated = record with { NotesRevision = record.NotesRevision + 1 };
            SaveRecordCore(updated);
            return updated.NotesRevision;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> LoadSummaryAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (meetingId == Guid.Empty)
        {
            return string.Empty;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return ReadTextIfPresent(Path.Combine(GetMeetingDirectory(meetingId), SummaryFileName));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> TryLoadSummaryAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (meetingId == Guid.Empty)
        {
            return string.Empty;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return File.ReadAllText(Path.Combine(GetMeetingDirectory(meetingId), SummaryFileName), Encoding.UTF8);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveSummaryAsync(Guid meetingId, string summary, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(summary);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = GetMeetingDirectory(meetingId);
            if (_deletedIds.Contains(meetingId) || TryReadRecordCore(directory) is not { DeletionRequested: false })
            {
                return;
            }

            Directory.CreateDirectory(directory);
            _ = AtomicFileWriter.WriteText(Path.Combine(directory, SummaryFileName), summary, flushToDisk: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> SetActionItemAsync(
        Guid meetingId,
        string shownSummary,
        int line,
        bool done,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(shownSummary);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = GetMeetingDirectory(meetingId);
            var path = Path.Combine(directory, SummaryFileName);
            if (_deletedIds.Contains(meetingId) || TryReadRecordCore(directory) is not { DeletionRequested: false } ||
                !File.Exists(path))
            {
                return null;
            }

            // Read as the page reads it and written back as it was: an editor may have added a mark or saved UTF-16.
            var bytes = File.ReadAllBytes(path);
            using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false), true);
            var written = reader.ReadToEnd();
            var encoding = reader.CurrentEncoding;
            if (!string.Equals(written, shownSummary, StringComparison.Ordinal) ||
                MeetingActionItems.Set(shownSummary, line, done) is not { } ticked)
            {
                return null;
            }

            KeepLineThroughTicks(directory, shownSummary);
            var mark = bytes.AsSpan().StartsWith(encoding.Preamble) ? encoding.Preamble.Length : 0;
            _ = AtomicFileWriter.WriteBytes(
                path,
                [.. bytes.AsSpan(0, mark), .. encoding.GetBytes(ticked)],
                flushToDisk: true);
            return ticked;
        }
        finally
        {
            _gate.Release();
        }
    }

    // A line kept before ticks has the marks in its fingerprint: the first tick would hide it (#911).
    private static void KeepLineThroughTicks(string directory, string summary)
    {
        var path = Path.Combine(directory, SummaryLineFileName);
        try
        {
            if (File.Exists(path) &&
                JsonSerializer.Deserialize<SummaryLine>(ReadTextIfPresent(path), SerializerOptions) is
                    { Text: { } words } kept &&
                kept.SummaryHash == HashOfWritten(summary) && kept.SummaryHash != HashOf(summary))
            {
                _ = AtomicFileWriter.WriteText(
                    path,
                    JsonSerializer.Serialize(new SummaryLine(words, HashOf(summary)), SerializerOptions),
                    flushToDisk: true);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException or JsonException)
        {
            // The line is an extra: it must not fail the tick.
        }
    }

    // Its own file, so that a History page learns from one look that a meeting has none, and reads nothing more.
    public async Task<string?> LoadSummaryLineAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (meetingId == Guid.Empty)
        {
            return null;
        }

        var directory = GetMeetingDirectory(meetingId);
        var path = Path.Combine(directory, SummaryLineFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var line = JsonSerializer.Deserialize<SummaryLine>(ReadTextIfPresent(path), SerializerOptions);
            if (line is not { Text: { Length: > 0 } text })
            {
                return null;
            }

            var summary = ReadTextIfPresent(Path.Combine(directory, SummaryFileName));
            // The second is how a line was kept before ticks (#911).
            return line.SummaryHash == HashOf(summary) || line.SummaryHash == HashOfWritten(summary) ? text : null;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> SaveSummaryLineAsync(
        Guid meetingId,
        string? line,
        string summary,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(summary);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = GetMeetingDirectory(meetingId);
            if (_deletedIds.Contains(meetingId) || TryReadRecordCore(directory) is not { DeletionRequested: false })
            {
                return false;
            }

            // What is on the disk, not what was asked for: a summary that could not be written gets no line.
            var saved = HashOf(ReadTextIfPresent(Path.Combine(directory, SummaryFileName)));
            var path = Path.Combine(directory, SummaryLineFileName);
            if (string.IsNullOrWhiteSpace(line) || saved != HashOf(summary))
            {
                var had = File.Exists(path);
                TryDeleteFileQuietly(path);
                return had;
            }

            try
            {
                return AtomicFileWriter.WriteText(
                    path,
                    JsonSerializer.Serialize(new SummaryLine(line, saved), SerializerOptions),
                    flushToDisk: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                // The line is an extra: its file held by something else must not fail the summary, and "Keep new"
                // has nothing that would catch it. Without the line the card shows the meeting's words.
                TryDeleteFileQuietly(path);
                return true;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // Ticks, line ends and the space around a summary do not make it another one.
    private static string HashOf(string summary) => HashOfWritten(MeetingActionItems.WithoutMarks(summary));

    private static string HashOfWritten(string summary) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        summary.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim())));

    private sealed record SummaryLine(string Text, string SummaryHash);

    public async Task<MeetingSummaryCandidate?> LoadSummaryCandidateAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (meetingId == Guid.Empty)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = Path.Combine(GetMeetingDirectory(meetingId), SummaryCandidateFileName);
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                return JsonSerializer.Deserialize<MeetingSummaryCandidate>(json, SerializerOptions);
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or SecurityException)
            {
                return null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveSummaryCandidateAsync(
        Guid meetingId,
        MeetingSummaryCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(candidate);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = GetMeetingDirectory(meetingId);
            if (_deletedIds.Contains(meetingId) || TryReadRecordCore(directory) is not { DeletionRequested: false })
            {
                return;
            }

            Directory.CreateDirectory(directory);
            var json = JsonSerializer.Serialize(candidate, SerializerOptions);
            _ = AtomicFileWriter.WriteText(Path.Combine(directory, SummaryCandidateFileName), json, flushToDisk: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearSummaryCandidateAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (meetingId == Guid.Empty)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TryDeleteFileQuietly(Path.Combine(GetMeetingDirectory(meetingId), SummaryCandidateFileName));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MeetingTranscriptProgress?> LoadProgressAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = ReadTextIfPresent(Path.Combine(GetMeetingDirectory(meetingId), ProgressFileName));
            return json.Length == 0 ? null : JsonSerializer.Deserialize<MeetingTranscriptProgress>(json, SerializerOptions);
        }
        catch (JsonException)
        {
            // A damaged note of finished pieces costs only the time to do them again.
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveProgressAsync(
        Guid meetingId,
        MeetingTranscriptProgress progress,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(progress);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = GetMeetingDirectory(meetingId);
            if (_deletedIds.Contains(meetingId) || TryReadRecordCore(directory) is not { DeletionRequested: false, AudioKept: true })
            {
                return;
            }

            var json = JsonSerializer.Serialize(progress, SerializerOptions);
            _ = AtomicFileWriter.WriteText(Path.Combine(directory, ProgressFileName), json, flushToDisk: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearProgressAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TryDeleteFileQuietly(Path.Combine(GetMeetingDirectory(meetingId), ProgressFileName));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CallSpeakerLog?> LoadCallSpeakersAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = GetMeetingDirectory(meetingId);
            var path = Path.Combine(directory, CallSpeakersFileName);
            // Deleted with the audio: a file that another program held open at that moment is not read afterwards.
            if (_deletedIds.Contains(meetingId) || !File.Exists(path) ||
                TryReadRecordCore(directory) is not { DeletionRequested: false, AudioKept: true })
            {
                return null;
            }

            var log = JsonSerializer.Deserialize<CallSpeakerLog>(File.ReadAllText(path), SerializerOptions);
            return log is { Names: not null, Sightings: not null, FormatVersion: 1 } ? log : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Names are an extra: a file that cannot be read leaves the speakers numbered.
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveCallSpeakersAsync(
        Guid meetingId,
        CallSpeakerLog log,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(log);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = GetMeetingDirectory(meetingId);
            if (_deletedIds.Contains(meetingId) || TryReadRecordCore(directory) is not { DeletionRequested: false, AudioKept: true })
            {
                return;
            }

            var json = JsonSerializer.Serialize(log, SerializerOptions);
            _ = AtomicFileWriter.WriteText(Path.Combine(directory, CallSpeakersFileName), json, flushToDisk: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAudioAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (meetingId == Guid.Empty)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = GetMeetingDirectory(meetingId);
            if (_deletedIds.Contains(meetingId))
            {
                return;
            }

            if (Directory.Exists(directory))
            {
                DeleteAudioFilesInDirectory(directory);
                TryDeleteFileQuietly(Path.Combine(directory, ProgressFileName));
                TryDeleteFileQuietly(Path.Combine(directory, CallSpeakersFileName));
            }

            if (TryReadRecordCore(directory) is { DeletionRequested: false } record)
            {
                SaveRecordCore(record with { AudioKept = false });
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteMeetingAsync(Guid meetingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (meetingId == Guid.Empty)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _deletedIds.Add(meetingId);
            var directory = GetMeetingDirectory(meetingId);
            if (!Directory.Exists(directory))
            {
                return;
            }

            if (TryReadRecordCore(directory) is { } existing && !existing.DeletionRequested)
            {
                SaveRecordCore(existing with { DeletionRequested = true });
            }

            TryDeleteDirectoryQuietly(directory);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Scans meeting directories on startup: finishes any interrupted deletions marked with
    /// <see cref="MeetingRecord.DeletionRequested"/>, repairs interrupted <c>.wav.partial</c>
    /// headers back to playable <c>.wav</c> segments, and promotes interrupted recordings into
    /// queued final passes.
    /// </summary>
    public async Task<IReadOnlyList<MeetingRecord>> RecoverInterruptedOnLaunchAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(MeetingsRootDirectory))
            {
                return [];
            }

            var toQueue = new List<MeetingRecord>();
            foreach (var directory in Directory.EnumerateDirectories(MeetingsRootDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folderName = Path.GetFileName(directory);
                if (!Guid.TryParse(folderName, out var folderId) || folderId == Guid.Empty)
                {
                    continue;
                }

                var record = TryReadRecordCore(directory);
                if (record is null || record.FormatVersion > MeetingRecord.CurrentFormatVersion)
                {
                    continue;
                }

                if (record.DeletionRequested)
                {
                    _deletedIds.Add(folderId);
                    TryDeleteDirectoryQuietly(directory);
                    continue;
                }

                if (record.State is not (MeetingLifecycleState.Recording or MeetingLifecycleState.Stopping or MeetingLifecycleState.Interrupted or MeetingLifecycleState.Queued or MeetingLifecycleState.Processing))
                {
                    continue;
                }

                if (record.AudioKept)
                {
                    FinalizeOrphanedPartialSegments(directory);
                }

                var (micSegments, systemSegments) = record.AudioKept
                    ? ScanCommittedSegmentsFromDisk(directory)
                    : (record.MicSegments, record.SystemSegments);
                var hasAudio = record.AudioKept && (micSegments.Count > 0 || systemSegments.Count > 0);
                var wasRecording = record.State is MeetingLifecycleState.Recording or MeetingLifecycleState.Stopping;
                // One still waiting for its words goes to the pass even with its audio gone: the pass says it
                // failed, where "finished" would be untrue.
                var nextState = hasAudio || record.State is MeetingLifecycleState.Queued or MeetingLifecycleState.Processing
                    ? MeetingLifecycleState.Queued
                    : MeetingLifecycleState.Ready;

                var updated = record with
                {
                    EndedAtUtc = record.EndedAtUtc ?? nowUtc,
                    State = nextState,
                    WasInterrupted = record.WasInterrupted || wasRecording,
                    MicStatus = micSegments.Count > 0 ? MeetingTrackStatus.Captured : record.MicStatus,
                    SystemStatus = systemSegments.Count > 0 ? MeetingTrackStatus.Captured : record.SystemStatus,
                    MicSegments = micSegments,
                    SystemSegments = systemSegments,
                    MissingParts = EndedAtNextSound(record.MissingParts, micSegments, systemSegments),
                };
                SaveRecordCore(updated);
                if (nextState == MeetingLifecycleState.Queued)
                {
                    toQueue.Add(updated);
                }
            }

            return toQueue;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// After a crash nobody wrote down when a missing stretch ended: it ended where that side's next saved sound
    /// starts, and with none it runs to the end.
    /// </summary>
    private static MeetingMissingPart[]? EndedAtNextSound(
        IReadOnlyList<MeetingMissingPart>? parts,
        IReadOnlyList<MeetingSegmentInfo> micSegments,
        IReadOnlyList<MeetingSegmentInfo> systemSegments) =>
        parts is null
            ? null
            :
            [
                .. parts.Select(part => part.ToMs is not null
                    ? part
                    : part with
                    {
                        ToMs = (part.Track == MeetingTrackKind.Microphone ? micSegments : systemSegments)
                            .Where(segment => segment.StartMs >= part.FromMs)
                            .Min(static segment => (long?)segment.StartMs),
                    }),
            ];

    public static void FinalizeOrphanedPartialSegments(string meetingDirectory)
    {
        if (string.IsNullOrWhiteSpace(meetingDirectory) || !Directory.Exists(meetingDirectory))
        {
            return;
        }

        Span<byte> sizeBytes = stackalloc byte[4];
        foreach (var partialPath in Directory.EnumerateFiles(meetingDirectory, "*.wav.partial"))
        {
            var fileName = Path.GetFileName(partialPath);
            if (!MeetingAudioFormat.TryParseSegmentFileName(fileName, out var track, out var index, out var startMs, out var isPartial) || !isPartial)
            {
                continue;
            }

            try
            {
                var length = new FileInfo(partialPath).Length;
                if (length <= MeetingAudioFormat.WavHeaderBytes)
                {
                    TryDeleteFileQuietly(partialPath);
                    continue;
                }

                var pcmBytes = (int)Math.Min(int.MaxValue - MeetingAudioFormat.WavHeaderBytes, length - MeetingAudioFormat.WavHeaderBytes);
                pcmBytes -= pcmBytes % MeetingAudioFormat.BytesPerSample;
                if (pcmBytes <= 0)
                {
                    TryDeleteFileQuietly(partialPath);
                    continue;
                }

                using (var stream = new FileStream(partialPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var expectedLength = (long)MeetingAudioFormat.WavHeaderBytes + pcmBytes;
                    if (stream.Length != expectedLength)
                    {
                        stream.SetLength(expectedLength);
                    }

                    BinaryPrimitives.WriteInt32LittleEndian(sizeBytes, 36 + pcmBytes);
                    stream.Position = 4;
                    stream.Write(sizeBytes);

                    BinaryPrimitives.WriteInt32LittleEndian(sizeBytes, pcmBytes);
                    stream.Position = 40;
                    stream.Write(sizeBytes);
                    stream.Flush(flushToDisk: true);
                }

                var finalName = MeetingAudioFormat.FormatSegmentFileName(track, index, startMs, partial: false);
                var finalPath = Path.Combine(meetingDirectory, finalName);
                File.Move(partialPath, finalPath, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }
    }

    public static (IReadOnlyList<MeetingSegmentInfo> MicSegments, IReadOnlyList<MeetingSegmentInfo> SystemSegments) ScanCommittedSegmentsFromDisk(
        string meetingDirectory)
    {
        if (string.IsNullOrWhiteSpace(meetingDirectory) || !Directory.Exists(meetingDirectory))
        {
            return ([], []);
        }

        var mic = new List<MeetingSegmentInfo>();
        var system = new List<MeetingSegmentInfo>();
        foreach (var path in Directory.EnumerateFiles(meetingDirectory, "*.wav"))
        {
            var fileName = Path.GetFileName(path);
            if (!MeetingAudioFormat.TryParseSegmentFileName(fileName, out var track, out var index, out var startMs, out var isPartial) || isPartial)
            {
                continue;
            }

            long length;
            try
            {
                length = new FileInfo(path).Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                continue;
            }

            if (length <= MeetingAudioFormat.WavHeaderBytes)
            {
                continue;
            }

            var frameCount = (length - MeetingAudioFormat.WavHeaderBytes) / MeetingAudioFormat.BytesPerSample;
            var info = new MeetingSegmentInfo(index, fileName, startMs, frameCount);
            if (track == MeetingTrackKind.Microphone)
            {
                mic.Add(info);
            }
            else
            {
                system.Add(info);
            }
        }

        mic.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        system.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        return (mic, system);
    }

    private List<MeetingRecord> LoadAllCore()
    {
        if (!Directory.Exists(MeetingsRootDirectory))
        {
            return [];
        }

        var records = new List<MeetingRecord>();
        foreach (var directory in Directory.EnumerateDirectories(MeetingsRootDirectory))
        {
            if (TryReadRecordCore(directory) is { DeletionRequested: false } record)
            {
                records.Add(record);
            }
        }

        records.Sort(static (a, b) => b.CreatedAtUtc.CompareTo(a.CreatedAtUtc));
        return records;
    }

    private static MeetingRecord? TryReadRecordCore(string meetingDirectory)
    {
        var path = Path.Combine(meetingDirectory, RecordFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var record = JsonSerializer.Deserialize<MeetingRecord>(json, SerializerOptions);
            if (record is null || record.Id == Guid.Empty)
            {
                return null;
            }

            // A record from before the flag does not say who named it. A name worded as the app words a call could
            // be either, so it counts as the person's and is never shown in other words.
            return !record.HasCustomTitle && !json.Contains("\"hasCustomTitle\"", StringComparison.Ordinal) && MeetingShownText.IsInTheAppsWords(record)
                ? record with { HasCustomTitle = true }
                : record;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    private bool SaveRecordCore(MeetingRecord record)
    {
        if (record.FormatVersion > MeetingRecord.CurrentFormatVersion)
        {
            return false;
        }

        var directory = GetMeetingDirectory(record.Id);
        if (!record.DeletionRequested &&
            (_deletedIds.Contains(record.Id) || TryReadRecordCore(directory) is { DeletionRequested: true }))
        {
            _deletedIds.Add(record.Id);
            return false;
        }

        Directory.CreateDirectory(directory);
        var recordPath = Path.Combine(directory, RecordFileName);
        var startsNow = record.State == MeetingLifecycleState.Recording && !File.Exists(recordPath);
        var json = JsonSerializer.Serialize(record, SerializerOptions);
        var written = AtomicFileWriter.WriteText(recordPath, json, flushToDisk: true);
        if (startsNow)
        {
            // Made while there is room: a disk that fills during the meeting can still rename it.
            SetHistoryMark(record.Id, MeetingHistoryMark.NeverListed);
        }

        return written;
    }

    public MeetingHistoryMark ReadHistoryMark(Guid meetingId)
    {
        var directory = GetMeetingDirectory(meetingId);
        return Enum.GetValues<MeetingHistoryMark>()
            .FirstOrDefault(mark => mark != MeetingHistoryMark.None && File.Exists(HistoryMarkPath(directory, mark)));
    }

    public void SetHistoryMark(Guid meetingId, MeetingHistoryMark mark)
    {
        var directory = GetMeetingDirectory(meetingId);
        var current = ReadHistoryMark(meetingId);
        if (mark == MeetingHistoryMark.None || mark == current)
        {
            return;
        }

        try
        {
            if (current == MeetingHistoryMark.None)
            {
                File.Create(HistoryMarkPath(directory, mark)).Dispose();
            }
            else
            {
                File.Move(HistoryMarkPath(directory, current), HistoryMarkPath(directory, mark), overwrite: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A folder that is gone or cannot be written keeps what it had.
        }
    }

    private static string HistoryMarkPath(string directory, MeetingHistoryMark mark) =>
        Path.Combine(directory, $"history.{mark}");

    private static void DeleteAudioFilesInDirectory(string directory)
    {
        foreach (var pattern in AudioFilePatterns)
        {
            foreach (var file in Directory.EnumerateFiles(directory, pattern))
            {
                TryDeleteFileQuietly(file);
            }
        }
    }

    private static string ReadTextIfPresent(string path)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return string.Empty;
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }

    private static void TryDeleteDirectoryQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gate.Dispose();
    }
}
