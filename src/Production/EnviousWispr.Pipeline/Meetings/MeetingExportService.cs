using System.Globalization;
using System.Security;
using System.Text;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Pipeline.Meetings;

public sealed record MeetingExportResult(
    bool Succeeded,
    string? DestinationPath = null,
    string? ErrorMessage = null);

/// <summary>
/// Exports EnviousMeet recordings to mixed mono WAV audio, synchronized SRT/WebVTT subtitles,
/// or structured Markdown (Summary + Notes + Transcript).
/// </summary>
public sealed class MeetingExportService
{
    private readonly IMeetingStore _store;
    private readonly IMeetingRecorder _recorder;

    public MeetingExportService(IMeetingStore store, IMeetingRecorder recorder)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
    }

    public async Task<MeetingExportResult> ExportAsync(
        Guid meetingId,
        MeetingExportFormat format,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var record = await _store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return new MeetingExportResult(false, ErrorMessage: Loc.T("This meeting could not be found."));
        }

        // The save window made this empty file; a failed export takes it away again, as History's does.
        var emptyBefore = EmptyFileStamp(destinationPath);
        var exported = false;
        try
        {
            var result = format switch
            {
                MeetingExportFormat.MixedWav => await ExportMixedWavAsync(record, destinationPath, cancellationToken).ConfigureAwait(false),
                MeetingExportFormat.Srt => ExportSubtitles(record, SubtitleFormat.Srt, destinationPath),
                MeetingExportFormat.Vtt => ExportSubtitles(record, SubtitleFormat.Vtt, destinationPath),
                MeetingExportFormat.Markdown => await ExportMarkdownAsync(record, destinationPath, cancellationToken).ConfigureAwait(false),
                _ => new MeetingExportResult(false, ErrorMessage: Loc.T("Unsupported export format.")),
            };
            exported = result.Succeeded;
            return result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return new MeetingExportResult(false, ErrorMessage: Loc.T("Could not write the exported file to that location."));
        }
        finally
        {
            // Only the very file seen before: one put there meanwhile is somebody's.
            if (!exported && emptyBefore is not null && emptyBefore == EmptyFileStamp(destinationPath))
            {
                TryDelete(destinationPath);
            }
        }
    }

    private static (DateTime Made, DateTime Written)? EmptyFileStamp(string path) =>
        new FileInfo(path) is { Exists: true, Length: 0 } file ? (file.CreationTimeUtc, file.LastWriteTimeUtc) : null;

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The export already says it failed.
        }
    }

    private async Task<MeetingExportResult> ExportMixedWavAsync(
        MeetingRecord record,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        if (!record.HasAudioSegments)
        {
            return new MeetingExportResult(false, ErrorMessage: Loc.T("Audio for this meeting was removed or is empty."));
        }

        var directory = _store.GetMeetingDirectory(record.Id);
        var mixed = await _recorder.TryMixAudioToWavAsync(
            directory,
            record.MicSegments,
            record.SystemSegments,
            destinationPath,
            cancellationToken).ConfigureAwait(false);

        return mixed
            ? new MeetingExportResult(true, destinationPath)
            : new MeetingExportResult(false, ErrorMessage: Loc.T("Could not mix and save the meeting audio."));
    }

    private static MeetingExportResult ExportSubtitles(
        MeetingRecord record,
        SubtitleFormat format,
        string destinationPath)
    {
        var (bodyText, speakers, sidecar) = MeetingTextUtilities.BuildSubtitleInputs(
            record.Turns,
            record.EffectiveDurationMs,
            record.SpeakerNames,
            shown: true);
        if (string.IsNullOrWhiteSpace(bodyText) || sidecar is null)
        {
            return new MeetingExportResult(false, ErrorMessage: Loc.T("No timed transcript is available for subtitles."));
        }

        var outcome = SubtitleExporter.Export(
            bodyText,
            bodyText,
            sidecar,
            SubtitleTextMode.Cleaned,
            format,
            includeSpeakerNames: true,
            mediaEndMs: sidecar.MediaEndMs,
            speakers: speakers);

        if (!outcome.Succeeded || outcome.Value is null)
        {
            var reason = outcome.FailureReason ?? SubtitleUnavailableReason.MissingOrInvalidTiming;
            return new MeetingExportResult(false, ErrorMessage: reason.ToUserMessage());
        }

        WriteBytesAtomic(destinationPath, outcome.Value.Bytes);
        return new MeetingExportResult(true, destinationPath);
    }

    private async Task<MeetingExportResult> ExportMarkdownAsync(
        MeetingRecord record,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        string notes;
        try
        {
            notes = await _store.LoadNotesAsync(record.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // It is the notes that failed, not the chosen place; a file without them would lose them unsaid.
            return new MeetingExportResult(false, ErrorMessage: Loc.T("Your notes could not be read, so nothing was exported."));
        }

        var summary = await _store.LoadSummaryAsync(record.Id, cancellationToken).ConfigureAwait(false);
        var markdown = BuildMarkdownDocument(record, notes, summary);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(markdown);
        WriteBytesAtomic(destinationPath, bytes);
        return new MeetingExportResult(true, destinationPath);
    }

    public static string BuildMarkdownDocument(
        MeetingRecord record,
        string notes,
        string summary)
    {
        ArgumentNullException.ThrowIfNull(record);
        var shownTitle = MeetingShownText.Title(record);
        var title = string.IsNullOrWhiteSpace(shownTitle) ? Loc.T("Untitled meeting") : shownTitle.Trim();
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(title);
        sb.AppendLine();
        sb.AppendLine(Loc.Format(
            "Date: {0}",
            record.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
        if (record.EffectiveDurationMs > 0)
        {
            sb.AppendLine(Loc.Format("Duration: {0}", MeetingTextUtilities.FormatClock(record.EffectiveDurationMs)));
        }

        if (!string.IsNullOrWhiteSpace(summary))
        {
            sb.AppendLine();
            sb.Append("## ").AppendLine(Loc.T("AI Summary"));
            sb.AppendLine();
            sb.AppendLine(summary.Trim());
        }

        if (!string.IsNullOrWhiteSpace(notes))
        {
            sb.AppendLine();
            sb.Append("## ").AppendLine(Loc.T("Notes"));
            sb.AppendLine();
            sb.AppendLine(notes.Trim());
        }

        sb.AppendLine();
        sb.Append("## ").AppendLine(Loc.T("Transcript"));
        sb.AppendLine();
        if (record.Turns.Count > 0)
        {
            sb.AppendLine(MeetingTextUtilities.ComposePlainTranscript(record.Turns, record.SpeakerNames, shown: true));
        }
        else if (!string.IsNullOrWhiteSpace(record.TranscriptText))
        {
            sb.AppendLine(MeetingShownText.Sentence(record.TranscriptText.Trim()));
        }
        else
        {
            sb.Append('_').Append(Loc.T("No speech captured.")).AppendLine("_");
        }

        return sb.ToString();
    }

    public static string SuggestFileStem(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var shownTitle = MeetingShownText.Title(record);
        var baseName = string.IsNullOrWhiteSpace(shownTitle)
            ? $"meeting-{record.CreatedAtUtc.ToLocalTime():yyyy-MM-dd-HHmm}"
            : shownTitle.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new StringBuilder(baseName.Length);
        foreach (var ch in baseName)
        {
            sanitized.Append(invalid.Contains(ch) ? '-' : ch);
        }

        var result = sanitized.ToString().Trim();
        return string.IsNullOrWhiteSpace(result) ? "meeting" : result;
    }

    private static void WriteBytesAtomic(string targetPath, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }
}
