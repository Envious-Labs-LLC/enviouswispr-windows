using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;

namespace EnviousWispr.App;

public partial class App
{
    /// <summary>A History rerun has the session, so the busy pill says so instead of naming a file.</summary>
    private volatile bool _historyRerunActive;

    /// <summary>Transcribes one History entry again with a chosen model. Ref: #522.</summary>
    /// <remarks>
    /// ADMITTED AND HELD EXACTLY LIKE A FILE: a record press meanwhile is refused and the pill says why, and the model
    /// switch, data deletion and update wait for the hold. The model always starts in an engine of its own, gone before
    /// the session is given back. Content-free log: the outcome and how long it took.
    /// </remarks>
    private async Task<HistoryRetranscriptionResult> TranscribeHistoryAgainAsync(
        Guid entryId,
        FinalAsrEngine model,
        FileTranscriptionPolishConsent polishConsent,
        CancellationToken cancellationToken)
    {
        if (Leaving || _presentation is not { } presentation || !presentation.TryEnter(out var lease))
        {
            return new(HistoryRetranscriptionStatus.Refused);
        }

        using (lease)
        {
            var attempt = _sessionCoordinator?.TryHold(SessionHolder.FileTranscription)
                ?? new SessionHoldAttempt(NoScope.Instance);
            if (attempt.Hold is null)
            {
                _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.FileTranscriptionRefused));
                return new(HistoryRetranscriptionStatus.Refused, Refusal: attempt);
            }

            _historyRerunActive = true;
            try
            {
                using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
                var timer = System.Diagnostics.Stopwatch.StartNew();
                _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.FileTranscriptionStarted));
                // Speaker labels belong to a file: a dictation's own recording is one person's.
                var isFile = await _historyStore.GetAsync(entryId, CancellationToken.None) is { } entry &&
                    HistoryEntryKinds.IsFileTranscription(entry);
                var result = await HistoryRetranscription().RunAsync(
                    entryId,
                    model,
                    (path, language, token) => RunFileTranscriptionAsync(
                        path,
                        model,
                        polishConsent,
                        new Progress<FileTranscriptionProgress>(),
                        token,
                        language,
                        findSpeakers: isFile),
                    run.Token).ConfigureAwait(false);
                _logger.Write(new AppLogEntry(
                    DateTimeOffset.UtcNow,
                    result.Status switch
                    {
                        HistoryRetranscriptionStatus.Replaced => AppEventCode.FileTranscriptionCompleted,
                        HistoryRetranscriptionStatus.Stopped => AppEventCode.FileTranscriptionCancelled,
                        _ => AppEventCode.FileTranscriptionFailed,
                    },
                    result.FailureCategory,
                    timer.ElapsedMilliseconds,
                    ErrorCode: result.ErrorCode));
                return result;
            }
            finally
            {
                _historyRerunActive = false;
                attempt.Hold.Dispose();
                // The run ends on a background thread, and a refresh touches the window.
                PostToLiveWindow(_ => TrySchedulePendingModelRefresh());
            }
        }
    }

    private async Task<HistoryRetranscriptionStatus> UndoHistoryTranscriptionAsync(HistoryRetranscriptionUndo undo)
    {
        if (Leaving || _presentation is not { } presentation || !presentation.TryEnter(out var lease))
        {
            return HistoryRetranscriptionStatus.Refused;
        }

        using (lease)
        {
            return await HistoryRetranscription().UndoAsync(undo).ConfigureAwait(false);
        }
    }

    private HistoryRetranscriptionService HistoryRetranscription() =>
        new(_historyStore, _transcriptTimingStore, _dictationAudioArchive);
}
