using System.Diagnostics;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Sessions;

namespace EnviousWispr.Pipeline;

/// <summary>One cancelled take handed over for writing up: what the session forgets once it lets go.</summary>
public sealed record CancelledTake(
    DictationSessionId SessionId,
    CapturedAudio Audio,
    TargetWindowId Target,
    DictationPolishIntent PolishIntent,
    DictationTranslationTarget? TranslationTarget);

/// <summary>
/// Writes up a cancelled dictation that is kept for Undo, after the session has let go of it, so the next
/// recording never waits. Ref: #635.
/// </summary>
/// <remarks>
/// THIS LIVES HERE BECAUSE THE STARTUP REPLAY IS A LAUNCH-TIME TOOL, AND NOTHING ELSE HOLDS FOR IT: the replay
/// gives a take up until the next launch when a key is pressed, transcribes a recording in one call, and saves a
/// lasting entry with its audio. Do not merge the two.
///
/// ONE TAKE AT A TIME, AND A STEP STARTS ONLY WHILE NOTHING IS BEING DICTATED. A transcription already running is
/// left to end, since cancelling one restarts the speech engine. A polish on this PC is given up and done again
/// later, so the new dictation gets the model.
///
/// THE RECORDING FILE GOES ONLY AFTER HISTORY HAS THE WORDS. A take that fails, or is cut off by the app
/// closing, keeps its file for the next launch.
///
/// UNDO AND HOME ARE FOR THE NEWEST RECORDING ONLY: a take overtaken by a newer one is saved to History and says
/// nothing.
/// </remarks>
public sealed class CancelledTakeFinisher(
    PushToTalkSessionController controller,
    TranscriptFinalizer finalizer,
    SessionPersistence persistence,
    ISessionFinalizationEffects effects,
    TimeProvider clock) : IDisposable
{
    private readonly object _sync = new();
    private readonly CancellationTokenSource _stopping = new();
    private TaskCompletionSource _quiet = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _polish;
    private Task _queue = Task.CompletedTask;
    private int _pending;
    private int _recordings;

    public bool IsBusy => Volatile.Read(ref _pending) > 0;

    /// <summary>The last queued take is done: whatever waited for a quiet app can look again.</summary>
    public event Action? Drained;

    /// <summary>A recording has started: an older cancelled take loses its claim on Undo, and its polish on this PC steps aside.</summary>
    public void NoteRecordingStarted()
    {
        CancellationTokenSource? polish;
        lock (_sync)
        {
            _recordings++;
            polish = _polish;
        }

        try
        {
            polish?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // That polish ended between the read and here: there is nothing left to stop.
        }
    }

    /// <summary>Nothing is recording and no command is waiting.</summary>
    public void NoteIdle()
    {
        lock (_sync)
        {
            _quiet.TrySetResult();
        }
    }

    public void Enqueue(CancelledTake take)
    {
        effects.ShowTranscribing();
        lock (_sync)
        {
            var recordings = _recordings;
            var previous = _queue;
            Interlocked.Increment(ref _pending);
            _queue = Task.Run(() => FinishAsync(previous, take, recordings));
        }
    }

    /// <summary>The app is leaving, or its data is being deleted: nothing more is written up.</summary>
    public void Stop()
    {
        try
        {
            _stopping.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down: nothing is being written up.
        }
    }

    /// <summary>Called by the teardown once nothing is queued.</summary>
    public void Dispose() => _stopping.Dispose();

    /// <summary>Waits up to the budget for what is queued; true when none is left.</summary>
    public async Task<bool> WaitAsync(TimeSpan budget)
    {
        Task queue;
        lock (_sync)
        {
            queue = _queue;
        }

        return await BoundedJoin.JoinAsync(queue, budget, clock, CancellationToken.None).ConfigureAwait(false) ==
            StopOutcome.Completed;
    }

    private async Task FinishAsync(Task previous, CancelledTake take, int recordings)
    {
        await previous.ConfigureAwait(false);
        using var dictation = DictationScope.Begin(take.SessionId.Value);
        var outcome = DictationTakeOutcome.Interrupted;
        AppErrorCode? errorCode = null;
        var timer = Stopwatch.StartNew();
        try
        {
            (outcome, errorCode) = await WriteUpAsync(take, recordings, _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // The recording file stays for the next launch.
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            var failure = (exception as TranscriptionEngineException)?.Error;
            outcome = DictationTakeOutcome.Failed;
            errorCode = failure?.Code;
            effects.RecordTranscriptionFailed(failure, timer.ElapsedMilliseconds);
            await persistence.WaitForRecordingCopyAsync(take.SessionId).ConfigureAwait(false);
            IfNewest(recordings, () => effects.ShowTranscriptionFailed(persistence.HoldsRecordingOf(take.SessionId)));
        }
        finally
        {
            controller.EndHandedOff(new DictationTakeEnding(take.SessionId, outcome, errorCode));
            if (Interlocked.Decrement(ref _pending) == 0)
            {
                Drained?.Invoke();
            }
        }
    }

    private async Task<(DictationTakeOutcome, AppErrorCode?)> WriteUpAsync(
        CancelledTake take,
        int recordings,
        CancellationToken stop)
    {
        var audio = take.Audio;
        if (audio.Samples.Length > 0)
        {
            var trimmed = SilentMicNoticePolicy.TrimTrailingExactZeros(
                audio.Samples,
                audio.DrainedPreRollSampleCount,
                out var isWholeZero);
            if (isWholeZero)
            {
                await persistence.DeleteFinishedSpoolAsync(take.SessionId).ConfigureAwait(false);
                IfNewest(recordings, effects.ShowZeroSignalAdvisory);
                return (DictationTakeOutcome.NoSound, null);
            }

            audio = audio with { Samples = trimmed };
        }

        await WaitForNoDictationAsync(stop).ConfigureAwait(false);
        await effects.WaitUntilEngineReadyAsync(stop).ConfigureAwait(false);
        if (effects.Engine is not { } engine)
        {
            effects.RecordTranscriptionUnavailable();
            IfNewest(recordings, effects.ShowTranscriptionUnavailable);
            return (DictationTakeOutcome.Failed, AppErrorCode.ModelPackUnavailable);
        }

        effects.RecordTranscriptionStarted();
        var timer = Stopwatch.StartNew();
        var transcript = await StreamingTranscriptionController.TranscribeWholeAudioForSalvageAsync(
                engine,
                audio,
                async (piece, token) =>
                {
                    await WaitForNoDictationAsync(token).ConfigureAwait(false);
                    using var limit = new CancellationTokenSource(DictationSessionExecutor.MaximumFinalProcessingDuration, clock);
                    using var both = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
                    return await engine.TranscribeAsync(piece, both.Token).ConfigureAwait(false);
                },
                stop)
            .ConfigureAwait(false);
        var transcribed = timer.ElapsedMilliseconds;
        effects.RecordTranscriptionFinished(transcript, transcribed);
        var (finalized, options) = await FinalizeBetweenDictationsAsync(take, transcript, stop).ConfigureAwait(false);
        var processed = finalized.Processed;
        var report = new FinalizationReport(
            FinalizationOutcome.EscapeRecovery,
            transcript,
            finalized,
            TranscriptionMilliseconds: transcribed,
            PolishProviderId: options.Polish?.Provider.ProviderId);
        if (string.IsNullOrWhiteSpace(processed.Output.Text))
        {
            await persistence.DeleteFinishedSpoolAsync(take.SessionId).ConfigureAwait(false);
            IfNewest(recordings, () => effects.ShowHeldStatus(report));
            return (DictationTakeOutcome.NoSpeech, null);
        }

        stop.ThrowIfCancellationRequested();
        AppErrorCode? notSaved = null;
        Guid? entryId = null;
        try
        {
            entryId = await persistence.SaveHistoryAsync(
                    transcript,
                    processed.Output.Text,
                    HistoryWriteIntent.EscapeRecovery(finalized.WasPolished, clock.GetUtcNow().AddHours(24)),
                    finalized.SnippetMask,
                    originalText: processed.DeterministicText,
                    languageCode: finalized.TranslatedLanguageCode ?? DeliveryLanguagePolicy.For(transcript),
                    spokenLanguageCode: DeliveryLanguagePolicy.SpokenLanguageIfTranslated(transcript, finalized.TranslatedLanguageCode),
                    polishProviderId: finalized.WasPolished ? options.Polish?.Provider.ProviderId : null,
                    polishModelId: finalized.WasPolished ? options.Polish?.ModelId : null,
                    targetAppName: TargetAppNameResolver.Resolve(take.Target),
                    notSaved: reason => notSaved = reason,
                    cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException) && notSaved is not null)
        {
            // A store that throws has not kept the words either: they go where a refused write's go.
        }

        if (entryId is null && IsNewest(recordings))
        {
            // History refused: the words go where a failed delivery's go.
            await persistence.TrySaveRecoveryTextAsync(processed.Output, CancellationToken.None).ConfigureAwait(false);
        }

        // Offered before anything else is awaited, so a delete in History always finds the offer to take back.
        IfNewest(recordings, () =>
        {
            var undoOffered = false;
            if (entryId is { } saved)
            {
                // In memory only: History has the words, and a copy on disk would outlive its 24 hours.
                persistence.HoldCancelledText(processed.Output.SessionId, processed.Output.Text);
                undoOffered = persistence.OfferUndo(new EscapeRecoveryUndoOffer(processed.Output.SessionId, saved, take.Target));
            }

            persistence.ShowPendingRecovery();
            effects.ShowEscapeRecoveryFinished(undoOffered, saved: notSaved is null);
            effects.ShowHeldStatus(report);
        });
        if (notSaved is { } reason)
        {
            effects.ReportHistoryNotSaved(take.SessionId, reason);
        }

        if (entryId is not null)
        {
            await persistence.DeleteAudioSpoolAfterPersistenceAsync(take.SessionId, entryId).ConfigureAwait(false);
        }

        return (entryId is null ? DictationTakeOutcome.HeldForRecovery : DictationTakeOutcome.SavedAfterCancel, null);
    }

    private async Task<(FinalizedTranscript, FinalizationOptions)> FinalizeBetweenDictationsAsync(
        CancelledTake take,
        Transcript transcript,
        CancellationToken stop)
    {
        while (true)
        {
            await WaitForNoDictationAsync(stop).ConfigureAwait(false);
            var options = effects.CurrentOptions();
            using var newRecording = new CancellationTokenSource();
            lock (_sync)
            {
                if (controller.CurrentSession is not null)
                {
                    continue;
                }

                _polish = options.Polish is { UsesLocalRuntime: true } ? newRecording : null;
            }

            using var limit = new CancellationTokenSource(DictationSessionExecutor.MaximumFinalProcessingDuration, clock);
            using var step = CancellationTokenSource.CreateLinkedTokenSource(stop, newRecording.Token, limit.Token);
            try
            {
                var finalized = await finalizer
                    .FinalizeAsync(
                        transcript,
                        options.CustomWords,
                        options.TextOptions,
                        options.Snippets,
                        options.Polish,
                        targetAppName: TargetAppNameResolver.Resolve(take.Target),
                        enabledVocabularyPackIds: options.EnabledVocabularyPackIds,
                        vocabularyPackOverrides: options.VocabularyPackOverrides,
                        persistRecoveryText: false,
                        allowFastPolish: false,
                        polishIntent: take.PolishIntent,
                        translationTarget: take.TranslationTarget,
                        cancellationToken: step.Token)
                    .ConfigureAwait(false);
                if (!newRecording.IsCancellationRequested)
                {
                    return (finalized, options);
                }
            }
            catch (OperationCanceledException) when (newRecording.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                // Done again once the new dictation is over.
            }
            finally
            {
                lock (_sync)
                {
                    _polish = null;
                }
            }
        }
    }

    private async Task WaitForNoDictationAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task quiet;
            lock (_sync)
            {
                if (controller.CurrentSession is null)
                {
                    return;
                }

                if (_quiet.Task.IsCompleted)
                {
                    _quiet = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                quiet = _quiet.Task;
            }

            await quiet.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private bool IsNewest(int recordings)
    {
        lock (_sync)
        {
            return recordings == _recordings;
        }
    }

    /// <summary>Acts only while nothing newer has been recorded, and holds a new recording back while it does.</summary>
    private void IfNewest(int recordings, Action act)
    {
        lock (_sync)
        {
            if (recordings == _recordings)
            {
                act();
            }
        }
    }
}
