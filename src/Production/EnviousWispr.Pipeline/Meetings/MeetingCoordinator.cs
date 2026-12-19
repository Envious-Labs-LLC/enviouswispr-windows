using System.Collections.Concurrent;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Pipeline.Meetings;

public sealed record MeetingCoordinatorEnvironment(
    IMeetingRecorder Recorder,
    IMeetingStore Store,
    IHistoryStore HistoryStore,
    IRuntimeResourceAdmission ResourceAdmission,
    Func<ITranscriptionEngine?> GetTranscriptionEngine,
    Func<FinalAsrEngine> GetFinalEngine,
    Func<AudioDeviceId?> GetPreferredMicrophoneId,
    Func<IReadOnlyList<CustomWordEntry>> GetCustomWords,
    Func<string, float[]?> ReadMono16KhzWav,
    Func<bool> IsDictationActive,
    Func<CancellationToken> GetBackgroundPreemptionToken,
    Func<int> GetHistoryRetentionDays,
    TimeProvider? TimeProvider = null);

public sealed record MeetingStartResult(
    bool Succeeded,
    MeetingRecord? Record = null,
    string? ErrorMessage = null);

public sealed record MeetingStopResult(
    bool Succeeded,
    MeetingRecord? Record = null,
    bool UsedMicOnlyFallback = false,
    string? ErrorMessage = null);

/// <summary>
/// Single runtime owner for EnviousMeet capture, launch crash recovery, dictation-first
/// final transcription passes, Custom Words post-correction, and History linkage.
/// </summary>
public sealed class MeetingCoordinator : IAsyncDisposable
{
    private const string PendingTranscriptPlaceholder = "Transcribing meeting...";
    private const string EmptyTranscriptPlaceholder = "No speech captured during meeting.";

    private readonly MeetingCoordinatorEnvironment _env;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly SemaphoreSlim _workerGate = new(1, 1);
    private readonly ConcurrentQueue<Guid> _pendingQueue = new();
    private readonly HashSet<Guid> _enqueuedIds = [];
    private readonly object _queueLock = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private IMeetingRecordingSession? _activeSession;
    private MeetingRecord? _activeRecord;
    private Task _processingTail = Task.CompletedTask;
    private int _isDictationYieldDelayMs = 150;
    private bool _disposed;

    public MeetingCoordinator(MeetingCoordinatorEnvironment environment)
    {
        _env = environment ?? throw new ArgumentNullException(nameof(environment));
        _timeProvider = environment.TimeProvider ?? TimeProvider.System;
    }

    public event Action? StateChanged;

    public event Action<Guid>? MeetingUpdated;

    public bool IsRecording => _activeSession is not null;

    public Guid? ActiveMeetingId => _activeRecord?.Id;

    public DateTimeOffset? ActiveStartedAtUtc => _activeRecord?.CreatedAtUtc;

    public bool ActiveUsedMicOnlyFallback => _activeSession?.UsedMicOnlyFallback ?? false;

    internal int DictationYieldPollDelayMs
    {
        get => _isDictationYieldDelayMs;
        set => _isDictationYieldDelayMs = Math.Max(10, value);
    }

    internal async Task AttachSyntheticActiveSessionForUatAsync(
        MeetingRecord record,
        IMeetingRecordingSession syntheticSession,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(syntheticSession);
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _env.Store.SaveRecordAsync(record, cancellationToken).ConfigureAwait(false);
            _activeRecord = record;
            _activeSession = syntheticSession;
        }
        finally
        {
            _sessionGate.Release();
        }

        NotifyStateChanged();
    }

    public TimeSpan ActiveElapsed =>
        _activeRecord is { State: MeetingLifecycleState.Recording } active
            ? MaxZero(_timeProvider.GetUtcNow() - active.CreatedAtUtc)
            : TimeSpan.Zero;

    public Task<MeetingStartResult> StartMeetingAsync(
        string? initialTitle = null,
        CancellationToken cancellationToken = default) =>
        StartMeetingAsync(captureSystemAudio: true, initialTitle, cancellationToken);

    public async Task<MeetingStartResult> StartMeetingAsync(
        bool captureSystemAudio,
        string? initialTitle = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeSession is not null)
            {
                return new MeetingStartResult(false, _activeRecord, "A meeting is already recording.");
            }

            var meetingId = Guid.NewGuid();
            var historyId = Guid.NewGuid();
            var now = _timeProvider.GetUtcNow();
            var directory = _env.Store.GetMeetingDirectory(meetingId);
            var engine = _env.GetFinalEngine();

            var record = MeetingRecord.CreateNew(
                meetingId,
                historyId,
                now,
                engine,
                string.IsNullOrWhiteSpace(initialTitle) ? null : initialTitle.Trim());
            await _env.Store.SaveRecordAsync(record, cancellationToken).ConfigureAwait(false);

            IMeetingRecordingSession session;
            try
            {
                session = await _env.Recorder.StartAsync(
                    new MeetingStartOptions(
                        meetingId,
                        directory,
                        _env.GetPreferredMicrophoneId(),
                        captureSystemAudio),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await _env.Store.DeleteMeetingAsync(meetingId, CancellationToken.None).ConfigureAwait(false);
                return new MeetingStartResult(false, ErrorMessage: "Could not start microphone capture for the meeting.");
            }

            record = record with
            {
                MicStatus = session.MicStatus,
                SystemStatus = session.SystemStatus,
            };
            await _env.Store.SaveRecordAsync(record, cancellationToken).ConfigureAwait(false);

            _activeSession = session;
            _activeRecord = record;
            NotifyStateChanged();
            return new MeetingStartResult(true, record);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task<MeetingStopResult> StopMeetingAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        MeetingRecord? finalRecord;
        bool usedMicOnlyFallback;

        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = _activeSession;
            var record = _activeRecord;
            if (session is null || record is null)
            {
                return new MeetingStopResult(false, ErrorMessage: "No meeting recording is currently active.");
            }

            _activeSession = null;
            _activeRecord = null;
            NotifyStateChanged();

            var stoppingRecord = record with
            {
                State = MeetingLifecycleState.Stopping,
                EndedAtUtc = _timeProvider.GetUtcNow(),
            };
            await _env.Store.SaveRecordAsync(stoppingRecord, cancellationToken).ConfigureAwait(false);

            var stopResult = await session.StopAsync(cancellationToken).ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
            usedMicOnlyFallback = stopResult.UsedMicOnlyFallback;

            var hasAudio = stopResult.MicSegments.Count > 0 || stopResult.SystemSegments.Count > 0;
            finalRecord = stoppingRecord with
            {
                State = hasAudio ? MeetingLifecycleState.Queued : MeetingLifecycleState.Ready,
                MicStatus = stopResult.MicStatus,
                SystemStatus = stopResult.SystemStatus,
                MicSegments = stopResult.MicSegments,
                SystemSegments = stopResult.SystemSegments,
                TotalDurationMs = stopResult.TotalDurationMs,
                TranscriptText = hasAudio ? string.Empty : string.Empty,
            };
            await _env.Store.SaveRecordAsync(finalRecord, cancellationToken).ConfigureAwait(false);
            await UpsertHistoryEntryAsync(finalRecord, cancellationToken).ConfigureAwait(false);
            MeetingUpdated?.Invoke(finalRecord.Id);

            if (hasAudio)
            {
                EnqueueFinalPassLocked(finalRecord.Id);
            }
        }
        finally
        {
            _sessionGate.Release();
        }

        return new MeetingStopResult(true, finalRecord, usedMicOnlyFallback);
    }

    public async Task<IReadOnlyList<MeetingRecord>> RecoverInterruptedMeetingsAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var itemsToQueue = await _env.Store
            .RecoverInterruptedOnLaunchAsync(_timeProvider.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);

        if (itemsToQueue.Count == 0)
        {
            var all = await _env.Store.LoadAllAsync(cancellationToken).ConfigureAwait(false);
            var queued = all
                .Where(r => r.State is MeetingLifecycleState.Interrupted or MeetingLifecycleState.Queued or MeetingLifecycleState.Processing)
                .ToList();
            foreach (var item in queued)
            {
                if (item.HasAudioSegments)
                {
                    EnqueueFinalPassLocked(item.Id);
                }
            }

            return queued;
        }

        foreach (var item in itemsToQueue)
        {
            await UpsertHistoryEntryAsync(item, cancellationToken).ConfigureAwait(false);
            EnqueueFinalPassLocked(item.Id);
            MeetingUpdated?.Invoke(item.Id);
        }

        return itemsToQueue;
    }

    public async Task<bool> TranscribeAgainAsync(
        Guid meetingId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var record = await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (record is null || !record.HasAudioSegments || record.State == MeetingLifecycleState.Recording)
        {
            return false;
        }

        var queued = record with
        {
            State = MeetingLifecycleState.Queued,
            FailureCode = null,
            Engine = _env.GetFinalEngine(),
        };
        await _env.Store.SaveRecordAsync(queued, cancellationToken).ConfigureAwait(false);
        EnqueueFinalPassLocked(queued.Id);
        MeetingUpdated?.Invoke(queued.Id);
        return true;
    }

    public async Task<bool> RenameMeetingAsync(
        Guid meetingId,
        string? newTitle,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var record = await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return false;
        }

        var normalized = string.IsNullOrWhiteSpace(newTitle) ? null : newTitle.Trim();
        var updated = record with { Title = normalized };
        await _env.Store.SaveRecordAsync(updated, cancellationToken).ConfigureAwait(false);
        if (_activeRecord?.Id == meetingId)
        {
            _activeRecord = updated;
        }

        await UpsertHistoryEntryAsync(updated, cancellationToken).ConfigureAwait(false);
        MeetingUpdated?.Invoke(meetingId);
        return true;
    }

    public async Task<bool> DeleteAudioAsync(
        Guid meetingId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var record = await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (record is null || record.State == MeetingLifecycleState.Recording)
        {
            return false;
        }

        await _env.Store.DeleteAudioAsync(meetingId, cancellationToken).ConfigureAwait(false);
        MeetingUpdated?.Invoke(meetingId);
        return true;
    }

    public async Task<bool> DeleteMeetingAsync(
        Guid meetingId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var record = await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (record is null || _activeRecord?.Id == meetingId)
        {
            return false;
        }

        await _env.Store.DeleteMeetingAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (record.HistoryEntryId != Guid.Empty)
        {
            await _env.HistoryStore.DeleteAsync(record.HistoryEntryId, cancellationToken).ConfigureAwait(false);
        }

        NotifyStateChanged();
        MeetingUpdated?.Invoke(meetingId);
        return true;
    }

    public async Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        Task tail;
        lock (_queueLock)
        {
            tail = _processingTail;
        }

        await tail.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void EnqueueFinalPassLocked(Guid meetingId)
    {
        lock (_queueLock)
        {
            if (_disposed || !_enqueuedIds.Add(meetingId))
            {
                return;
            }

            _pendingQueue.Enqueue(meetingId);
            _processingTail = _processingTail.ContinueWith(
                _ => DrainQueueAsync(),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    private async Task DrainQueueAsync()
    {
        await _workerGate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                Guid nextId;
                lock (_queueLock)
                {
                    if (!_pendingQueue.TryDequeue(out nextId))
                    {
                        return;
                    }

                    _enqueuedIds.Remove(nextId);
                }

                await ProcessFinalPassAsync(nextId, _disposeCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
        }
        finally
        {
            _workerGate.Release();
        }
    }

    private async Task ProcessFinalPassAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        var record = await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (record is null || record.DeletionRequested)
        {
            return;
        }

        if (!record.HasAudioSegments)
        {
            var readyEmpty = record with { State = MeetingLifecycleState.Ready };
            await _env.Store.SaveRecordAsync(readyEmpty, cancellationToken).ConfigureAwait(false);
            await UpsertHistoryEntryAsync(readyEmpty, cancellationToken).ConfigureAwait(false);
            MeetingUpdated?.Invoke(meetingId);
            return;
        }

        var processingRecord = record with
        {
            State = MeetingLifecycleState.Processing,
            FailureCode = null,
        };
        await _env.Store.SaveRecordAsync(processingRecord, cancellationToken).ConfigureAwait(false);
        MeetingUpdated?.Invoke(meetingId);

        try
        {
            var directory = _env.Store.GetMeetingDirectory(meetingId);
            var turns = new List<MeetingTranscriptTurn>();
            string? usedEngineId = null;

            await TranscribeTrackSegmentsAsync(
                directory,
                MeetingTrackKind.Microphone,
                processingRecord.MicSegments,
                turns,
                id => usedEngineId ??= id,
                cancellationToken).ConfigureAwait(false);

            await TranscribeTrackSegmentsAsync(
                directory,
                MeetingTrackKind.System,
                processingRecord.SystemSegments,
                turns,
                id => usedEngineId ??= id,
                cancellationToken).ConfigureAwait(false);

            turns.Sort(static (a, b) =>
            {
                var cmp = a.StartMs.CompareTo(b.StartMs);
                return cmp != 0 ? cmp : a.Track.CompareTo(b.Track);
            });

            var rawTranscript = MeetingTextUtilities.ComposePlainTranscript(turns);
            var correctedTurns = MeetingTextUtilities.ApplyCustomWordsToTurns(turns, _env.GetCustomWords());
            var finalTranscript = MeetingTextUtilities.ComposePlainTranscript(correctedTurns);

            // Preserve any title/notes updates that occurred while transcribing.
            var latest = await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false)
                ?? processingRecord;
            if (latest.DeletionRequested)
            {
                return;
            }

            var ready = latest with
            {
                State = MeetingLifecycleState.Ready,
                Turns = correctedTurns,
                TranscriptText = finalTranscript,
                RawTranscriptText = rawTranscript,
                EngineId = usedEngineId ?? FinalAsrEngineChoices.ToPersistedValue(latest.Engine),
                FailureCode = null,
            };
            await _env.Store.SaveRecordAsync(ready, cancellationToken).ConfigureAwait(false);
            await UpsertHistoryEntryAsync(ready, cancellationToken).ConfigureAwait(false);
            MeetingUpdated?.Invoke(meetingId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            var latest = await _env.Store.TryGetAsync(meetingId, CancellationToken.None).ConfigureAwait(false);
            if (latest is not null && !latest.DeletionRequested)
            {
                var failed = latest with
                {
                    State = MeetingLifecycleState.Failed,
                    FailureCode = AppErrorCode.TranscriptionFailed.ToString(),
                };
                await _env.Store.SaveRecordAsync(failed, CancellationToken.None).ConfigureAwait(false);
                MeetingUpdated?.Invoke(meetingId);
            }
        }
    }

    private async Task TranscribeTrackSegmentsAsync(
        string meetingDirectory,
        MeetingTrackKind track,
        IReadOnlyList<MeetingSegmentInfo> segments,
        List<MeetingTranscriptTurn> destination,
        Action<string> reportEngineId,
        CancellationToken cancellationToken)
    {
        foreach (var segment in segments)
        {
            var wavPath = Path.Combine(meetingDirectory, segment.FileName);
            var samples = _env.ReadMono16KhzWav(wavPath);
            if (samples is null || samples.Length == 0)
            {
                continue;
            }

            var offsetSamples = 0;
            while (offsetSamples < samples.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = samples.AsSpan(offsetSamples);
                var pieceLen = AudioPieceCutter.NextPieceLength(
                    remaining,
                    atEnd: remaining.Length <= AudioPieceCutter.MaximumPieceSamples,
                    sampleRate: MeetingAudioFormat.SampleRate);
                if (pieceLen <= 0)
                {
                    break;
                }

                var piece = samples.AsSpan(offsetSamples, pieceLen);
                if (!AudioPieceCutter.IsSilent(piece))
                {
                    var pieceStartMs = segment.StartMs + (long)Math.Round(offsetSamples * 1000.0 / MeetingAudioFormat.SampleRate);
                    var pieceEndMs = segment.StartMs + (long)Math.Round((offsetSamples + pieceLen) * 1000.0 / MeetingAudioFormat.SampleRate);

                    var text = await TranscribePieceYieldingToDictationAsync(
                        samples.AsMemory(offsetSamples, pieceLen),
                        reportEngineId,
                        cancellationToken).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        destination.Add(new MeetingTranscriptTurn(
                            Guid.NewGuid(),
                            track,
                            pieceStartMs,
                            Math.Max(pieceEndMs, pieceStartMs + 1),
                            text.Trim(),
                            text.Trim()));
                    }
                }

                offsetSamples += pieceLen;
            }
        }
    }

    private async Task<string?> TranscribePieceYieldingToDictationAsync(
        ReadOnlyMemory<float> pieceSamples,
        Action<string> reportEngineId,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            await WaitUntilDictationIdleAsync(cancellationToken).ConfigureAwait(false);

            var engine = _env.GetTranscriptionEngine()
                ?? throw new InvalidOperationException("No transcription engine is available for meeting final pass.");
            var resourceKind = engine is IRuntimeResourceScoped scoped
                ? scoped.ResourceKind
                : RuntimeResourceKind.Cpu;

            var preemptionToken = _env.GetBackgroundPreemptionToken();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, preemptionToken);

            var acquire = await _env.ResourceAdmission.AcquireAsync(
                resourceKind,
                RuntimeWorkloadKind.LocalPolishBackground,
                TimeSpan.FromMilliseconds(250),
                linkedCts.Token).ConfigureAwait(false);

            if (!acquire.Succeeded || acquire.Lease is null)
            {
                await Task.Delay(_isDictationYieldDelayMs, cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                await using (acquire.Lease.ConfigureAwait(false))
                {
                    if (_env.IsDictationActive() || preemptionToken.IsCancellationRequested)
                    {
                        continue;
                    }

                    var transcript = await engine.TranscribeAsync(
                        new CapturedAudio(
                            DictationSessionId.Create(),
                            pieceSamples,
                            MeetingAudioFormat.SampleRate,
                            MeetingAudioFormat.Channels),
                        linkedCts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(transcript.EngineId))
                    {
                        reportEngineId(transcript.EngineId);
                    }

                    return transcript.Text;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Yielded due to live dictation preemption; wait for dictation to finish and retry this piece cleanly.
                await Task.Delay(_isDictationYieldDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task WaitUntilDictationIdleAsync(CancellationToken cancellationToken)
    {
        while (_env.IsDictationActive())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(_isDictationYieldDelayMs, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task UpsertHistoryEntryAsync(MeetingRecord record, CancellationToken cancellationToken)
    {
        if (record.HistoryEntryId == Guid.Empty)
        {
            return;
        }

        var displayText = record.State switch
        {
            MeetingLifecycleState.Queued or MeetingLifecycleState.Processing or MeetingLifecycleState.Recording or MeetingLifecycleState.Stopping =>
                string.IsNullOrWhiteSpace(record.Title)
                    ? PendingTranscriptPlaceholder
                    : $"{record.Title}\n\n{PendingTranscriptPlaceholder}",
            _ when !string.IsNullOrWhiteSpace(record.TranscriptText) =>
                record.TranscriptText,
            _ => EmptyTranscriptPlaceholder,
        };

        var (_, _, sidecar) = record.Turns.Count > 0 && !string.IsNullOrWhiteSpace(record.TranscriptText)
            ? MeetingTextUtilities.BuildSubtitleInputs(record.Turns, record.EffectiveDurationMs)
            : (string.Empty, (IReadOnlyList<SubtitleSpeakerSegment>)[], (TranscriptTimingSidecar?)null);

        var entry = new DictationHistoryEntry(
            record.HistoryEntryId,
            record.CreatedAtUtc,
            displayText,
            record.EngineId ?? FinalAsrEngineChoices.ToPersistedValue(record.Engine),
            WasPolished: false,
            WasDelivered: false,
            ExpiresAt: null,
            OriginalText: record.RawTranscriptText is { Length: > 0 } raw &&
                !string.Equals(raw, displayText, StringComparison.Ordinal)
                    ? raw
                    : null,
            LanguageCode: null,
            PolishProviderId: null,
            PolishModelId: null,
            AudioFileName: null,
            AudioDurationMs: record.EffectiveDurationMs,
            TargetAppName: string.IsNullOrWhiteSpace(record.Title) ? "Untitled meeting" : record.Title,
            SourceFilePath: null,
            MeetingId: record.Id);

        if (!entry.IsValid)
        {
            return;
        }

        var retentionDays = _env.GetHistoryRetentionDays();
        var timingSidecar = string.Equals(displayText, record.TranscriptText, StringComparison.Ordinal)
            ? sidecar
            : null;
        await _env.HistoryStore.AddAsync(entry, retentionDays, _timeProvider.GetUtcNow(), timingSidecar, cancellationToken)
            .ConfigureAwait(false);
    }

    private void NotifyStateChanged() => StateChanged?.Invoke();

    private static TimeSpan MaxZero(TimeSpan value) =>
        value < TimeSpan.Zero ? TimeSpan.Zero : value;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_activeSession is not null)
        {
            try
            {
                await StopRecordingOnShutdownAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _disposeCts.Cancel();
        try
        {
            await _processingTail.ConfigureAwait(false);
        }
        catch
        {
        }

        _disposeCts.Dispose();
        _sessionGate.Dispose();
        _workerGate.Dispose();
    }

    public async Task StopRecordingOnShutdownAsync()
    {
        await _sessionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var session = _activeSession;
            var record = _activeRecord;
            if (session is null || record is null)
            {
                return;
            }

            _activeSession = null;
            _activeRecord = null;
            var stopResult = await session.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);

            var hasAudio = stopResult.MicSegments.Count > 0 || stopResult.SystemSegments.Count > 0;
            var updated = record with
            {
                EndedAtUtc = _timeProvider.GetUtcNow(),
                State = hasAudio ? MeetingLifecycleState.Queued : MeetingLifecycleState.Ready,
                MicStatus = stopResult.MicStatus,
                SystemStatus = stopResult.SystemStatus,
                MicSegments = stopResult.MicSegments,
                SystemSegments = stopResult.SystemSegments,
                TotalDurationMs = stopResult.TotalDurationMs,
            };
            await _env.Store.SaveRecordAsync(updated, CancellationToken.None).ConfigureAwait(false);
            await UpsertHistoryEntryAsync(updated, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }
}
