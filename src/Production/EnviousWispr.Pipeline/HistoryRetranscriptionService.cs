using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Pipeline;

public enum HistoryRetranscriptionStatus
{
    /// <summary>The entry holds the new text.</summary>
    Replaced,
    Stopped,

    /// <summary>The run did not produce a whole text, or the save failed. The entry is as it was.</summary>
    Failed,

    /// <summary>The chosen model could not be loaded, so nothing was transcribed.</summary>
    UnloadableModel,

    /// <summary>The recording or file is gone or cannot be opened.</summary>
    SourceUnreadable,

    /// <summary>The entry was deleted, expired or changed while this ran, so nothing was written.</summary>
    Changed,

    /// <summary>Never started: something else has the session, or the app is closing.</summary>
    Refused,
}

/// <summary>What Undo needs: the whole entry before and after, and its timing. Held in memory only.</summary>
public sealed record HistoryRetranscriptionUndo(
    DictationHistoryEntry Before,
    DictationHistoryEntry After,
    TranscriptTimingSidecar? Timing);

public sealed record HistoryRetranscriptionResult(
    HistoryRetranscriptionStatus Status,
    HistoryRetranscriptionUndo? Undo = null,
    bool WasPolished = false,
    // The file run's own sentence when AI Polish was asked for and did not do all of it.
    string? PolishReason = null,
    SessionHoldAttempt? Refusal = null,
    AppFailureCategory FailureCategory = AppFailureCategory.None,
    AppErrorCode? ErrorCode = null);

/// <summary>
/// Transcribes one History entry again with another model and replaces its text, or leaves it exactly as it was.
/// Ref: #522.
/// </summary>
public sealed class HistoryRetranscriptionService(
    IHistoryStore store,
    ITranscriptTimingStore? timings,
    IDictationAudioArchive? audio)
{
    /// <summary>
    /// The recording or file an entry's words came from; null when the entry cannot be transcribed again. Meetings
    /// and temporary recovery copies never can.
    /// </summary>
    public static string? SourceFor(DictationHistoryEntry entry, IDictationAudioArchive? audio)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.MeetingId is not null || entry.ExpiresAt is not null)
        {
            return null;
        }

        if (entry.AudioFileName is { } recording)
        {
            return audio?.ResolveExistingPath(recording);
        }

        return entry.SourceFilePath is { } file && File.Exists(file) ? file : null;
    }

    /// <summary>
    /// Whether the card menu offers it. The menu opens on the window's thread, so a file on the network is offered
    /// without being touched: a share that is switched off can take many seconds to answer. The run itself checks.
    /// </summary>
    public static bool MayOffer(DictationHistoryEntry entry, IDictationAudioArchive? audio)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry is { MeetingId: null, ExpiresAt: null, AudioFileName: null, SourceFilePath: { } file } && IsOnNetwork(file))
        {
            return true;
        }

        return SourceFor(entry, audio) is not null;
    }

    private static bool IsOnNetwork(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        // A mapped drive letter: asking its kind reads nothing from the share.
        var root = Path.GetPathRoot(path);
        return root is { Length: >= 2 } && root[1] == ':' && new DriveInfo(root).DriveType == DriveType.Network;
    }

    /// <summary>
    /// The language of the run: the one the words were spoken in when the model knows it, otherwise Automatic. A
    /// translated entry's own language is the translation's, which the recording is not in.
    /// </summary>
    public static string LanguageFor(DictationHistoryEntry entry, FinalAsrEngine model)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var language = LanguageCatalog.NormalizeOrDefault(entry.SpokenWordsLanguageCode);
        return language != LanguageCatalog.AutomaticCode && LanguageCatalog.IsSupported(model, language)
            ? language
            : LanguageCatalog.AutomaticCode;
    }

    /// <param name="transcribe">The file run: a path and a language in, a result out. It saves nothing.</param>
    public async Task<HistoryRetranscriptionResult> RunAsync(
        Guid entryId,
        FinalAsrEngine model,
        Func<string, string, CancellationToken, Task<FileTranscriptionResult>> transcribe,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transcribe);

        // Read now, not when the menu was opened: the entry may have changed while the person was deciding.
        var before = await store.GetAsync(entryId, CancellationToken.None).ConfigureAwait(false);
        if (before is null || before.MeetingId is not null || before.ExpiresAt is not null)
        {
            return new(HistoryRetranscriptionStatus.Changed);
        }

        // Off the caller's thread: a file on a share that is switched off can take many seconds to answer.
        var path = await Task.Run(
            () => SourceFor(before, audio) is { } found && CanOpen(found) ? found : null,
            CancellationToken.None).ConfigureAwait(false);
        if (path is null)
        {
            return new(HistoryRetranscriptionStatus.SourceUnreadable, FailureCategory: AppFailureCategory.StorageUnavailable);
        }

        // A saved recording may otherwise be pruned by a newer take while it is being read.
        using var protection = before.AudioFileName is { } recording ? audio?.BeginExportProtection(recording) : null;
        // Timing belongs to the words before AI Polish, as subtitle export reads it.
        var timedText = string.IsNullOrWhiteSpace(before.OriginalText) ? before.Text : before.OriginalText;
        var oldTiming = timings is null
            ? null
            : await timings.LoadAsync(before.Id, timedText, CancellationToken.None).ConfigureAwait(false);

        var result = await transcribe(path, LanguageFor(before, model), cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested || result.Outcome == FileTranscriptionOutcome.Cancelled)
        {
            return new(HistoryRetranscriptionStatus.Stopped);
        }

        if (result.UnloadableModel is not null)
        {
            return new(
                HistoryRetranscriptionStatus.UnloadableModel,
                FailureCategory: result.LogCategory,
                ErrorCode: result.Error?.Code);
        }

        if (result.Outcome != FileTranscriptionOutcome.Completed || string.IsNullOrWhiteSpace(result.Text))
        {
            // The file run opens its source first, so a source that is not audio is known by its reason.
            var unreadable = result.FailureCategory is AppFailureCategory.InvalidData or AppFailureCategory.StorageUnavailable;
            return new(
                unreadable ? HistoryRetranscriptionStatus.SourceUnreadable : HistoryRetranscriptionStatus.Failed,
                FailureCategory: result.Outcome == FileTranscriptionOutcome.Failed ? result.LogCategory : AppFailureCategory.None,
                ErrorCode: result.Error?.Code);
        }

        var after = before with
        {
            Text = result.Text,
            EngineId = string.IsNullOrWhiteSpace(result.EngineId) ? before.EngineId : result.EngineId,
            OriginalText = result.UnpolishedText ?? result.Text,
            // The run writes down what was said; it does not translate it.
            LanguageCode = result.DetectedLanguage ?? before.SpokenWordsLanguageCode,
            SpokenLanguageCode = null,
            WasPolished = result.WasPolished,
            PolishProviderId = result.WasPolished ? result.PolishProviderId : null,
            PolishModelId = result.WasPolished ? result.PolishModelId : null,

            // Written for the old words.
            SearchKeywords = null,

            // A file run fills in no snippets.
            SnippetMask = HistorySnippetMask.None,

            // The old labels were cut from the old words; the run's own replace them, names and all.
            Speakers = result.Speakers,
        };

        // From here Stop no longer applies: the card reports what actually happened.
        var saved = await store.ReplaceAsync(before, after, CancellationToken.None).ConfigureAwait(false);
        if (!saved.Succeeded)
        {
            return new(StatusFor(saved.Status));
        }

        // Only a file entry has subtitles. The old timing goes first, so a failed write leaves none rather than
        // timing that belongs to other words.
        if (before.AudioFileName is null && timings is not null)
        {
            await ReplaceTimingAsync(before.Id, result.TimingSidecar).ConfigureAwait(false);
        }

        return new(
            HistoryRetranscriptionStatus.Replaced,
            new HistoryRetranscriptionUndo(before, after, oldTiming),
            WasPolished: result.WasPolished,
            PolishReason: result.PolishFallbackReason);
    }

    /// <summary>Puts the whole old entry back, unless it changed since the rerun.</summary>
    public async Task<HistoryRetranscriptionStatus> UndoAsync(HistoryRetranscriptionUndo undo)
    {
        ArgumentNullException.ThrowIfNull(undo);
        var saved = await store.ReplaceAsync(undo.After, undo.Before, CancellationToken.None).ConfigureAwait(false);
        if (!saved.Succeeded)
        {
            return StatusFor(saved.Status);
        }

        if (undo.Before.AudioFileName is null && timings is not null)
        {
            await ReplaceTimingAsync(undo.Before.Id, undo.Timing).ConfigureAwait(false);
        }

        return HistoryRetranscriptionStatus.Replaced;
    }

    private static HistoryRetranscriptionStatus StatusFor(HistoryRepolishUpdateStatus status) =>
        status is HistoryRepolishUpdateStatus.Stale or
            HistoryRepolishUpdateStatus.NotFound or
            HistoryRepolishUpdateStatus.Expired
            ? HistoryRetranscriptionStatus.Changed
            : HistoryRetranscriptionStatus.Failed;

    private async Task ReplaceTimingAsync(Guid entryId, TranscriptTimingSidecar? timing)
    {
        timings!.Delete(entryId);
        if (timing is not null)
        {
            await timings.SaveAsync(entryId, timing, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static bool CanOpen(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
