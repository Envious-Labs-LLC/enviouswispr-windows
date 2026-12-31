using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Screen;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;

namespace EnviousWispr.App.Composition;

/// <summary>The shell's half of a finalisation: rendering, logging, and the leaf reads it supplies.</summary>
/// <remarks>
/// THE ENGINE, THE DELIVERY ROUTE AND THE OPTIONS ARE READ AT THE CALL, not captured when the session
/// was built: an engine loads after the app starts, a word taught mid-dictation reaches this polish,
/// a setting saved while the engine was working reaches this dictation. The runner decides when to
/// ask; this only answers.
/// </remarks>
internal sealed class SessionFinalizationEffects(SessionCompositionParts parts, RecordingFlag? recordingFlag = null) : ISessionFinalizationEffects
{
    private readonly IAppLogger _logger = parts.Logger;

    private readonly ISessionView _view = parts.Shell.View;

    public void DisarmCancel() => recordingFlag?.DisarmCancel();

    public ITranscriptionEngine? Engine => parts.Shell.Engine();

    public Task WaitUntilEngineReadyAsync(CancellationToken cancellationToken) =>
        parts.Runtime.WaitForColdStartEngineAsync is { } wait
            ? wait(cancellationToken)
            : Task.CompletedTask;

    public ITextDelivery? Delivery => parts.Shell.Delivery();

    public FinalizationOptions CurrentOptions() => parts.Shell.Options();

    public void ArchiveAudio(CapturedAudio audio) => parts.Shell.ArchiveAudio(audio);

    public void RecordTranscriptionUnavailable() =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.DictationTranscriptionFailed,
            AppFailureCategory.AsrUnavailable,
            ErrorCode: AppErrorCode.ModelPackUnavailable));

    public void ShowTranscriptionUnavailable() =>
        _view.ShowStatus(DictationStatus.Advisory(
                Loc.T("Audio captured, but local transcription is unavailable"), StatusActions.OpenTranscription)
            .AboutTheTranscriptionEngine());

    public ITranscriptionFallback? TranscriptionFallback => parts.Shell.Engine() as ITranscriptionFallback;

    public void ShowRecoveringSpeech() =>
        // No Discard: that button removes a recording being rescued after a crash, never this take. Ref: #650.
        _view.ShowStatus(DictationStatus.RecoveringSpeech());

    public void RecordSalvageEvent(
        AppEventCode eventCode,
        AppFailureCategory? failure = null,
        AppErrorCode? errorCode = null,
        long? elapsedMilliseconds = null) =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            eventCode,
            Failure: failure ?? AppFailureCategory.None,
            ElapsedMilliseconds: elapsedMilliseconds,
            ErrorCode: errorCode));

    public void ShowTranscribing() => ShowWorking(parts);

    public void ShowTranscribing(bool maxDurationReached)
    {
        if (maxDurationReached)
        {
            _view.ShowStatus(DictationStatus.Processing(OverlayPillCatalog.MaxDurationTranscribingText));
            return;
        }

        ShowWorking(parts);
    }

    /// <summary>The working pill. While the speech model still loads it says so, and changes by itself (#755).</summary>
    /// <remarks>
    /// ONLY THE WORDS DIFFER: nothing here waits, and no step moves. The later line replaces the loading line and
    /// nothing else, so a failure, a cancel or a result that got there first stays.
    /// </remarks>
    internal static void ShowWorking(SessionCompositionParts parts)
    {
        var view = parts.Shell.View;
        var working = DictationStatus.Processing(Loc.T("Transcribing locally..."));
        var engine = parts.Shell.Engine() as IPreloadableTranscriptionEngine;
        var load = engine?.Loading;
        if (load is null && parts.Runtime.IsColdStartEngineInitializing?.Invoke() != true)
        {
            view.ShowStatus(working);
            return;
        }

        // The engine's own model: another may be standing in for the chosen one. Not known before there is one.
        var warming = DictationStatus.Processing(engine?.Model is { } model
            ? Loc.Format("Transcribing in a moment, {0} is warming up", SpeechModels.For(model).Name)
            : Loc.T("Transcribing in a moment, the speech model is warming up"));
        view.ShowStatus(warming);
        if (load is not null)
        {
            _ = SayWhenLoadedAsync(view, load, working.ReplacingOnly(warming.Text));
        }
    }

    private static async Task SayWhenLoadedAsync(ISessionView view, Task load, DictationStatus working)
    {
        // Back on the caller's thread, which is the window's: the load itself runs beside the take.
        await load.ConfigureAwait(true);
        view.ShowStatus(working);
    }

    public void RecordTranscriptionStarted(long? sinceRecordingEndedMilliseconds = null) =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.DictationTranscriptionStarted,
            ElapsedMilliseconds: sinceRecordingEndedMilliseconds));

    private sealed record LanguageQualityObservation(string? Language, double? Confidence);

    private readonly object _languageQualityLock = new();
    private LanguageQualityObservation? _lastLanguageObservation;
    private DictationSessionId? _loggedEmptyAsrSessionId;

    public void RecordTranscriptionFinished(Transcript transcript, long elapsedMilliseconds)
    {
        var isEmptyClean = !transcript.UsedFallback && string.IsNullOrWhiteSpace(transcript.Text);
        lock (_languageQualityLock)
        {
            _lastLanguageObservation = transcript.DetectedLanguage is not null
                ? new LanguageQualityObservation(
                    transcript.DetectedLanguage,
                    transcript.DetectedLanguageConfidence)
                : null;
            if (isEmptyClean)
            {
                _loggedEmptyAsrSessionId = transcript.SessionId;
            }
        }

        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            transcript.UsedFallback
                ? AppEventCode.DictationTranscriptionDegraded
                : isEmptyClean
                    ? AppEventCode.DictationTranscriptionEmpty
                    : AppEventCode.DictationTranscriptionCompleted,
            transcript.UsedFallback
                ? transcript.DegradedError is null
                    ? AppFailureCategory.Unknown
                    : AppFailureCategories.For(transcript.DegradedError)
                : AppFailureCategory.None,
            elapsedMilliseconds,
            ErrorCode: transcript.UsedFallback ? transcript.DegradedError?.Code : null,
            RecognitionLanguage: DiagnosticRecognitionLanguages.From(transcript.RecognitionLanguage)));
    }

    public void RecordTranscriptionFailed(AppError? failure, long elapsedMilliseconds) =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.DictationTranscriptionFailed,
            AppFailureCategories.For(failure),
            elapsedMilliseconds,
            ErrorCode: failure?.Code));

    public void ShowTranscriptionFailed(bool recordingKept) =>
        _view.ShowStatus(recordingKept
            ? DictationStatus.Advisory(
                Loc.T("This dictation could not be transcribed. Its recording is safe and is transcribed the next time EnviousWispr starts."))
            : DictationStatus.Error(Loc.T("This dictation could not be transcribed. If it happens again, restart EnviousWispr.")));

    public void ShowDelivering(TextDeliveryOptions options) =>
        _view.ShowStatus(DeliveryStatusReport.Delivering(options));

    public void RecordDeliveryStarted() =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.TextDeliveryStarted));

    public void RecordDelivery(DeliveryResult delivery, long elapsedMilliseconds)
    {
        var eventCode = delivery switch
        {
            { Delivered: true } => AppEventCode.TextDeliveryCompleted,
            { ClipboardFallback: true, RefusalReason: TextDeliveryRefusalReason.None } =>
                AppEventCode.TextDeliveryClipboardFallback,
            { ClipboardFallback: true } => AppEventCode.TextDeliveryRefused,
            _ => AppEventCode.TextDeliveryFailed,
        };
        var errorCode = DeliveryErrorCodes.For(delivery.RefusalReason);
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            eventCode,
            delivery.Delivered ? AppFailureCategory.None : AppFailureCategory.TextDelivery,
            elapsedMilliseconds,
            ErrorCode: errorCode,
            // A FAULT SAYS WHERE AND WHAT FAMILY, AND NOTHING ELSE: the stage it was thrown in and the
            // exception's kind, both fixed enums; never its type name or message.
            DeliveryStage: delivery.Fault?.Stage,
            Fault: delivery.Fault?.Kind,
            PasteKeys: delivery.PasteKeys));
        if (delivery.CaseDecision != CaseRepairDecision.None)
        {
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.TextDeliveryCaseEvaluated,
                AppFailureCategory.None,
                Changed: delivery.LowercasedFirst,
                CaseRepairDecision: delivery.CaseDecision));
        }
        if (DeliveryClipboardDiagnostics.EntryFor(delivery, DateTimeOffset.UtcNow) is { } clipboard)
        {
            _logger.Write(clipboard);
        }

        var arrivalEvent = delivery.ArrivalStatus switch
        {
            PasteArrivalStatus.Confirmed => (AppEventCode?)AppEventCode.TextDeliveryArrivalConfirmed,
            PasteArrivalStatus.NotObserved => AppEventCode.TextDeliveryArrivalNotObserved,
            PasteArrivalStatus.Unreadable => AppEventCode.TextDeliveryArrivalUnreadable,
            _ => null,
        };
        if (arrivalEvent is { } arrivalCode)
        {
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                arrivalCode,
                AppFailureCategory.None,
                delivery.ArrivalElapsedMilliseconds));
        }
    }

    public void ReportDelivery(DeliveryResult delivery, string? language) =>
        Report(delivery, language, shortfall: null);

    public void ReportDeliveryWithoutPolish(DeliveryResult delivery, string? language, PolishShortfall shortfall) =>
        Report(delivery, language, shortfall);

    private void Report(DeliveryResult delivery, string? language, PolishShortfall? shortfall)
    {
        LanguageQualityObservation? observation;
        lock (_languageQualityLock)
        {
            observation = _lastLanguageObservation;
            _lastLanguageObservation = null;
        }

        var matches = observation is not null &&
            string.Equals(language, observation.Language, StringComparison.OrdinalIgnoreCase);
        var report = DeliveryReport.For(
            delivery,
            matches ? observation!.Confidence : null,
            shortfall);
        var pill = report.Status();
        lock (_takes)
        {
            _ownPill = pill.State == DictationOverlayState.Hidden
                ? null
                : (delivery.SessionId,
                    parts.Clock.GetUtcNow() + TimeSpan.FromSeconds(
                        pill.DwellSeconds ?? OverlayPillCatalog.DefaultDwellSeconds(pill)) + PillClearMargin);
        }

        _view.ReportDelivery(report, language);
    }

    private static readonly TimeSpan PillClearMargin = TimeSpan.FromMilliseconds(250);
    private readonly Lock _takes = new();
    private DictationSessionId? _latestTake;
    private (DictationSessionId SessionId, DateTimeOffset Until)? _ownPill;

    /// <summary>Remembers the newest take, so a late notice about an older one is left unsaid.</summary>
    public void ObserveTake(object? sender, DictationSessionSnapshot session)
    {
        lock (_takes)
        {
            _latestTake = session.Id;
        }
    }

    public void ReportDictationCompleted(string text) => _view.ReportDictationCompleted(text);

    public void ReportHistoryNotSaved(DictationSessionId sessionId, AppErrorCode reason)
    {
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.HistorySaveFailed,
            reason == AppErrorCode.AccessDenied
                ? AppFailureCategory.AccessDenied
                : AppFailureCategory.StorageUnavailable,
            ErrorCode: reason));
        _ = SayAfterOwnPillAsync(sessionId, DictationStatus.HistoryNotSaved(reason));
    }

    public void ReportCutShort(DictationSessionId sessionId, AppErrorCode reason) =>
        _ = SayAfterOwnPillAsync(sessionId, DictationStatus.CutShort(reason));

    /// <remarks>
    /// AFTER THE TAKE'S OWN PILL, WHICH SAYS WHERE THE WORDS ARE, AND ONLY WHILE IT IS STILL THE NEWEST
    /// TAKE: said after the next dictation, it would read as if it were about that one (#627).
    /// </remarks>
    private async Task SayAfterOwnPillAsync(DictationSessionId sessionId, DictationStatus status)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        var wait = TimeSpan.Zero;
        lock (_takes)
        {
            if (_ownPill is { } own && own.SessionId == sessionId)
            {
                wait = own.Until - parts.Clock.GetUtcNow();
            }
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, parts.Clock).ConfigureAwait(false);
        }

        lock (_takes)
        {
            if (_latestTake is { } latest && latest != sessionId)
            {
                return;
            }
        }

        _view.ShowStatus(status);
    }

    public ScreenTake? CurrentScreenTake(DictationSessionId sessionId) => parts.Shell.ScreenTake?.Invoke(sessionId);

    public void LearnScreenName(ScreenNamePair name) => parts.Shell.LearnScreenName?.Invoke(name);

    public void NotifyPasteCompleted(PasteCompletedEvent paste) =>
        parts.Shell.OnPasteCompleted?.Invoke(paste);

    public bool LastCaptureWasMuted =>
        parts.Capture is EnviousWispr.Core.Audio.ISilentMicSampleSource { LastCaptureWasEndpointMuted: true };

    public void ShowZeroSignalAdvisory()
    {
        if (LastCaptureWasMuted)
        {
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.AudioDeviceMuted,
                AppFailureCategory.AudioUnavailable));
            _view.ShowStatus(DictationStatus.Advisory(
                Loc.T("Your microphone is muted in Windows. Unmute it in Sound Settings or press your mic mute key."),
                StatusActions.OpenMicrophone));
            return;
        }

        _view.ShowStatus(DictationStatus.Advisory(
            Loc.T("Audio isn't capturing. Your mic may be muted or disconnected. Please check your microphone settings."),
            StatusActions.OpenMicrophone));
    }

    public Task RetireWarmCaptureAsync() =>
        parts.Capture is EnviousWispr.Core.Audio.IWarmAudioCapture warm
            ? warm.TearDownWarmAsync()
            : Task.CompletedTask;

    /// <summary>True once <see cref="ShowEscapeRecoveryFinished"/> observed a saved Undo offer for this finalization.</summary>
    private int _escapeRecoveryUndoOffered;

    // IN macOS's WORDS WHERE IT OFFERS UNDO: the pill's title and the announcement that names both doors
    // back, Undo and History. Without the offer (the History write failed) Home can only offer Copy.
    public void ShowEscapeRecoveryFinished(bool undoOffered, bool saved)
    {
        Volatile.Write(ref _escapeRecoveryUndoOffered, undoOffered ? 1 : 0);
        if (undoOffered)
        {
            _view.ShowNotice(Loc.T("Dictation cancelled"), Loc.T("Press Undo to get it back, or find it in History."));
            return;
        }

        _view.ShowNotice(
            Loc.T("Escape Recovery finished"),
            saved
                ? Loc.T("The dictation is ready to copy in History and stays there for 24 hours unless you Keep it.")
                : Loc.T("The dictation is ready to copy in History."));
    }

    /// <remarks>
    /// THE STATUS LINE ONLY, NO PILL - except Escape Recovery with Undo offered, which surfaces the
    /// floating Undo pill directly above the user's app matching macOS.
    /// </remarks>
    public void ShowHeldStatus(FinalizationReport report)
    {
        var processed = report.Finalized?.Processed;
        var polishResult = report.Finalized?.Polish;
        var transcript = report.Transcript;
        var recoveryOnly = report.Outcome == FinalizationOutcome.EscapeRecovery;
        var undoOffered = Interlocked.Exchange(ref _escapeRecoveryUndoOffered, 0) == 1 && recoveryOnly;
        var cloudProvider = parts.Shell.CloudPolishProviderName();
        var isEmptyOutcome = processed is null || string.IsNullOrWhiteSpace(processed.Output.Text);
        if (isEmptyOutcome && transcript is not null)
        {
            var isMuted = parts.Capture is EnviousWispr.Core.Audio.ISilentMicSampleSource
            {
                LastCaptureWasEndpointMuted: true,
            };
            if (!isMuted)
            {
                // #1920 (.asrEmptyDespiteAudio): working mic produced non-zero audio that decoded empty;
                // ensure the empty-ASR observation is logged once and finish silently without a noisy alert.
                bool shouldLogObservation;
                lock (_languageQualityLock)
                {
                    shouldLogObservation = _loggedEmptyAsrSessionId != transcript.SessionId;
                    if (shouldLogObservation)
                    {
                        _loggedEmptyAsrSessionId = transcript.SessionId;
                    }
                }

                if (shouldLogObservation)
                {
                    _logger.Write(new AppLogEntry(
                        DateTimeOffset.UtcNow,
                        AppEventCode.DictationTranscriptionEmpty,
                        AppFailureCategory.None,
                        RecognitionLanguage: DiagnosticRecognitionLanguages.From(transcript.RecognitionLanguage)));
                }

                _view.ShowStatus(DictationStatus.Quiet("Idle"));
                return;
            }
        }

        DictationStatus status = processed is null || string.IsNullOrWhiteSpace(processed.Output.Text)
                ? DictationStatus.Quiet(Loc.T("No speech detected"))
                : undoOffered
                    ? DictationStatus.EscapeRecovery(Loc.T("Dictation cancelled"), StatusActions.UndoEscapeRecovery)
                : recoveryOnly
                    ? DictationStatus.Quiet(Loc.T("Escape Recovery finished. Text is ready to copy"))
                : processed.IsDegraded
                ? DictationStatus.Quiet(Loc.T("Transcribed and cleaned locally with a safe fallback"))
                : polishResult is { UsedFallback: true }
                    ? DictationStatus.Quiet(PolishFallbackStatus(polishResult, report.PolishProviderId))
                : polishResult is { UsedFallback: false }
                    ? cloudProvider is null
                        ? DictationStatus.Quiet(Loc.T("Transcribed and polished locally"))
                        : DictationStatus.Quiet(
                            Loc.Format("Transcribed and polished directly with {0}", cloudProvider))
                : transcript is { UsedFallback: true }
                    ? DictationStatus.Quiet(
                        transcript.DegradedError?.Code is AppErrorCode.RuntimeProviderUnavailable or AppErrorCode.RuntimeProviderIncompatible
                            ? Loc.T("Transcribed and cleaned locally with CPU fallback")
                            : Loc.T("Transcribed and cleaned locally with a safe fallback"))
                    : DictationStatus.Quiet(Loc.T("Transcribed and cleaned locally"));
        _view.ShowStatus(status);
    }

    public void RecordDictationCompleted(long waitMilliseconds, DictationTakeOutcome? accepted) =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            accepted is null ? AppEventCode.DictationFinalizationWait : AppEventCode.DictationCompleted,
            AppFailureCategory.None,
            waitMilliseconds,
            TakeOutcome: accepted));

    private static string PolishFallbackStatus(PolishResult result, string? providerId) =>
        string.Equals(providerId, "ollama", StringComparison.Ordinal)
            ? OllamaFallbackStatus(result)
            : result.Error?.Code switch
            {
                AppErrorCode.PolishProviderUnavailable => Loc.T("Cleaned locally; AI polish is not available"),
                AppErrorCode.PolishTimedOut => Loc.T("Cleaned locally; AI polish timed out"),
                AppErrorCode.PolishOutputTruncated => Loc.T("Cleaned locally; AI polish returned incomplete text"),
                _ => Loc.T("Cleaned locally; AI polish failed safely"),
            };

    private static string OllamaFallbackStatus(PolishResult result) => result.Error?.Code switch
    {
        AppErrorCode.PolishEndpointInvalid =>
            Loc.T("Cleaned locally; Ollama endpoint must point to this PC"),
        AppErrorCode.PolishRemoteModelDisallowed =>
            Loc.T("Cleaned locally; hosted Ollama models are disabled"),
        AppErrorCode.PolishModelUnavailable =>
            Loc.T("Cleaned locally; the selected Ollama model is not installed"),
        AppErrorCode.PolishTimedOut =>
            Loc.T("Cleaned locally; Ollama timed out"),
        AppErrorCode.PolishProviderUnavailable =>
            Loc.T("Cleaned locally; Ollama is offline"),
        AppErrorCode.PolishOutputTruncated =>
            Loc.T("Cleaned locally; Ollama returned incomplete text"),
        _ => Loc.T("Cleaned locally; AI polish failed safely"),
    };
}

/// <summary>The buttons an advisory can carry.</summary>
/// <remarks>
/// ONE INSTANCE RATHER THAN ONE PER ROW. Several sentences send the user to the same page, and
/// several copies of the same two words is how one of them ends up saying something else.
/// </remarks>
public static class StatusActions
{
    /// <summary>The button an advisory about the cleanup provider carries.</summary>
    public static readonly PillAction OpenPolish = DictationStatus.OpenPolishAction;

    /// <summary>The button an advisory about the speech engine carries.</summary>
    public static readonly PillAction OpenTranscription =
        new(Loc.T("Open settings"), PillActionKind.OpenTranscriptionSettings, Loc.T("Open transcription settings"));

    /// <summary>The button an advisory about the microphone carries.</summary>
    public static readonly PillAction OpenMicrophone =
        new(Loc.T("Open settings"), PillActionKind.OpenMicrophoneSettings, Loc.T("Open microphone settings"));

    /// <summary>The one-shot Undo button shown on the floating Escape Recovery pill.</summary>
    public static readonly PillAction UndoEscapeRecovery =
        new(Loc.T("Undo"), PillActionKind.UndoEscapeRecovery, Loc.T("Undo cancelled dictation"));
}
