using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Sessions;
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
                "Audio captured, but local transcription is unavailable", StatusActions.OpenTranscription)
            .AboutTheTranscriptionEngine());

    public ITranscriptionFallback? TranscriptionFallback => parts.Shell.Engine() as ITranscriptionFallback;

    public void ShowRecoveringSpeech() =>
        _view.ShowStatus(DictationStatus.Recovering("Recovering speech..."));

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

    public void ShowTranscribing() =>
        _view.ShowStatus(DictationStatus.Processing("Transcribing locally..."));

    public void ShowTranscribing(bool maxDurationReached)
    {
        if (maxDurationReached)
        {
            _view.ShowStatus(DictationStatus.Processing(OverlayPillCatalog.MaxDurationTranscribingText));
            return;
        }

        _view.ShowStatus(DictationStatus.Processing("Transcribing locally..."));
    }

    public void RecordTranscriptionStarted() =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.DictationTranscriptionStarted));

    private sealed record LanguageQualityObservation(string? Language, double? Confidence, double? Margin);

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
                    transcript.DetectedLanguageConfidence,
                    transcript.DetectedLanguageMargin)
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

    public void ShowTranscriptionFailed() =>
        _view.ShowStatus(DictationStatus.Error("Local transcription failed safely"));

    public void ShowDelivering() =>
        _view.ShowStatus(DictationStatus.Processing("Delivering to the app you started in..."));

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
        Report(delivery, language, polishFailed: false);

    public void ReportDeliveryWithoutPolish(DeliveryResult delivery, string? language) =>
        Report(delivery, language, polishFailed: true);

    private void Report(DeliveryResult delivery, string? language, bool polishFailed)
    {
        LanguageQualityObservation? observation;
        lock (_languageQualityLock)
        {
            observation = _lastLanguageObservation;
            _lastLanguageObservation = null;
        }

        var matches = observation is not null &&
            string.Equals(language, observation.Language, StringComparison.OrdinalIgnoreCase);
        _view.ReportDelivery(
            DeliveryReport.For(
                delivery,
                matches ? observation!.Confidence : null,
                matches ? observation!.Margin : null,
                polishFailed),
            language);
    }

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
                "Your microphone is muted in Windows. Unmute it in Sound Settings or press your mic mute key.",
                StatusActions.OpenMicrophone));
            return;
        }

        _view.ShowStatus(DictationStatus.Advisory(
            "Audio isn't capturing. Your mic may be muted or disconnected. Please check your microphone settings.",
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
    public void ShowEscapeRecoveryFinished(bool undoOffered)
    {
        Volatile.Write(ref _escapeRecoveryUndoOffered, undoOffered ? 1 : 0);
        if (undoOffered)
        {
            _view.ShowNotice("Dictation cancelled", "Press Undo to get it back, or find it in History.");
            return;
        }

        _view.ShowNotice(
            "Escape Recovery finished",
            "The dictation is ready to copy on Home and stays in History for 24 hours unless you Keep it.");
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
                ? DictationStatus.Quiet("No speech detected")
                : undoOffered
                    ? DictationStatus.EscapeRecovery("Dictation cancelled", StatusActions.UndoEscapeRecovery)
                : recoveryOnly
                    ? DictationStatus.Quiet("Escape Recovery finished. Text is ready to copy")
                : processed.IsDegraded
                ? DictationStatus.Quiet("Transcribed and cleaned locally with a safe fallback")
                : polishResult is { UsedFallback: true }
                    ? DictationStatus.Quiet(PolishFallbackStatus(polishResult, report.PolishProviderId))
                : polishResult is { UsedFallback: false }
                    ? cloudProvider is null
                        ? DictationStatus.Quiet("Transcribed and polished locally")
                        : DictationStatus.Quiet(
                            $"Transcribed and polished directly with {cloudProvider}")
                : transcript is { UsedFallback: true }
                    ? DictationStatus.Quiet(
                        transcript.DegradedError?.Code is AppErrorCode.RuntimeProviderUnavailable or AppErrorCode.RuntimeProviderIncompatible
                            ? "Transcribed and cleaned locally with CPU fallback"
                            : "Transcribed and cleaned locally with a safe fallback")
                    : DictationStatus.Quiet("Transcribed and cleaned locally");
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
                AppErrorCode.PolishProviderUnavailable => "Cleaned locally; AI polish is not available",
                AppErrorCode.PolishTimedOut => "Cleaned locally; AI polish timed out",
                AppErrorCode.PolishOutputTruncated => "Cleaned locally; AI polish returned incomplete text",
                _ => "Cleaned locally; AI polish failed safely",
            };

    private static string OllamaFallbackStatus(PolishResult result) => result.Error?.Code switch
    {
        AppErrorCode.PolishEndpointInvalid =>
            "Cleaned locally; Ollama endpoint must point to this PC",
        AppErrorCode.PolishRemoteModelDisallowed =>
            "Cleaned locally; hosted Ollama models are disabled",
        AppErrorCode.PolishModelUnavailable =>
            "Cleaned locally; the selected Ollama model is not installed",
        AppErrorCode.PolishTimedOut =>
            "Cleaned locally; Ollama timed out",
        AppErrorCode.PolishProviderUnavailable =>
            "Cleaned locally; Ollama is offline",
        AppErrorCode.PolishOutputTruncated =>
            "Cleaned locally; Ollama returned incomplete text",
        _ => "Cleaned locally; AI polish failed safely",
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
    public static readonly PillAction OpenPolish =
        new("Open settings", PillActionKind.OpenPolishSettings, "Open AI polish settings");

    /// <summary>The button an advisory about the speech engine carries.</summary>
    public static readonly PillAction OpenTranscription =
        new("Open settings", PillActionKind.OpenTranscriptionSettings, "Open transcription settings");

    /// <summary>The button an advisory about the microphone carries.</summary>
    public static readonly PillAction OpenMicrophone =
        new("Open settings", PillActionKind.OpenMicrophoneSettings, "Open microphone settings");

    /// <summary>The one-shot Undo button shown on the floating Escape Recovery pill.</summary>
    public static readonly PillAction UndoEscapeRecovery =
        new("Undo", PillActionKind.UndoEscapeRecovery, "Undo cancelled dictation");
}
