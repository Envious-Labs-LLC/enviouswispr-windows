using EnviousWispr.Core.Sessions;
using System.Diagnostics;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Screen;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Pipeline;

/// <summary>How a finalisation ended.</summary>
public enum FinalizationOutcome
{
    /// <summary>No speech engine was available; the capture is acknowledged and the session reset.</summary>
    EngineUnavailable,

    /// <summary>The speech engine failed; the session is reset and the words are not lost to recovery.</summary>
    TranscriptionFailed,

    /// <summary>The text reached the app it was started in, or the clipboard caught it.</summary>
    Delivered,

    /// <summary>Delivery was attempted and refused; the text is held for the person.</summary>
    DeliveryRefused,

    /// <summary>Nothing was delivered by design: no text, no delivery target, or the session had moved on.</summary>
    Held,

    /// <summary>An Escape Recovery: the words are kept, nothing is delivered.</summary>
    EscapeRecovery,
}

/// <summary>Everything the runner knows at the end, for the shell to render and log from.</summary>
public sealed record FinalizationReport(
    FinalizationOutcome Outcome,
    Transcript? Transcript = null,
    FinalizedTranscript? Finalized = null,
    DeliveryResult? Delivery = null,
    AppError? TranscriptionError = null,
    long TranscriptionMilliseconds = 0,
    string? PolishProviderId = null);

/// <summary>
/// The shell's half of a finalisation: what is rendered, what is logged, and the one operation that
/// still lives there - the audio archive.
/// </summary>
public interface ISessionFinalizationEffects
{
    /// <summary>The speech engine in force, or null when none is loaded.</summary>
    ITranscriptionEngine? Engine { get; }

    /// <summary>What has been read from the window this take started in, or null.</summary>
    ScreenTake? CurrentScreenTake(DictationSessionId sessionId) => null;

    /// <summary>A name read from the screen arrived in the box and is worth a place in the Dictionary.</summary>
    void LearnScreenName(ScreenNamePair name) { }

    /// <summary>Awaits in-flight cold-start engine initialization if an engine has not settled yet.</summary>
    Task WaitUntilEngineReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The delivery route, or null when the shell has none.</summary>
    ITextDelivery? Delivery { get; }

    /// <summary>
    /// The settings the text decisions run under, read AFTER transcription, at the moment they are
    /// needed. A custom word or a cleanup switch saved while the speech engine was still working
    /// reaches this dictation, which is what the shell always did by reading its fields there.
    /// </summary>
    FinalizationOptions CurrentOptions();

    /// <summary>Keeps the take's audio for replay where the build allows it; a no-op in release builds.</summary>
    void ArchiveAudio(CapturedAudio audio);

    void RecordTranscriptionUnavailable();

    void ShowTranscriptionUnavailable();

    void ShowTranscribing();

    void ShowTranscribing(bool maxDurationReached) => ShowTranscribing();

    /// <param name="sinceRecordingEndedMilliseconds">How long transcription waited after the recording was complete.</param>
    void RecordTranscriptionStarted(long? sinceRecordingEndedMilliseconds = null);

    void RecordTranscriptionFinished(Transcript transcript, long elapsedMilliseconds);

    void RecordTranscriptionFailed(AppError? failure, long elapsedMilliseconds);

    /// <summary>Says the take could not be transcribed, and whether its recording is kept for the next start.</summary>
    void ShowTranscriptionFailed(bool recordingKept);

    void ShowDelivering(TextDeliveryOptions options);

    void RecordDeliveryStarted();

    void RecordDelivery(DeliveryResult delivery, long elapsedMilliseconds);

    /// <summary>Disarms the Escape cancel hook when transcription finishes and polish/delivery begins.</summary>
    void DisarmCancel()
    {
    }

    /// <summary>The delivered outcome on screen, with the language offer that may follow it.</summary>
    void ReportDelivery(DeliveryResult delivery, string? language);

    /// <summary>History did not keep this take's words; the person is told after their own status. Ref: #627.</summary>
    void ReportHistoryNotSaved(DictationSessionId sessionId, AppErrorCode reason);

    /// <summary>The words of a take that reached the person, pasted or copied. Never stored or sent from here.</summary>
    void ReportDictationCompleted(string text) { }

    /// <summary>The capture ended by itself, so the words may stop short; said after the take's own status. Ref: #621.</summary>
    void ReportCutShort(DictationSessionId sessionId, AppErrorCode reason);

    /// <summary>A delivery whose polish or translation was asked for and did not happen.</summary>
    void ReportDeliveryWithoutPolish(DeliveryResult delivery, string? language, PolishShortfall shortfall) =>
        ReportDelivery(delivery, language);

    /// <summary>Notifies the Self-Learning Dictionary watcher when dictated text was pasted into a target.</summary>
    void NotifyPasteCompleted(PasteCompletedEvent paste)
    {
    }

    /// <summary>An Escape Recovery kept the words; <paramref name="undoOffered"/> says whether Home offers its one-shot Undo.</summary>
    void ShowEscapeRecoveryFinished(bool undoOffered, bool saved);

    /// <summary>The final status line for a dictation that was not delivered.</summary>
    void ShowHeldStatus(FinalizationReport report);

    /// <summary>Whether Windows reported the microphone muted for the capture just ended.</summary>
    bool LastCaptureWasMuted => false;

    /// <summary>Surfaces an advisory when the completed capture delivered only exact digital silence.</summary>
    void ShowZeroSignalAdvisory() => ShowHeldStatus(new FinalizationReport(FinalizationOutcome.Held));

    /// <summary>Tears down any warm-idle capture after a whole-zero recording so the next take opens cleanly.</summary>
    Task RetireWarmCaptureAsync() => Task.CompletedTask;

    /// <summary>Optional fallback engine (for example CPU fallback) when active worker salvage fails or repeats.</summary>
    ITranscriptionFallback? TranscriptionFallback => null;

    /// <summary>Displays calm in-session recovery feedback while restarting a crashed worker or switching to CPU fallback.</summary>
    void ShowRecoveringSpeech() => ShowTranscribing();

    /// <summary>Writes a privacy-safe salvage lifecycle telemetry entry.</summary>
    void RecordSalvageEvent(
        AppEventCode eventCode,
        AppFailureCategory? failure = null,
        AppErrorCode? errorCode = null,
        long? elapsedMilliseconds = null)
    {
    }

    /// <summary>
    /// One sample of how long a release was waited on, for every exit that started the wait. The take counts
    /// as a completed dictation only when <paramref name="accepted"/> says the words were pasted or copied.
    /// </summary>
    void RecordDictationCompleted(long waitMilliseconds, DictationTakeOutcome? accepted);
}

/// <summary>What the runner needs from the shell's settings at the moment a finalisation starts.</summary>
/// <param name="Snippets">The saved snippets and their keyword, read at the same moment as the words.</param>
public sealed record FinalizationOptions(
    IReadOnlyList<CustomWordEntry> CustomWords,
    DeterministicTextOptions TextOptions,
    SnippetVocabulary Snippets,
    PolishSetup? Polish,
    IReadOnlyList<string>? EnabledVocabularyPackIds = null,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>? VocabularyPackOverrides = null);

/// <summary>
/// Turns a finished capture into delivered text: the speech engine, the text decisions, delivery,
/// persistence and the session's completion, in the order the shell had. Runs without a window.
/// </summary>
/// <remarks>
/// EVERY LINE WRITTEN FROM HERE ON SAYS WHICH DICTATION IT BELONGED TO. The scope is ambient, so the
/// finalizer, persistence and delivery are joined without being handed anything, and one added next
/// month is joined on arrival.
///
/// THE WHOLE WAIT IS REPORTED, NOT THE SUM OF THE STAGES. A sum reports zero for every await between
/// them, which is exactly where an unexplained delay would hide. It is reported in a finally, so a
/// path that throws still reports what the user waited before it did - and the failure path is the
/// slowest.
///
/// DELIVERY IS ATTEMPTED ONLY WHEN THERE IS SOMETHING TO DELIVER AND SOMEWHERE TO DELIVER IT. An
/// Escape Recovery, blank text, a shell with no delivery route, or a session that has already moved on
/// each hold the text instead. A refused delivery holds it too, and says so on screen.
/// </remarks>
/// <summary>The record-to-deliver path as the executor asks for it: one call, one deadline token.</summary>
/// <remarks>
/// A SEAM FOR THE EXECUTOR'S OWN TESTS, NOT A SECOND OWNER. <see cref="SessionFinalizationRunner"/> is
/// the one production implementation; the executor's unit tests substitute a fake that can be held
/// open, so they can prove what the executor does around a finalisation without the finalizer, the
/// persistence and an engine behind it. The composed tests run the real runner.
/// </remarks>
public interface ISessionFinalization
{
    /// <summary>Admission has closed: a finalisation that has not yet issued its delivery delivers nothing from now on, and keeps the words for recovery.</summary>
    void CloseDelivery()
    {
    }

    /// <summary>Atomically claims the Escape cancellation window before transcription completes; false once transcription has finished.</summary>
    bool TryAdmitEscape() => true;

    /// <summary>Promotes an in-flight transcription to Escape Recovery (hold words without delivering) while the Escape window is open.</summary>
    bool TryPromoteToEscapeRecovery() => false;

    /// <summary>True when Escape promoted the in-flight finalisation to Escape Recovery.</summary>
    bool IsPromotedToEscapeRecovery => false;

    /// <summary>True when Escape claimed the cancellation window before transcription completed.</summary>
    bool IsEscapeClaimed => false;

    /// <summary>Resets transcription-complete tracking as a release begins finalising.</summary>
    void ResetTranscriptionComplete()
    {
    }

    /// <summary>Turns captured audio into delivered (or held, or recovered) text, under a deadline.</summary>
    Task<FinalizationReport> RunAsync(
        DictationSessionId sessionId,
        CapturedAudio audio,
        bool recoveryOnly,
        CancellationToken cancellationToken);

    /// <summary>Turns captured audio into delivered (or held, or recovered) text, under a deadline.</summary>
    Task<FinalizationReport> RunAsync(
        DictationSessionId sessionId,
        CapturedAudio audio,
        bool recoveryOnly,
        bool maxDurationReached,
        CancellationToken cancellationToken) =>
        RunAsync(sessionId, audio, recoveryOnly, cancellationToken);

    /// <summary>Turns captured audio into delivered (or held, or recovered) text, under a deadline and frozen polish intent.</summary>
    Task<FinalizationReport> RunAsync(
        DictationSessionId sessionId,
        CapturedAudio audio,
        bool recoveryOnly,
        bool maxDurationReached,
        DictationPolishIntent polishIntent,
        DictationTranslationTarget? translationTarget,
        CancellationToken cancellationToken) =>
        RunAsync(sessionId, audio, recoveryOnly, maxDurationReached, cancellationToken);

    /// <summary>Turns captured audio into delivered (or held, or recovered) text, fenced to the active session token.</summary>
    Task<FinalizationReport> RunAsync(
        DictationSessionId sessionId,
        CapturedAudio audio,
        bool recoveryOnly,
        bool maxDurationReached,
        DictationPolishIntent polishIntent,
        DictationTranslationTarget? translationTarget,
        PublicationFence? takeFence,
        CancellationToken cancellationToken) =>
        RunAsync(
            sessionId,
            audio,
            recoveryOnly,
            maxDurationReached,
            polishIntent,
            translationTarget,
            cancellationToken);

    /// <summary>The same, told whether Escape Recovery was asked for: <c>recoveryOnly</c> is also set when the app is leaving.</summary>
    Task<FinalizationReport> RunAsync(
        DictationSessionId sessionId,
        CapturedAudio audio,
        bool recoveryOnly,
        bool maxDurationReached,
        DictationPolishIntent polishIntent,
        DictationTranslationTarget? translationTarget,
        bool escapeRecoveryRequested,
        PublicationFence? takeFence,
        CancellationToken cancellationToken,
        long? recordingEndedAt = null) =>
        RunAsync(
            sessionId,
            audio,
            recoveryOnly,
            maxDurationReached,
            polishIntent,
            translationTarget,
            takeFence,
            cancellationToken);
}

public sealed partial class SessionFinalizationRunner : ISessionFinalization
{
    /// <summary>Serialises the closure of delivery with its admission: a delivery is admitted or closed out, never both.</summary>
    private const int EscapeWindowOpen = 0;
    private const int EscapeWindowPromotedToRecovery = 1;
    private const int EscapeWindowClosedForDelivery = 2;
    private const int EscapeWindowClaimedByCancel = 3;

    private readonly object _deliveryAdmission = new();
    private bool _deliveryClosed;
    private int _escapeWindowState;

    public bool TryAdmitEscape()
    {
        lock (_deliveryAdmission)
        {
            // A take already held for Undo can still be thrown away, by a second Escape (#635).
            if (_escapeWindowState == EscapeWindowClosedForDelivery)
            {
                return false;
            }

            _escapeWindowState = EscapeWindowClaimedByCancel;
            return true;
        }
    }

    public bool TryPromoteToEscapeRecovery()
    {
        lock (_deliveryAdmission)
        {
            if (_escapeWindowState is not (EscapeWindowOpen or EscapeWindowPromotedToRecovery))
            {
                return false;
            }

            _escapeWindowState = EscapeWindowPromotedToRecovery;
            return true;
        }
    }

    public bool IsPromotedToEscapeRecovery
    {
        get
        {
            lock (_deliveryAdmission)
            {
                return _escapeWindowState == EscapeWindowPromotedToRecovery;
            }
        }
    }

    public bool IsEscapeClaimed
    {
        get
        {
            lock (_deliveryAdmission)
            {
                return _escapeWindowState == EscapeWindowClaimedByCancel;
            }
        }
    }

    public void ResetTranscriptionComplete()
    {
        lock (_deliveryAdmission)
        {
            _escapeWindowState = EscapeWindowOpen;
        }
    }

    private bool TryCloseEscapeWindow(out bool promotedToRecovery)
    {
        lock (_deliveryAdmission)
        {
            if (_escapeWindowState == EscapeWindowClaimedByCancel)
            {
                promotedToRecovery = false;
                return false;
            }

            promotedToRecovery = _escapeWindowState == EscapeWindowPromotedToRecovery;
            _escapeWindowState = EscapeWindowClosedForDelivery;
            return true;
        }
    }

    public void CloseDelivery()
    {
        lock (_deliveryAdmission)
        {
            _deliveryClosed = true;
        }
    }

    /// <summary>Whether delivery is still open, read for an early answer before the transition is asked for.</summary>
    private bool DeliveryOpen()
    {
        lock (_deliveryAdmission)
        {
            return !_deliveryClosed;
        }
    }

    /// <summary>
    /// Admits a delivery, under the same lock the closure takes: true and the delivery is issued next
    /// with nothing awaited in between, false and it is never issued. A closure lands on one side or the
    /// other; an admitted delivery is left to settle, which the command it runs inside is accounted for.
    /// </summary>
    private bool TryAdmitDelivery()
    {
        lock (_deliveryAdmission)
        {
            return !_deliveryClosed;
        }
    }

    private readonly PushToTalkSessionController _controller;
    private readonly TranscriptFinalizer _finalizer;
    private readonly SessionPersistence _persistence;
    private readonly StreamingTranscriptionController _streaming;
    private readonly ISessionFinalizationEffects _effects;
    private readonly TimeProvider _clock;
    private readonly UatRuntimePhaseJournal? _phaseJournal;
    private readonly InSessionAudioSalvageBuffer? _salvageBuffer;
    private readonly TimeSpan _salvageRecoveryTimeout;

    public SessionFinalizationRunner(
        PushToTalkSessionController controller,
        TranscriptFinalizer finalizer,
        SessionPersistence persistence,
        StreamingTranscriptionController streaming,
        ISessionFinalizationEffects effects,
        TimeProvider clock,
        UatRuntimePhaseJournal? phaseJournal = null,
        InSessionAudioSalvageBuffer? salvageBuffer = null,
        TimeSpan? salvageRecoveryTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(finalizer);
        ArgumentNullException.ThrowIfNull(persistence);
        ArgumentNullException.ThrowIfNull(streaming);
        ArgumentNullException.ThrowIfNull(effects);
        ArgumentNullException.ThrowIfNull(clock);
        _controller = controller;
        _finalizer = finalizer;
        _persistence = persistence;
        _streaming = streaming;
        _effects = effects;
        _clock = clock;
        _phaseJournal = phaseJournal ?? UatRuntimePhaseJournal.FromEnvironment();
        _salvageBuffer = salvageBuffer ?? streaming.SalvageBuffer;
        _salvageRecoveryTimeout = salvageRecoveryTimeout ?? TimeSpan.FromSeconds(15);
    }

    public Task<FinalizationReport> RunAsync(
        DictationSessionId sessionId,
        CapturedAudio audio,
        bool recoveryOnly,
        CancellationToken cancellationToken) =>
        RunAsync(
            sessionId,
            audio,
            recoveryOnly,
            maxDurationReached: false,
            DictationPolishIntent.Configured,
            translationTarget: null,
            cancellationToken);

    public Task<FinalizationReport> RunAsync(
        DictationSessionId sessionId,
        CapturedAudio audio,
        bool recoveryOnly,
        bool maxDurationReached,
        CancellationToken cancellationToken) =>
        RunAsync(
            sessionId,
            audio,
            recoveryOnly,
            maxDurationReached,
            DictationPolishIntent.Configured,
            translationTarget: null,
            cancellationToken);

    public Task<FinalizationReport> RunAsync(
        DictationSessionId sessionId,
        CapturedAudio audio,
        bool recoveryOnly,
        bool maxDurationReached,
        DictationPolishIntent polishIntent,
        DictationTranslationTarget? translationTarget,
        CancellationToken cancellationToken) =>
        RunAsync(
            sessionId,
            audio,
            recoveryOnly,
            maxDurationReached,
            polishIntent,
            translationTarget,
            takeFence: null,
            cancellationToken);

    public Task<FinalizationReport> RunAsync(
        DictationSessionId sessionId,
        CapturedAudio audio,
        bool recoveryOnly,
        bool maxDurationReached,
        DictationPolishIntent polishIntent,
        DictationTranslationTarget? translationTarget,
        PublicationFence? takeFence,
        CancellationToken cancellationToken) =>
        RunAsync(
            sessionId,
            audio,
            recoveryOnly,
            maxDurationReached,
            polishIntent,
            translationTarget,
            escapeRecoveryRequested: recoveryOnly,
            takeFence,
            cancellationToken);

    public async Task<FinalizationReport> RunAsync(
        DictationSessionId sessionId,
        CapturedAudio audio,
        bool recoveryOnly,
        bool maxDurationReached,
        DictationPolishIntent polishIntent,
        DictationTranslationTarget? translationTarget,
        bool escapeRecoveryRequested,
        PublicationFence? takeFence,
        CancellationToken cancellationToken,
        long? recordingEndedAt = null)
    {
        ArgumentNullException.ThrowIfNull(audio);
        using var dictation = DictationScope.Begin(sessionId.Value);
        var effectiveFence = takeFence ?? new PublicationFence();
        await _effects.WaitUntilEngineReadyAsync(cancellationToken).ConfigureAwait(false);
        var engine = _effects.Engine;

        if (engine is null)
        {
            _salvageBuffer?.Clear(sessionId);
            // No words came of this take, so its recording stays for the next launch. Ref #577.
            _effects.RecordTranscriptionUnavailable();
            await CompleteAndResetAsync(sessionId, DictationTakeOutcome.Failed, AppErrorCode.ModelPackUnavailable).ConfigureAwait(false);
            _effects.ShowTranscriptionUnavailable();
            return new FinalizationReport(FinalizationOutcome.EngineUnavailable);
        }

        // HOW THE CAPTURE ENDED is read off the take as captured: salvaged audio does not carry it.
        var cutShort = audio.Error?.Code;
        var microphoneRemoved = cutShort == AppErrorCode.AudioDeviceLost;
        var audioForTranscription = _salvageBuffer?.ResolveFinalAudio(sessionId, audio, out _) ?? audio;
        if (audioForTranscription.Samples.Length > 0)
        {
            var trimmed = SilentMicNoticePolicy.TrimTrailingExactZeros(
                audioForTranscription.Samples,
                audioForTranscription.DrainedPreRollSampleCount,
                out var isWholeZero);
            if (isWholeZero)
            {
                _salvageBuffer?.Clear(sessionId);
                await _persistence.DiscardAudioSpoolAsync(sessionId).ConfigureAwait(false);
                _effects.ArchiveAudio(audioForTranscription);
                var muted = _effects.LastCaptureWasMuted;
                await _effects.RetireWarmCaptureAsync().ConfigureAwait(false);
                await CompleteAndResetAsync(
                    sessionId,
                    DictationTakeOutcome.NoSound,
                    muted ? AppErrorCode.AudioDeviceMuted : null).ConfigureAwait(false);
                _effects.ShowZeroSignalAdvisory();
                return new FinalizationReport(FinalizationOutcome.Held);
            }

            if (trimmed.Length < audioForTranscription.Samples.Length)
            {
                audioForTranscription = audioForTranscription with { Samples = trimmed };
            }
        }

        var midCaptureWorkerDied = _streaming.WasWorkerDeathObservedInSession(sessionId) ||
            (_salvageBuffer?.WasWorkerFailureObserved(sessionId) == true);
        var salvageAttempted = false;
        if (midCaptureWorkerDied)
        {
            salvageAttempted = true;
            _salvageBuffer?.FreezeAudio(
                sessionId,
                audioForTranscription,
                (engine as ISalvageableWorkerEngine)?.CurrentWorkerGeneration ?? 0,
                "mid-capture-worker-death");
            _streaming.InvalidateHeadStartForSalvage(sessionId);
            _effects.ShowRecoveringSpeech();
        }
        else
        {
            _effects.ShowTranscribing(maxDurationReached);
        }

        _effects.RecordTranscriptionStarted(recordingEndedAt is { } ended
            ? (long)_clock.GetElapsedTime(ended).TotalMilliseconds
            : null);
        var waitTimer = Stopwatch.StartNew();
        DictationTakeOutcome? accepted = null;
        _effects.ArchiveAudio(audioForTranscription);
        var timer = Stopwatch.StartNew();
        try
        {
            var transcript = await TranscribeOrSalvageAsync(
                    sessionId,
                    audioForTranscription,
                    engine,
                    midCaptureWorkerDied,
                    effectiveFence,
                    onSalvageStarted: () => salvageAttempted = true,
                    cancellationToken)
                .ConfigureAwait(false);
            EnsureSessionAndFenceOpen(sessionId, effectiveFence, cancellationToken);
            timer.Stop();
            if (!TryCloseEscapeWindow(out var promotedToRecovery))
            {
                throw new OperationCanceledException(cancellationToken);
            }

            var escapeRequested = escapeRecoveryRequested || promotedToRecovery;
            recoveryOnly |= promotedToRecovery;
            _effects.DisarmCancel();
            _effects.RecordTranscriptionFinished(transcript, timer.ElapsedMilliseconds);
            var options = _effects.CurrentOptions();
            var targetAppName = TargetAppNameResolver.Resolve(_controller.CurrentSession?.Target);
            var finalized = await _finalizer
                .FinalizeAsync(
                    transcript,
                    options.CustomWords,
                    options.TextOptions,
                    options.Snippets,
                    options.Polish,
                    targetAppName: targetAppName,
                    enabledVocabularyPackIds: options.EnabledVocabularyPackIds,
                    vocabularyPackOverrides: options.VocabularyPackOverrides,
                    persistRecoveryText: true,
                    allowFastPolish: !recoveryOnly,
                    polishIntent: polishIntent,
                    translationTarget: translationTarget,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var processed = finalized.Processed;

            // NOT DELIVERED ONCE THE APP IS LEAVING. The recovery copy above is already written; a
            // delivery not yet issued when admission closed is not issued, and the words wait on Home
            // for the next launch. One already issued below is left to settle - it is never retried.
            // The early read spares the transition; the admission that counts is taken after it, under
            // the closure's own lock, with the issue following synchronously - so a closure that lands
            // between the two either finds the delivery not yet admitted (nothing is issued) or already
            // admitted (it is issued and settles inside the command the shutdown waits for).
            if (!recoveryOnly &&
                DeliveryOpen() &&
                !EdgeLineBreaks.IsNothing(processed.Output.Text) &&
                _effects.Delivery is { } delivery &&
                _controller.CurrentSession is { } pendingSession)
            {
                var deliveryTransition = await _controller
                    .BeginDeliveryAsync(sessionId, cancellationToken)
                    .ConfigureAwait(false);
                if (deliveryTransition.Kind == SessionTransitionKind.Delivering &&
                    !cancellationToken.IsCancellationRequested &&
                    _controller.CurrentSession?.Id == sessionId &&
                    TryAdmitDelivery() &&
                    effectiveFence.TryCommit(static () => { }))
                {
                    _effects.ShowDelivering(pendingSession.DeliveryOptions);
                    _effects.RecordDeliveryStarted();
                    _phaseJournal?.Record(UatRuntimePhase.DeliveryEntered, sessionId.Value);
                    var deliveryTimer = Stopwatch.StartNew();
                    var translatedLanguage = finalized.TranslatedLanguageCode;
                    var isTranslated = translatedLanguage is not null;
                    var language = translatedLanguage ?? DeliveryLanguagePolicy.For(transcript);
                    var lockedLanguage = isTranslated ? translatedLanguage : DeliveryLanguagePolicy.LockedLanguageFor(transcript);
                    var engineDetectsLanguage = isTranslated || DeliveryLanguagePolicy.EngineDetectsLanguage(transcript);
                    var protectedWords = DictationLanguageResolver.BuildProtectedWords(
                        options.CustomWords,
                        options.EnabledVocabularyPackIds,
                        options.VocabularyPackOverrides);
                    var result = await delivery.DeliverAsync(
                        new TextDeliveryRequest(
                            processed.Output,
                            pendingSession.Target,
                            language,
                            pendingSession.DeliveryOptions,
                            SnippetExpanded: finalized.SnippetsExpanded > 0,
                            ProtectedWords: protectedWords,
                            LockedLanguageCode: lockedLanguage,
                            EngineDetectsLanguage: engineDetectsLanguage,
                            Screen: _effects.CurrentScreenTake(sessionId),
                            TextBeforePolish: finalized.Processed.DeterministicText,
                            SavedWords:
                            [
                                .. options.CustomWords
                                    .Where(word => word.Origin == CustomWordOrigin.User)
                                    .Select(word => word.Replacement),
                            ],
                            Casual: options.TextOptions.CasualModeEnabled
                                ? new CasualTake(processed.LeftOffFullStop)
                                : null),
                        cancellationToken).ConfigureAwait(false);
                    deliveryTimer.Stop();
                    _phaseJournal?.Record(UatRuntimePhase.DeliveryReturned, sessionId.Value);
                    _effects.RecordDelivery(result, deliveryTimer.ElapsedMilliseconds);
                    if (result.NothingToWrite)
                    {
                        // Only line breaks, and this target takes none: the take ends as one with no words (#770).
                        await _persistence.DiscardAudioSpoolAsync(sessionId).ConfigureAwait(false);
                        _salvageBuffer?.Clear(sessionId);
                        await CompleteAndResetAsync(sessionId, DictationTakeOutcome.NoSpeech).ConfigureAwait(false);
                        return new FinalizationReport(
                            FinalizationOutcome.Held,
                            transcript,
                            finalized,
                            TranscriptionMilliseconds: timer.ElapsedMilliseconds);
                    }
                    if (result.Delivered || result.ClipboardFallback)
                    {
                        await _persistence.ClearRecoveryTextAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        _persistence.ShowPendingRecovery();
                    }

                    var outcome = result switch
                    {
                        { ClipboardFallback: true } => DictationTakeOutcome.ClipboardOnly,
                        { Delivered: true, Route: TextDeliveryRoute.ClipboardOnly } => DictationTakeOutcome.ClipboardOnly,
                        { Delivered: true } => DictationTakeOutcome.Pasted,
                        // A delivery the quit cut short is not a delivery that refused the words.
                        { RefusalReason: TextDeliveryRefusalReason.Cancelled or TextDeliveryRefusalReason.DeliveryDisposed }
                            when _persistence.IsExitPreservationActive => DictationTakeOutcome.Interrupted,
                        _ => DictationTakeOutcome.NotDelivered,
                    };
                    accepted = outcome is DictationTakeOutcome.Pasted or DictationTakeOutcome.ClipboardOnly ? outcome : null;
                    await CompleteAndResetAsync(sessionId, outcome, DeliveryErrorCodes.For(result.RefusalReason)).ConfigureAwait(false);
                    if (ShortfallFor(finalized, options.Polish?.Provider.ProviderId, result) is { } shortfall)
                    {
                        _effects.ReportDeliveryWithoutPolish(result, language, shortfall);
                    }
                    else
                    {
                        _effects.ReportDelivery(result, language);
                    }

                    if (accepted is not null)
                    {
                        _effects.ReportDictationCompleted(processed.Output.Text);
                    }

                    if (result.Delivered &&
                        result.Route is TextDeliveryRoute.ClipboardPaste or TextDeliveryRoute.UiAutomationValue &&
                        result.ArrivalStatus != PasteArrivalStatus.Unreadable &&
                        // A spelling taken from the screen is not a word the person corrects back.
                        !result.ScreenSpellingApplied &&
                        !string.IsNullOrWhiteSpace(processed.Output.Text))
                    {
                        // Watched without its edge breaks: a box need not show them as they were sent (#770).
                        _effects.NotifyPasteCompleted(new PasteCompletedEvent(
                            EdgeLineBreaks.Keep(result.DeliveredText ?? processed.Output.Text, TextEdges.None),
                            pendingSession.Target,
                            language,
                            _clock.GetUtcNow()));
                    }

                    if (result is { Delivered: true, ScreenNameToLearn: { } name })
                    {
                        _ = LearnOnceSeenAsync(result, name);
                    }

                    _persistence.QueueHistorySaveAndSpoolCleanup(
                        sessionId,
                        async () =>
                        {
                            // ONE LATE SENTENCE A TAKE: History not keeping the words outranks their being
                            // cut short, as on the Mac, so this one waits for the save.
                            var historyRefused = false;
                            var saved = await _persistence.SaveHistoryAsync(
                                    transcript,
                                    processed.Output.Text,
                                    HistoryWriteIntent.Delivered(finalized.WasPolished, result.Delivered),
                                    finalized.SnippetMask,
                                    originalText: finalized.Processed.DeterministicText,
                                    languageCode: language,
                                    spokenLanguageCode: DeliveryLanguagePolicy.SpokenLanguageIfTranslated(finalized, transcript),
                                    polishProviderId: finalized.WasPolished ? options.Polish?.Provider.ProviderId : null,
                                    polishModelId: finalized.WasPolished ? options.Polish?.ModelId : null,
                                    audio: audioForTranscription,
                                    targetAppName: targetAppName,
                                    notSaved: reason =>
                                    {
                                        historyRefused = true;
                                        _effects.ReportHistoryNotSaved(sessionId, reason);
                                    },
                                    microphoneRemoved: microphoneRemoved,
                                    keepForPasteLast: true)
                                .ConfigureAwait(false);
                            if (cutShort is { } cut && !historyRefused)
                            {
                                _effects.ReportCutShort(sessionId, cut);
                            }

                            return saved;
                        },
                        deleteSpoolWhenHistoryDisabled: true);
                    _salvageBuffer?.Clear(sessionId);

                    return new FinalizationReport(
                        result.Delivered || result.ClipboardFallback
                            ? FinalizationOutcome.Delivered
                            : FinalizationOutcome.DeliveryRefused,
                        transcript,
                        finalized,
                        result,
                        TranscriptionMilliseconds: timer.ElapsedMilliseconds);
                }
            }

            // THE TARGET THE TAKE WAS AIMED AT, read before the reset lets go of the session: an Escape
            // Recovery's Undo puts the words back there, as the macOS pill returns to the frozen app and field.
            var frozenTarget = _controller.CurrentSession?.Target ?? default;
            // SAID AFTER THE TAKE'S OWN STATUS, not at the moment of the write, or that status would replace it.
            AppErrorCode? notSavedReason = null;
            var entryId = await _persistence.SaveHistoryAsync(
                    transcript,
                    processed.Output.Text,
                    recoveryOnly
                        ? HistoryWriteIntent.EscapeRecovery(finalized.WasPolished, _clock.GetUtcNow().AddHours(24))
                        : HistoryWriteIntent.Held(finalized.WasPolished),
                    finalized.SnippetMask,
                    originalText: finalized.Processed.DeterministicText,
                    languageCode: finalized.TranslatedLanguageCode ?? DeliveryLanguagePolicy.For(transcript),
                    spokenLanguageCode: DeliveryLanguagePolicy.SpokenLanguageIfTranslated(finalized, transcript),
                    polishProviderId: finalized.WasPolished ? options.Polish?.Provider.ProviderId : null,
                    polishModelId: finalized.WasPolished ? options.Polish?.ModelId : null,
                    audio: recoveryOnly ? null : audio,
                    targetAppName: targetAppName ?? TargetAppNameResolver.Resolve(frozenTarget),
                    notSaved: reason => notSavedReason = reason,
                    microphoneRemoved: microphoneRemoved,
                    keepForPasteLast: true,
                    cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
            _salvageBuffer?.Clear(sessionId);
            if (string.IsNullOrWhiteSpace(processed.Output.Text))
            {
                await _persistence.DiscardAudioSpoolAsync(sessionId).ConfigureAwait(false);
            }
            else if (!_persistence.IsExitPreservationActive || entryId is not null)
            {
                await _persistence.DeleteAudioSpoolAfterPersistenceAsync(sessionId, entryId).ConfigureAwait(false);
            }

            await CompleteAndResetAsync(
                sessionId,
                string.IsNullOrWhiteSpace(processed.Output.Text) ? DictationTakeOutcome.NoSpeech
                    : escapeRequested && entryId is not null ? DictationTakeOutcome.SavedAfterCancel
                    : DictationTakeOutcome.HeldForRecovery).ConfigureAwait(false);

            // UNDO IS OFFERED ONLY FOR WORDS DURABLY SAVED, beside their own copy on Home. A History write
            // that failed leaves nothing to read back at the press, and macOS never offers a restore for
            // a take it did not save; Copy on Home still has the words.
            var undoOffered = recoveryOnly &&
                entryId is { } savedEntry &&
                !string.IsNullOrWhiteSpace(processed.Output.Text) &&
                _persistence.OfferUndo(new EscapeRecoveryUndoOffer(processed.Output.SessionId, savedEntry, frozenTarget));
            _persistence.ShowPendingRecovery();
            if (recoveryOnly && !string.IsNullOrWhiteSpace(processed.Output.Text))
            {
                _effects.ShowEscapeRecoveryFinished(undoOffered, saved: notSavedReason is null);
            }

            var report = new FinalizationReport(
                recoveryOnly ? FinalizationOutcome.EscapeRecovery : FinalizationOutcome.Held,
                transcript,
                finalized,
                TranscriptionMilliseconds: timer.ElapsedMilliseconds,
                PolishProviderId: options.Polish?.Provider.ProviderId);
            _effects.ShowHeldStatus(report);
            if (notSavedReason is { } unsaved)
            {
                _effects.ReportHistoryNotSaved(sessionId, unsaved);
            }
            else if (cutShort is { } cut && !recoveryOnly && !string.IsNullOrWhiteSpace(processed.Output.Text))
            {
                // Nothing extra after Escape: the person ended that take, and its kept copy carries the mark.
                _effects.ReportCutShort(sessionId, cut);
            }

            return report;
        }
        catch (OperationCanceledException) when (_persistence.IsExitPreservationActive)
        {
            if (salvageAttempted && (_controller.CurrentSession is null || _controller.CurrentSession.Id == sessionId))
            {
                await AbortSalvageWorkersBestEffortAsync(engine, _effects.TranscriptionFallback).ConfigureAwait(false);
            }

            effectiveFence.TryAbandon();
            _salvageBuffer?.Clear(sessionId);
            // Keep encrypted audio spool intact on disk when shutdown cancels finalization inside the quit budget.
            throw;
        }
        catch (OperationCanceledException)
        {
            if (salvageAttempted && (_controller.CurrentSession is null || _controller.CurrentSession.Id == sessionId))
            {
                await AbortSalvageWorkersBestEffortAsync(engine, _effects.TranscriptionFallback).ConfigureAwait(false);
                _effects.RecordSalvageEvent(AppEventCode.AsrSalvageCancelled);
            }

            effectiveFence.TryAbandon();
            _salvageBuffer?.Clear(sessionId);
            // ONLY THE PERSON'S OWN CANCEL DELETES THE RECORDING. A time limit or anything else that
            // stops the work leaves words nobody has seen, so the next launch reads them. Ref #577.
            if (IsEscapeClaimed)
            {
                await _persistence.DiscardAudioSpoolAsync(sessionId).ConfigureAwait(false);
            }

            throw;
        }
        catch (TranscriptionEngineException exception)
        {
            effectiveFence.TryAbandon();
            _salvageBuffer?.Clear(sessionId);
            timer.Stop();
            _effects.RecordTranscriptionFailed(exception.Error, timer.ElapsedMilliseconds);
            // The recording file is finished beside the take (#663): asked once it is, and before the reset.
            await _persistence.WaitForRecordingCopyAsync(sessionId).ConfigureAwait(false);
            var recordingKept = _persistence.HoldsRecordingOf(sessionId);
            await CompleteAndResetAsync(sessionId, DictationTakeOutcome.Failed, exception.Error.Code).ConfigureAwait(false);
            _effects.ShowTranscriptionFailed(recordingKept);
            if (salvageAttempted && _persistence.HasPendingRecovery)
            {
                _persistence.ShowPendingRecovery();
            }

            return new FinalizationReport(
                FinalizationOutcome.TranscriptionFailed,
                TranscriptionError: exception.Error,
                TranscriptionMilliseconds: timer.ElapsedMilliseconds);
        }
        finally
        {
            waitTimer.Stop();
            _effects.RecordDictationCompleted(waitTimer.ElapsedMilliseconds, accepted);
        }
    }

    // Only a name that was seen to arrive is learned: a paste read back (after the paste call returns), or a direct
    // write that was verified.
    private async Task LearnOnceSeenAsync(DeliveryResult result, ScreenNamePair name)
    {
        var arrived = result.ArrivalStatus == PasteArrivalStatus.Confirmed ||
            result.Route == TextDeliveryRoute.UiAutomationValue ||
            (result.LaterArrival is { } later && await later.ConfigureAwait(false) == PasteArrivalStatus.Confirmed);
        if (arrived)
        {
            _effects.LearnScreenName(name);
        }
    }

    /// <summary>What to say when polish or translation was asked for and did not happen. Ref: #652.</summary>
    /// <remarks>
    /// A skipped or disabled polish is not a failed one, and a request stopped because the person changed the
    /// choice is not either. A cloud or Ollama cause is explained once; until polish works again the same
    /// cause gets the short line alone.
    /// </remarks>
    private PolishShortfall? ShortfallFor(FinalizedTranscript finalized, string? providerId, DeliveryResult delivery)
    {
        var polish = finalized.Polish;
        var failed = polish is { UsedFallback: true } && polish.Error?.Code != AppErrorCode.Cancelled;
        if (!failed && !finalized.TranslationMissed)
        {
            if (polish is { UsedFallback: false })
            {
                _explainedCauses.Clear();
            }

            return null;
        }

        var headline = finalized.TranslationMissed ? PolishShortfall.Untranslated : PolishShortfall.Unpolished;
        // A reason counts as told only once its message is shown, so a copy-only take does not use it up.
        if (!failed || providerId is null or "eg-one" or "s1-mini" || polish!.Error is not { Code: var code } ||
            !DeliveryStatusReport.SaysShortfall(delivery) || !_explainedCauses.Add((providerId, code)))
        {
            return new PolishShortfall(headline);
        }

        var (reason, settingsCanHelp) = PolishShortfall.Cause(providerId, code);
        return new PolishShortfall(headline, reason, settingsCanHelp);
    }

    private readonly HashSet<(string Provider, AppErrorCode Code)> _explainedCauses = [];

    private async Task CompleteAndResetAsync(
        DictationSessionId sessionId,
        DictationTakeOutcome outcome,
        AppErrorCode? errorCode = null)
    {
        // Already inside the run's scope today; opened again because the rule is one line per flow,
        // and a caller added later that is not inside it would otherwise write joined to nothing.
        using var dictation = DictationScope.Begin(sessionId.Value);
        await _controller.CompleteAsync(sessionId, outcome, errorCode, CancellationToken.None).ConfigureAwait(false);
        await _controller.ResetAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
