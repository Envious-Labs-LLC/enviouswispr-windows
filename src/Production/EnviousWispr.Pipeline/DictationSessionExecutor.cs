using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Pipeline;

/// <summary>Why a session had to be recovered rather than finished.</summary>
public enum SessionFailureKind
{
    /// <summary>Final processing exceeded its deadline; the words are kept, nothing is delivered.</summary>
    TimedOut,

    /// <summary>A transition threw; the session is reset safely.</summary>
    Failed,

    /// <summary>Windows locked or suspended with nothing recording, or mid-finalisation; the session is reset safely.</summary>
    Interrupted,

    /// <summary>Windows locked or suspended and the recovery itself exceeded its deadline; reset safely.</summary>
    InterruptionTimedOut,

    /// <summary>Windows locked or suspended and the recovery threw; reset safely.</summary>
    InterruptionFailed,
}

/// <summary>
/// Everything the shell does on behalf of a push-to-talk transition that this executor decides on.
/// Each member is one concrete effect - a notice, a status, background work, a log line - and none of
/// them decides anything. The decisions live in <see cref="DictationSessionExecutor"/>.
/// </summary>
public interface IDictationSessionEffects
{
    /// <summary>The user's Escape Recovery setting, read when a recording starts.</summary>
    bool EscapeRecoveryEnabled { get; }

    /// <summary>The machine is under memory or disk pressure at admission: the log line.</summary>
    void RecordResourcePressure(AppError? failure);

    void ShowMemoryCritical();

    void ShowDiskLow();

    /// <summary>Writes the transition's content-free event.</summary>
    void RecordTransition(SessionTransitionResult result);

    /// <summary>What the background work is told as a recording starts: read now, handed over as values.</summary>
    RecordingBackgroundSettings RecordingSettings();

    /// <summary>Windows locked or is suspending with a recording open: the audio is being kept. Shown after the background work has stopped, before transcription.</summary>
    void ShowInterruptionPreserving(SystemLifecycleTransition transition);

    void ShowTransitionStatus(SessionTransitionResult result);

    /// <summary>Signals immediate transition to processing UI before capture teardown completes.</summary>
    void ShowProcessing() { }

    /// <summary>Signals that the 60-minute cap ended capture and transcription has begun.</summary>
    void ShowMaxDurationTranscribing() => ShowProcessing();

    /// <summary>Clears any optimistic recording sound cue state without firing a stop cue.</summary>
    void CancelRecordingCue() { }

    /// <summary>The transition threw for a reason that is not a timeout.</summary>
    void RecordSessionFailure();

    /// <summary>The interruption's recovery threw.</summary>
    void RecordInterruptionFailure();

    /// <summary>The session was recovered after a failure: the log line.</summary>
    void RecordSessionRecovered(AppError failure);

    /// <summary>The session was recovered after a failure: the status, worded for the kind of failure and for whether its recording was kept.</summary>
    void ShowSessionRecovered(SessionFailureKind kind, bool recordingKept);

    /// <summary>Records whether a dictation is in flight, at every place one can end.</summary>
    Task RecordDictationEdgeAsync();

    /// <summary>Windows interrupted while the previous command was still running, and the recovery has waited too long.</summary>
    void ShowInterruptionPending();

    /// <summary>Owned dictation work has not finished; another recording cannot start yet.</summary>
    void ShowCleanupPending();

    /// <summary>
    /// Teardown, first: the shell's own observers come off the capture - the level meter - so the
    /// controller's disposal below is not reported to a window that is closing. One unsubscription.
    /// </summary>
    void DetachCaptureObservers();

    /// <summary>
    /// Teardown, after the executor has disposed the controller (and with it the capture the
    /// controller owns): the shell lets go of its references to both, so its view of the attached
    /// session answers null from here. Called whether or not the disposal threw.
    /// </summary>
    void ReleaseSession();

    /// <summary>
    /// Teardown, last: the delivery route the shell built - the target adapter and the delivery over
    /// it - disposed and let go of. One disposal.
    /// </summary>
    void DisposeDeliveryRoute();

    /// <summary>A teardown step threw: the log line. The teardown goes on to the next step.</summary>
    void RecordTeardownFailure();

    /// <summary>The recording ran to its limit and was aborted: the log line.</summary>
    void RecordRecordingTimedOut(AppError failure);

    /// <summary>The preview's worker refused its stop at the release and was not seen gone after two kills under the executor's deadlines: the log line. The dictation ends as a failed session rather than a transcription beside it.</summary>
    void RecordPreviewStillRunning();

    /// <summary>The recording ran to its limit and was aborted: the status.</summary>
    void ShowRecordingTimedOut();

    /// <summary>Active salvage-capable worker engine for observing mid-take worker exit and cancelling stalled restarts.</summary>
    ISalvageableWorkerEngine? SalvageWorker => null;

    /// <summary>Starts loading an unloaded speech engine as a recording starts, without waiting for it (#512).</summary>
    void PreloadSpeechEngine()
    {
    }

    /// <summary>Active audio snapshot source for synchronously freezing captured PCM on unexpected mid-take worker exit.</summary>
    IAudioSnapshotSource? AudioSnapshotSource => null;
}

/// <summary>
/// Decides what one push-to-talk signal means for the session and drives the state machine
/// accordingly; the coordinator runs it, one command at a time.
/// </summary>
/// <remarks>
/// THE DECISIONS ARE HERE AND EVERY EFFECT IS BEHIND THE PORT. The shell renders, logs and translates
/// native events; this class owns the branching. A press first clears any recovered text still
/// waiting, then asks whether the machine can afford a recording; a release or a cancel first stops the
/// watchdog; Escape with recovery on releases rather than cancels, so the words are kept without
/// being delivered.
///
/// FAILURE AND RECOVERY ARE THE LINES SOMEBODY READS FIRST WHEN A DICTATION WENT WRONG, so the session
/// id is carried into the catches in a variable rather than inherited from a scope that has already
/// been disposed, and it is seeded from the controller because a release or a cancel can throw
/// BEFORE it returns a transition, and the recording those lines are about already exists.
/// </remarks>
public sealed partial class DictationSessionExecutor : ISessionCommandExecutor
{
    /// <summary>The longest a finalisation may take - transcription, text processing and delivery - before it is cancelled and recovered.</summary>
    public static readonly TimeSpan MaximumFinalProcessingDuration = TimeSpan.FromMinutes(3);

    /// <summary>How long a preview worker that refused its stop is given to be seen gone, twice over, before the dictation is given up rather than transcribed beside it.</summary>
    public static readonly TimeSpan PreviewAbortDeadline = TimeSpan.FromSeconds(3);

    private readonly PushToTalkSessionController _controller;
    private readonly ISessionBackgroundWork _background;
    private readonly ISessionFinalization _finalization;
    private readonly ISessionRecoveryState _persistence;
    private readonly ISystemResourceProbe _resources;
    private readonly IDictationSessionEffects _effects;
    private readonly TimeSpan _processingDeadline;
    private readonly TimeProvider _clock;
    private readonly InSessionAudioSalvageBuffer _salvageBuffer;
    private readonly CancelledTakeFinisher? _cancelledTakes;
    private CancellationTokenSource? _processing;
    private CancellationTokenSource? _escapeCancel;
    private bool _escapeRecoveryForSession;
    private bool _refusalOnScreen;
    private bool _activeTakeAllowsShortHold;
    private DictationPolishIntent _activeTakePolishIntent;
    private DictationTranslationTarget? _activeTakeTranslationTarget;
    private bool _closed;
    private readonly object _cleanupOwnership = new();
    private CleanupPhase? _cleanupPhase;
    private readonly List<Task> _ownedStops = [];
    private readonly List<CancellationTokenSource> _retainedProcessing = [];
    private bool _retainedCleanup;
    private bool _backgroundStopStarted;
    private AppError? _retainedFailure;
    private SessionFailureKind _retainedKind;
    private CapturedAudio? _ownedAudio;
    private static readonly TimeSpan CleanupAllowance = TimeSpan.FromSeconds(5);

    private sealed class RetainedStopException : Exception;

    public bool HasRetainedCleanup => Volatile.Read(ref _retainedCleanup);

    // A callback captures this phase, never a replaceable executor field. Starting cleanup also
    // wakes the outer observer, so a synchronous next-owner prefix cannot hide its deadline.
    private sealed class CleanupPhase(object ownership, TimeProvider clock)
    {
        private StopBudget? _budget;
        private bool _closed;
        private readonly TaskCompletionSource<StopBudget> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<StopBudget> Started => _started.Task;

        public TimeSpan Remaining()
        {
            lock (ownership)
            {
                if (_closed)
                {
                    return TimeSpan.Zero;
                }

                if (_budget is null)
                {
                    _budget = new StopBudget(CleanupAllowance, clock);
                    _started.TrySetResult(_budget);
                }

                return _budget.Left;
            }
        }

        // Called only under the same ownership lock as initialization and phase replacement.
        public void Close() => _closed = true;
    }

    private CleanupPhase CurrentCleanupPhase
    {
        get
        {
            lock (_cleanupOwnership)
            {
                return _cleanupPhase ??= new CleanupPhase(_cleanupOwnership, _clock);
            }
        }
    }

    private TimeSpan CleanupRemaining => CurrentCleanupPhase.Remaining();

    private void EndCleanupPhase()
    {
        lock (_cleanupOwnership)
        {
            _cleanupPhase?.Close();
            _cleanupPhase = null;
        }
    }

    private CleanupPhase BeginOrdinaryCleanupPhase()
    {
        lock (_cleanupOwnership)
        {
            if (_ownedStops.Count != 0 || HasRetainedCleanup)
            {
                throw new InvalidOperationException("Previous cleanup remains owned.");
            }

            _cleanupPhase?.Close();
            return _cleanupPhase = new CleanupPhase(_cleanupOwnership, _clock);
        }
    }

    private async Task ObserveOwnedStopAsync(Func<Task> invocation)
    {
        // Own the entire invocation, including a synchronous cancellation callback before its first await.
        var operation = Task.Run(invocation);
        await ObserveOwnedTaskAsync(operation).ConfigureAwait(false);
    }

    private async Task ObserveOwnedTaskAsync(
        Task operation,
        CleanupPhase? ordinaryPhase = null,
        CancellationToken processingToken = default)
    {
        _ownedStops.Add(operation);
        try
        {
            if (ordinaryPhase is null)
            {
                if (await BoundedJoin.JoinAsync(operation, CleanupRemaining, _clock, CancellationToken.None).ConfigureAwait(false) == StopOutcome.StillRunning)
                {
                    throw new RetainedStopException();
                }
            }
            else
            {
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = processingToken.Register(
                    static state => ((TaskCompletionSource)state!).TrySetResult(),
                    cancelled);
                while (!operation.IsCompleted)
                {
                    if (processingToken.IsCancellationRequested || ordinaryPhase.Started.IsCompleted)
                    {
                        if (await BoundedJoin.JoinAsync(operation, ordinaryPhase.Remaining(), _clock, CancellationToken.None).ConfigureAwait(false) == StopOutcome.StillRunning)
                        {
                            throw new RetainedStopException();
                        }

                        break;
                    }

                    await Task.WhenAny(operation, cancelled.Task, ordinaryPhase.Started).ConfigureAwait(false);
                }
            }

            await operation.ConfigureAwait(false);
        }
        finally
        {
            if (operation.IsCompleted)
            {
                try
                {
                    await operation.ConfigureAwait(false);
                }
                finally
                {
                    _ownedStops.Remove(operation);
                }
            }
        }
    }

    private async Task<BackgroundStopReport> ObserveBackgroundStopAsync(
        Func<Task<BackgroundStopReport>> invocation,
        CleanupPhase? ordinaryPhase = null,
        CancellationToken processingToken = default)
    {
        _backgroundStopStarted = true;
        var operation = Task.Run(invocation);
        await ObserveOwnedTaskAsync(operation, ordinaryPhase, processingToken).ConfigureAwait(false);
        return operation.Result;
    }

    private async Task<StopOutcome> ObservePreviewAbortAsync()
    {
        var operation = Task.Run(() => _background.AbortPreviewAsync(PreviewAbortDeadline));
        await ObserveOwnedTaskAsync(operation).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }

    private void RetainCleanup(AppError failure, SessionFailureKind kind)
    {
        _retainedFailure = failure;
        _retainedKind = kind;
        var alreadyRetained = HasRetainedCleanup;
        Volatile.Write(ref _retainedCleanup, true);
        _controller.ReportStuck(failure.Code);
        if (!alreadyRetained)
        {
            _effects.ShowCleanupPending();
        }
    }

    public async Task<bool> JoinRetainedCleanupAsync()
    {
        if (!HasRetainedCleanup)
        {
            return true;
        }

        // The coordinator awaits this in the original slot, with no caller/shutdown token.
        try
        {
            try
            {
                await Task.WhenAll(_ownedStops).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                _effects.RecordSessionFailure();
            }

            _ownedStops.Clear();
            await _background.StopWatchdogAsync().ConfigureAwait(false);
            var stopped = _backgroundStopStarted
                ? await _background.JoinStoppedAsync(_effects.RecordSessionFailure).ConfigureAwait(false)
                : await _background.StopAsync().ConfigureAwait(false);
            if (!stopped.Completed)
            {
                return false;
            }

            await CompleteRecoveryAsync(_retainedFailure!, _retainedKind).ConfigureAwait(false);
            await _effects.RecordDictationEdgeAsync().ConfigureAwait(false);
            foreach (var source in _retainedProcessing)
            {
                source.Dispose();
            }

            _retainedProcessing.Clear();
            GC.KeepAlive(_ownedAudio);
            _ownedAudio = null;
            EndCleanupPhase();
            _backgroundStopStarted = false;
            Volatile.Write(ref _retainedCleanup, false);
            return true;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // No stop retry or unsafe reset: the original slot remains busy and shutdown is unclean.
            _effects.RecordSessionFailure();
            return false;
        }
    }

    public DictationSessionExecutor(
        PushToTalkSessionController controller,
        ISessionBackgroundWork background,
        ISessionFinalization finalization,
        ISessionRecoveryState persistence,
        ISystemResourceProbe resources,
        IDictationSessionEffects effects,
        TimeSpan? processingDeadline = null,
        TimeProvider? clock = null,
        InSessionAudioSalvageBuffer? salvageBuffer = null,
        CancelledTakeFinisher? cancelledTakes = null)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(background);
        ArgumentNullException.ThrowIfNull(finalization);
        ArgumentNullException.ThrowIfNull(persistence);
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(effects);
        _controller = controller;
        _background = background;
        _finalization = finalization;
        _persistence = persistence;
        _resources = resources;
        _effects = effects;
        _processingDeadline = processingDeadline ?? MaximumFinalProcessingDuration;
        _clock = clock ?? TimeProvider.System;
        _salvageBuffer = salvageBuffer ?? new InSessionAudioSalvageBuffer();
        _cancelledTakes = cancelledTakes;
    }

    /// <summary>Whether the recording under way was started with Escape Recovery on.</summary>
    /// <remarks>
    /// THE EXECUTOR'S OWN STATE. It is set when a recording starts, decides whether Escape releases
    /// or cancels, and is cleared on a cancel or a failure and as a finalisation begins.
    /// </remarks>
    public bool EscapeRecoveryForSession => _escapeRecoveryForSession;

    public bool IsProcessing => Volatile.Read(ref _processing) is not null || HasRetainedCleanup;

    public void CancelProcessing()
    {
        Cancel(Volatile.Read(ref _processing));
        StopCancelledTakes();
    }

    public bool IsFinishingCancelledTake => _cancelledTakes?.IsBusy == true;

    public Task<bool> FinishCancelledTakesAsync(TimeSpan budget) =>
        _cancelledTakes?.WaitAsync(budget) ?? Task.FromResult(true);

    public void StopCancelledTakes() => _cancelledTakes?.Stop();

    public bool TryCancelProcessingForEscape()
    {
        if (HasRetainedCleanup || _controller.CurrentSession?.State != DictationSessionState.Finalizing)
        {
            return false;
        }

        // THE FIRST ESCAPE KEEPS THE WORDS FOR UNDO; A SECOND ONE ON THE SAME TAKE THROWS IT AWAY (#635),
        // or a stuck speech step could be ended only by the time limit. The Mac abandons the words too and
        // stays busy until the decode returns; this stops at once. A HELD KEY NEVER COUNTS TWICE:
        // HotkeyEdgeTracker.ProcessCancel consumes its repeats until the key is let go.
        if (_escapeRecoveryForSession && !_finalization.IsPromotedToEscapeRecovery)
        {
            return _finalization.TryPromoteToEscapeRecovery();
        }

        if (!_finalization.TryAdmitEscape())
        {
            return false;
        }

        Cancel(Volatile.Read(ref _escapeCancel));
        Cancel(Volatile.Read(ref _processing));
        if (_controller.CurrentSession?.Id is { } escapedSessionId)
        {
            AbandonActiveTakeSalvage(escapedSessionId);
        }

        return true;
    }

    private static void Cancel(CancellationTokenSource? processing)
    {
        try
        {
            processing?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The finalisation ended between the read and the cancel, which is the outcome asked for.
        }
    }

    /// <summary>The interruption waited five seconds behind another command: recovery is pending, and it is said so now.</summary>
    public Task ExpireAsync(SessionCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        // A take still being worked on is not waiting to be recovered: its own line stays. Ref #577.
        if (IsProcessing)
        {
            return Task.CompletedTask;
        }

        using var dictation = _controller.CurrentSession is { } interrupted
            ? DictationScope.Begin(interrupted.Id.Value)
            : NoScope.Instance;
        _effects.ShowInterruptionPending();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Admission has closed for good. A finalisation that has not yet issued its delivery keeps the
    /// words for recovery rather than delivering into an app that is leaving; one already issued is
    /// left to settle. Nothing else changes: a command in flight finishes on its own terms.
    /// </summary>
    public void Close()
    {
        Volatile.Write(ref _closed, true);
        _finalization.CloseDelivery();
    }

    /// <summary>
    /// The session's teardown, run by the coordinator's shutdown only once nothing is using the session:
    /// the watchdog and the background work stopped under the deadline, each saying whether it finished,
    /// then - only behind owners that all finished - the session's disposal in this executor's order,
    /// joined under what is left of the same deadline.
    /// </summary>
    /// <remarks>
    /// ONE DEADLINE, HANDED ON AS WHAT IS LEFT OF IT. The watchdog, the three background owners and
    /// the disposal are stopped one after another, and each is given the remainder - not the whole
    /// again - so the teardown as a whole ends inside the deadline it was given. Given nothing left,
    /// each is still issued and observed, and a disposal still running past the remainder is reported,
    /// not waited for; the shell reads the report before it disposes anything else the session uses.
    ///
    /// THE DISPOSAL'S ORDER IS THIS CLASS'S (<see cref="DisposeSessionAsync"/>): the shell's observers
    /// off the capture first, so a closing window is not told about the stop; the controller, which
    /// cancels a recording still open and disposes the capture it owns; the shell's references let go;
    /// the delivery route last, since nothing delivers once the controller is gone. Each of the
    /// shell's parts is one operation behind the port; a step that throws is recorded and the next
    /// still runs, and the report says the disposal faulted.
    /// </remarks>
    public async Task<SessionTeardownReport> TearDownAsync(TimeSpan deadline)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(deadline, TimeSpan.Zero);
        if (HasRetainedCleanup)
        {
            return new SessionTeardownReport(
                StopOutcome.StillRunning,
                new BackgroundStopReport(StopOutcome.StillRunning, StopOutcome.StillRunning, StopOutcome.StillRunning),
                Disposal: null);
        }

        var budget = new StopBudget(deadline, _clock);
        StopCancelledTakes();
        var watchdog = await _background.StopWatchdogAsync(budget.Left).ConfigureAwait(false);
        var background = await _background.StopAsync(budget.Left).ConfigureAwait(false);
        var writtenUp = await FinishCancelledTakesAsync(budget.Left).ConfigureAwait(false);
        if (watchdog != StopOutcome.Completed || !background.Completed || !writtenUp)
        {
            // AN OWNER STILL RUNNING STILL USES THE CAPTURE, THE CONTROLLER OR THE ENGINE: the disposal is not run
            // beside it. The report says which owner, and that the disposal did not run.
            return new SessionTeardownReport(watchdog, background, Disposal: null);
        }

        _cancelledTakes?.Dispose();
        var disposal = DisposeSessionAsync();
        var outcome = await BoundedJoin.JoinAsync(disposal, budget.Left, _clock).ConfigureAwait(false);
        var faulted = disposal.IsCompletedSuccessfully && disposal.Result;
        return new SessionTeardownReport(watchdog, background, outcome, faulted);
    }

    /// <summary>The session's disposal, in order; true when a step threw.</summary>
    private async Task<bool> DisposeSessionAsync()
    {
        var faulted = !TryStep(_effects.DetachCaptureObservers);
        try
        {
            await _controller.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            _effects.RecordTeardownFailure();
            faulted = true;
        }

        faulted |= !TryStep(_effects.ReleaseSession);
        faulted |= !TryStep(_effects.DisposeDeliveryRoute);
        return faulted;
    }

    /// <summary>Runs one of the shell's teardown steps; false, and recorded, when it threw.</summary>
    private bool TryStep(Action step)
    {
        try
        {
            step();
            return true;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            _effects.RecordTeardownFailure();
            return false;
        }
    }

    public Task<SessionCommandResult> ExecuteAsync(SessionCommand command, CancellationToken stoppingToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return command.Kind switch
        {
            SessionCommandKind.Interruption => InterruptAsync(command),
            SessionCommandKind.Timeout => TimeOutAsync(command),
            SessionCommandKind.CaptureFault => HandleCaptureFaultAsync(command),
            _ => MarkRefusedPressAsync(
                // A PromotionOnly press only upgrades a recording; it never starts one.
                command.Signal == PushToTalkSignal.Pressed && !command.PromotionOnly,
                ExecutePushToTalkAsync(command, stoppingToken)),
        };
    }

    /// <remarks>
    /// A PRESS THAT LEAVES NO RECORDING WAS REFUSED, whatever refused it: memory, the microphone, a fault. It is said
    /// on the result so the key forgets the press (#645). Said here, over every way out of the signal.
    /// </remarks>
    private async Task<SessionCommandResult> MarkRefusedPressAsync(bool starts, Task<SessionCommandResult> running)
    {
        var result = await running.ConfigureAwait(false);
        if (!starts)
        {
            return result;
        }

        _refusalOnScreen = _controller.CurrentSession?.State != DictationSessionState.Recording;
        return _refusalOnScreen ? result with { PressRefused = true } : result;
    }

    private async Task<SessionCommandResult> HandleCaptureFaultAsync(SessionCommand command)
    {
        var active = _controller.CurrentSession;
        if (active is not { State: DictationSessionState.Recording } ||
            (command.ForSession is { } expectedSession && active.Id != expectedSession))
        {
            return new SessionCommandResult(SessionCommandDisposition.Ignored);
        }

        using var dictation = DictationScope.Begin(active.Id.Value);
        SessionTransitionResult? transition = null;
        try
        {
            _activeTakeAllowsShortHold = false;
            _background.CloseStreamingAdmission();
            _finalization.ResetTranscriptionComplete();
            await ObserveOwnedStopAsync(_background.StopWatchdogAsync).ConfigureAwait(false);

            var result = await _controller
                .ReleaseAsync(command.ReleaseTarget, allowShortHold: true, CancellationToken.None)
                .ConfigureAwait(false);
            transition = result;
            RecordTransition(result);
            if (result.Kind == SessionTransitionKind.FinalizeReady &&
                result.Session is not null &&
                result.Audio is not null &&
                (!result.Audio.Samples.IsEmpty || _salvageBuffer.RetainedSampleCount(result.Session.Id) > 0))
            {
                if (!Volatile.Read(ref _closed))
                {
                    _effects.ShowTransitionStatus(result);
                }

                await FinalizeAsync(result.Session.Id, result.Audio, recoveryOnly: false, preserving: null)
                    .ConfigureAwait(false);
                return new SessionCommandResult(SessionCommandDisposition.Applied, result.Session);
            }

            await _background.StopAsync().ConfigureAwait(false);
            var error = result.Error ?? command.CaptureError ?? new AppError(
                AppErrorCode.AudioDeviceLost,
                AppErrorStage.AudioCapture,
                CanRetry: true);
            if (_controller.CurrentSession is not null)
            {
                if (_controller.CurrentSession.State != DictationSessionState.Failed)
                {
                    await _controller.AbortAsync(error, CancellationToken.None).ConfigureAwait(false);
                }

                await _controller.ResetAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (!Volatile.Read(ref _closed))
            {
                var failedResult = result.Kind == SessionTransitionKind.Failed && result.Error is not null
                    ? result
                    : new SessionTransitionResult(SessionTransitionKind.Failed, result.Session ?? active, result.Audio, error);
                _effects.ShowTransitionStatus(failedResult);
            }

            return new SessionCommandResult(SessionCommandDisposition.Applied, result.Session ?? active);
        }
        catch (RetainedStopException)
        {
            RetainCleanup(
                new AppError(AppErrorCode.RuntimeResourceBusy, AppErrorStage.RuntimeResource, CanRetry: true),
                SessionFailureKind.Failed);
            return new SessionCommandResult(SessionCommandDisposition.Failed, transition?.Session ?? active);
        }
        catch (Exception exception) when (exception is not (StackOverflowException or OutOfMemoryException))
        {
            _effects.RecordSessionFailure();
            await RecoverFailedSessionAsync(
                    command.CaptureError ?? new AppError(AppErrorCode.AudioDeviceLost, AppErrorStage.AudioCapture, CanRetry: true),
                    SessionFailureKind.Failed)
                .ConfigureAwait(false);
            return new SessionCommandResult(SessionCommandDisposition.Failed, transition?.Session ?? active);
        }
        finally
        {
            _finalization.ResetTranscriptionComplete();
            ReleaseProcessingDeadline();
            if (!HasRetainedCleanup)
            {
                await _effects.RecordDictationEdgeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Windows is locking or suspending. A recording is released and finalised exactly as a key release
    /// would finalise it - transcribed, delivered where it can be, held for recovery where it cannot -
    /// and anything else in flight is reset; with nothing in flight, nothing is done. Runs under the
    /// session gate as a command of its own.
    /// </summary>
    private async Task<SessionCommandResult> InterruptAsync(SessionCommand command)
    {
        // WINDOWS LOCKING OR SUSPENDING ARRIVES ON ITS OWN CALLBACK, so this flow inherits nothing
        // and had no dictation at all - the capture transition, the preview stop, the failure and
        // the recovery lines all landed joined to nothing, on the path where a user most wants to
        // know what happened to their words.
        using var dictation = _controller.CurrentSession is { } interrupted
            ? DictationScope.Begin(interrupted.Id.Value)
            : NoScope.Instance;
        var transition = command.Transition ?? SystemLifecycleTransition.SessionLocked;
        try
        {
            // NOTHING TO INTERRUPT, NOTHING DONE - as the shell's callback did. The edge is still
            // recorded in the finally, as it was.
            if (_controller.CurrentSession is null)
            {
                return new SessionCommandResult(SessionCommandDisposition.Ignored);
            }

            if (_controller.CurrentSession.State == DictationSessionState.Recording)
            {
                _background.CloseStreamingAdmission();
                _ = CleanupRemaining;
                await ObserveOwnedStopAsync(_background.StopWatchdogAsync).ConfigureAwait(false);
                var result = await _controller
                    .ReleaseAsync(releaseContext: null, allowShortHold: true, CancellationToken.None)
                    .ConfigureAwait(false);
                RecordTransition(result);
                if (result.Kind == SessionTransitionKind.FinalizeReady &&
                    result.Session is not null &&
                    result.Audio is not null)
                {
                    await FinalizeAsync(result.Session.Id, result.Audio, recoveryOnly: false, preserving: transition)
                        .ConfigureAwait(false);
                    return new SessionCommandResult(SessionCommandDisposition.Applied, result.Session);
                }
            }

            await RecoverInterruptedAsync(AppErrorCode.Cancelled, SessionFailureKind.Interrupted).ConfigureAwait(false);
            return new SessionCommandResult(SessionCommandDisposition.Applied);
        }
        catch (RetainedStopException)
        {
            RetainCleanup(
                new AppError(AppErrorCode.RuntimeResourceBusy, AppErrorStage.RuntimeResource, CanRetry: true),
                SessionFailureKind.InterruptionFailed);
            return new SessionCommandResult(SessionCommandDisposition.Failed);
        }
        catch (OperationCanceledException)
        {
            await RecoverInterruptedAsync(AppErrorCode.SessionTimedOut, SessionFailureKind.InterruptionTimedOut)
                .ConfigureAwait(false);
            return new SessionCommandResult(SessionCommandDisposition.Failed);
        }
        catch (PreviewNotRetiredException)
        {
            // The preview's worker could not be retired for the interruption's own finalisation
            // either; the take is not transcribed beside it, and the session is reset as interrupted.
            await RecoverInterruptedAsync(AppErrorCode.RuntimeResourceBusy, SessionFailureKind.InterruptionFailed)
                .ConfigureAwait(false);
            return new SessionCommandResult(SessionCommandDisposition.Failed);
        }
        catch (Exception exception) when (exception is not (StackOverflowException or OutOfMemoryException))
        {
            _effects.RecordInterruptionFailure();
            await RecoverInterruptedAsync(AppErrorCode.InvalidTransition, SessionFailureKind.InterruptionFailed)
                .ConfigureAwait(false);
            return new SessionCommandResult(SessionCommandDisposition.Failed);
        }
        finally
        {
            ReleaseProcessingDeadline();
            if (!HasRetainedCleanup)
            {
                await _effects.RecordDictationEdgeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Records a transition, and lets go of the Escape setting when the transition ends the recording without a finalisation.</summary>
    /// <remarks>
    /// EVERY TRANSITION PASSES HERE, whichever command produced it. The shell cleared the flag inside
    /// the one method that logged a transition, so a release that failed under a lock cleared it as
    /// surely as a key's cancel did; keeping that one site is what keeps the next recording from
    /// inheriting a setting the previous one was started with.
    /// </remarks>
    private void RecordTransition(SessionTransitionResult result)
    {
        if (result.Kind is SessionTransitionKind.Cancelled or SessionTransitionKind.Failed or SessionTransitionKind.Discarded)
        {
            _escapeRecoveryForSession = false;
            _activeTakeAllowsShortHold = false;
            _activeTakePolishIntent = DictationPolishIntent.Configured;
            _activeTakeTranslationTarget = null;
        }

        _effects.RecordTransition(result);
    }

    private Task RecoverInterruptedAsync(AppErrorCode code, SessionFailureKind kind) =>
        RecoverFailedSessionAsync(new AppError(code, AppErrorStage.SystemLifecycle, CanRetry: true), kind);

    /// <summary>Stops everything, aborts and resets whatever session is left, says so, and shows it.</summary>
    /// <remarks>
    /// THE SHELL'S RECOVERY, LINE FOR LINE, WITHOUT THE SHELL: the four stops (the watchdog first),
    /// then abort and reset only when a session is still there, then the log line, then the pending
    /// recovery shown through the persistence owner, then the status - whose words are the shell's
    /// for the kind of failure this was.
    /// </remarks>
    private async Task RecoverFailedSessionAsync(AppError failure, SessionFailureKind kind)
    {
        if (_ownedStops.Count > 0 || HasRetainedCleanup)
        {
            RetainCleanup(failure, kind);
            return;
        }

        try
        {
            await ObserveOwnedStopAsync(_background.StopWatchdogAsync).ConfigureAwait(false);
            var stopped = await ObserveBackgroundStopAsync(() => _background.StopAsync(CleanupRemaining)).ConfigureAwait(false);
            if (!stopped.Completed)
            {
                RetainCleanup(failure, kind);
                return;
            }
        }
        catch (RetainedStopException)
        {
            RetainCleanup(failure, kind);
            return;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // A stopped phase fault may have prevented later owners from stopping. Retain before
            // propagating the exception; the original slot joins those owners before any reset.
            RetainCleanup(failure, kind);
            throw;
        }

        await CompleteRecoveryAsync(failure, kind).ConfigureAwait(false);
    }

    private async Task CompleteRecoveryAsync(AppError failure, SessionFailureKind kind)
    {
        _activeTakePolishIntent = DictationPolishIntent.Configured;
        _activeTakeTranslationTarget = null;
        // Quitting cancels the processing and lands here looking like a timeout. Nothing the log says
        // about this take may call it one.
        var quitting = _persistence.IsExitPreservationActive && failure.Code == AppErrorCode.SessionTimedOut;
        if (quitting)
        {
            failure = new AppError(AppErrorCode.Cancelled, AppErrorStage.Session, CanRetry: true);
        }

        // READ BEFORE THE RESET, which forgets which take this was.
        var recordingKept = false;
        if (_controller.CurrentSession is { } ending)
        {
            await _persistence.WaitForRecordingCopyAsync(ending.Id).ConfigureAwait(false);
            recordingKept = _persistence.HoldsRecordingOf(ending.Id);
        }
        if (_controller.CurrentSession is not null)
        {
            if (_persistence.IsExitPreservationActive)
            {
                _controller.ReportInterrupted();
            }

            await _controller.AbortAsync(failure, CancellationToken.None).ConfigureAwait(false);
            await _controller.ResetAsync(CancellationToken.None).ConfigureAwait(false);
        }

        _effects.RecordSessionRecovered(failure);
        _persistence.ShowPendingRecovery();
        if (!quitting)
        {
            _effects.ShowSessionRecovered(kind, recordingKept);
        }
    }

    /// <summary>
    /// The recording armed as the command's session has run for as long as it is allowed. If it is
    /// still the one recording, capture stops gracefully and the take is transcribed and delivered;
    /// if capture release fails or the recording has moved on, the session recovers safely.
    /// </summary>
    private async Task<SessionCommandResult> TimeOutAsync(SessionCommand command)
    {
        var sessionId = command.TimedOutSession ?? throw new InvalidOperationException("A timeout names the recording it was armed for.");
        using var dictation = DictationScope.Begin(sessionId.Value);
        SessionTransitionResult? transition = null;
        try
        {
            if (_controller.CurrentSession is not
                {
                    Id: var currentId,
                    State: DictationSessionState.Recording,
                } || currentId != sessionId)
            {
                return new SessionCommandResult(SessionCommandDisposition.Ignored);
            }

            var timeoutError = new AppError(AppErrorCode.SessionTimedOut, AppErrorStage.Session, CanRetry: true);
            _effects.RecordRecordingTimedOut(timeoutError);
            if (!Volatile.Read(ref _closed))
            {
                _effects.ShowMaxDurationTranscribing();
            }

            _background.CloseStreamingAdmission();
            _finalization.ResetTranscriptionComplete();
            var escapeCancel = new CancellationTokenSource();
            Volatile.Write(ref _escapeCancel, escapeCancel);
            _ = CleanupRemaining;
            await ObserveOwnedStopAsync(_background.StopWatchdogAsync).ConfigureAwait(false);

            var releaseToken = Volatile.Read(ref _escapeCancel)?.Token ?? CancellationToken.None;
            var result = command.ReleaseTarget is { } releaseTarget
                ? await _controller.ReleaseAsync(releaseTarget, releaseToken).ConfigureAwait(false)
                : await _controller.ReleaseAsync(releaseToken).ConfigureAwait(false);
            transition = result;
            RecordTransition(result);

            if (result.Kind == SessionTransitionKind.FinalizeReady &&
                result.Session is not null &&
                result.Audio is not null)
            {
                await FinalizeAsync(
                        result.Session.Id,
                        result.Audio,
                        recoveryOnly: false,
                        preserving: null,
                        maxDurationReached: true)
                    .ConfigureAwait(false);
                return new SessionCommandResult(SessionCommandDisposition.Applied, result.Session);
            }

            await _background.StopAsync().ConfigureAwait(false);
            if (_controller.CurrentSession is not null)
            {
                await _controller.AbortAsync(timeoutError, CancellationToken.None).ConfigureAwait(false);
                await _controller.ResetAsync(CancellationToken.None).ConfigureAwait(false);
            }

            _effects.ShowRecordingTimedOut();
            return new SessionCommandResult(SessionCommandDisposition.Applied, result.Session);
        }
        catch (RetainedStopException)
        {
            RetainCleanup(
                new AppError(AppErrorCode.RuntimeResourceBusy, AppErrorStage.RuntimeResource, CanRetry: true),
                SessionFailureKind.Failed);
            return new SessionCommandResult(SessionCommandDisposition.Failed, transition?.Session);
        }
        catch (OperationCanceledException)
        {
            if (await TryHandleEscapeCancellationAsync(sessionId.Value).ConfigureAwait(false) is { } escaped)
            {
                return escaped;
            }

            await RecoverFailedSessionAsync(
                    new AppError(AppErrorCode.SessionTimedOut, AppErrorStage.Session, CanRetry: true),
                    SessionFailureKind.TimedOut)
                .ConfigureAwait(false);
            return new SessionCommandResult(SessionCommandDisposition.Failed, transition?.Session);
        }
        catch (PreviewNotRetiredException)
        {
            await RecoverFailedSessionAsync(
                    new AppError(AppErrorCode.RuntimeResourceBusy, AppErrorStage.RuntimeResource, CanRetry: true),
                    SessionFailureKind.Failed)
                .ConfigureAwait(false);
            return new SessionCommandResult(SessionCommandDisposition.Failed, transition?.Session);
        }
        catch (Exception exception) when (exception is not (StackOverflowException or OutOfMemoryException))
        {
            _effects.RecordSessionFailure();
            await RecoverFailedSessionAsync(
                    new AppError(AppErrorCode.SessionTimedOut, AppErrorStage.Session, CanRetry: true),
                    SessionFailureKind.TimedOut)
                .ConfigureAwait(false);
            return new SessionCommandResult(SessionCommandDisposition.Failed, transition?.Session);
        }
        finally
        {
            _finalization.ResetTranscriptionComplete();
            ReleaseProcessingDeadline();
            if (!HasRetainedCleanup)
            {
                await _effects.RecordDictationEdgeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<SessionCommandResult> ExecutePushToTalkAsync(SessionCommand command, CancellationToken stoppingToken)
    {
        // DELIBERATELY NOT FORWARDED. A transition in flight owns a microphone or a transcription and
        // finishes on its own terms; the shutdown waits its budget for that, or reports the command as
        // outstanding and tears nothing down beside it. A token reaching the controller mid-transition
        // would turn an orderly finalisation into a timed-out one. Every controller call below
        // therefore passes None on purpose.
        _ = stoppingToken;
        var none = CancellationToken.None;

        var signal = command.Signal;
        SessionTransitionResult? transition = null;
        var interrupted = _controller.CurrentSession?.Id.Value;
        try
        {
            // A TERMINAL POSTED FOR A RECORDING THAT HAS ENDED IS IGNORED HERE, at the run, not at the
            // queue: the loop that posted it was watching a take that is over, and the recording in
            // flight now is somebody else's.
            if (command.ForSession is { } forSession && _controller.CurrentSession?.Id != forSession)
            {
                return new SessionCommandResult(SessionCommandDisposition.Ignored);
            }

            var optimisticRecording = false;
            var startedConfirmed = false;
            var optimisticProcessing = false;
            var recoverCancelledRecording =
                signal == PushToTalkSignal.Cancelled && _escapeRecoveryForSession;

            if (signal == PushToTalkSignal.Pressed &&
                command.IsHandsFree &&
                _controller.CurrentSession is { State: DictationSessionState.Recording } activeSession)
            {
                _activeTakeAllowsShortHold = true;
                _background.EnableHandsFree(
                    activeSession.Id,
                    _effects.RecordingSettings() with { IsHandsFree = true });
                _effects.ShowTransitionStatus(
                    new SessionTransitionResult(SessionTransitionKind.Started, activeSession, IsHandsFree: true));
                return new SessionCommandResult(SessionCommandDisposition.Applied, activeSession);
            }

            if (command.PromotionOnly)
            {
                return new SessionCommandResult(SessionCommandDisposition.Ignored);
            }

            if (signal == PushToTalkSignal.Pressed)
            {
                // THE MACHINE IS ASKED, AND THE POLICY IS APPLIED, HERE. Memory too low refuses the
                // recording; disk too low lets it run but stops the recovery copy being written, and
                // the persistence owner is told so before the recording starts.
                var admission = SystemResourceAdmissionPolicy.Evaluate(_resources.Probe());
                _persistence.CanPersistRecovery = admission.CanPersistRecovery;
                if (admission.Status != DictationAdmissionStatus.Ready)
                {
                    _effects.RecordResourcePressure(admission.Error);
                }

                if (!admission.CanStart)
                {
                    _effects.ShowMemoryCritical();
                    return new SessionCommandResult(SessionCommandDisposition.Applied);
                }

                if (!admission.CanPersistRecovery)
                {
                    _effects.ShowDiskLow();
                }

                _persistence.BeginAudioSpoolCapture();

                if (!Volatile.Read(ref _closed) && _controller.CurrentSession is null)
                {
                    optimisticRecording = true;
                    _effects.ShowTransitionStatus(
                        new SessionTransitionResult(SessionTransitionKind.Started, IsHandsFree: command.IsHandsFree));
                }
            }
            else
            {
                if (signal == PushToTalkSignal.Released &&
                    !recoverCancelledRecording &&
                    !Volatile.Read(ref _closed) &&
                    _controller.CurrentSession?.State == DictationSessionState.Recording)
                {
                    optimisticProcessing = true;
                    _effects.ShowProcessing();
                }

                _background.CloseStreamingAdmission();
                _finalization.ResetTranscriptionComplete();
                var escapeCancel = new CancellationTokenSource();
                Volatile.Write(ref _escapeCancel, escapeCancel);
                _ = CleanupRemaining;
                await ObserveOwnedStopAsync(_background.StopWatchdogAsync).ConfigureAwait(false);
            }

            try
            {
                var releaseToken = Volatile.Read(ref _escapeCancel)?.Token ?? none;
                var allowShortHold = _activeTakeAllowsShortHold || recoverCancelledRecording;
                var result = signal switch
                {
                    // THE PRESS BRINGS ITS OWN TARGET. Captured at admission, inside the key callback; the
                    // controller is told rather than asked, so the queue's hop cannot move the words.
                    PushToTalkSignal.Pressed when command.StartContext is { } startContext =>
                        await _controller.PressAsync(startContext, command.HoldDurationOffset, none).ConfigureAwait(false),
                    PushToTalkSignal.Pressed =>
                        await _controller.PressAsync(command.HoldDurationOffset, none).ConfigureAwait(false),
                    PushToTalkSignal.Released when command.ReleaseTarget is { } releaseTarget =>
                        await _controller.ReleaseAsync(releaseTarget, allowShortHold, releaseToken).ConfigureAwait(false),
                    PushToTalkSignal.Released => await _controller.ReleaseAsync(releaseContext: null, allowShortHold, releaseToken).ConfigureAwait(false),
                    PushToTalkSignal.Cancelled when recoverCancelledRecording && command.ReleaseTarget is { } escapeReleaseTarget =>
                        await _controller.ReleaseAsync(escapeReleaseTarget, allowShortHold: true, releaseToken).ConfigureAwait(false),
                    PushToTalkSignal.Cancelled when recoverCancelledRecording =>
                        await _controller.ReleaseAsync(releaseContext: null, allowShortHold: true, releaseToken).ConfigureAwait(false),
                    PushToTalkSignal.Cancelled => await _controller.CancelAsync(none).ConfigureAwait(false),
                    PushToTalkSignal.Discarded => await _controller.DiscardAsync(none).ConfigureAwait(false),
                    _ => throw new InvalidOperationException("Unsupported push-to-talk signal."),
                };

                // FROM HERE THE DICTATION IS KNOWN, AND EVERYTHING BELOW BELONGS TO IT. Above this line
                // the session either does not exist yet (a press) or is being read off the controller,
                // and lines written there honestly have no dictation. `Begin` restores rather than
                // clears, so this nesting inside another scope is safe.
                transition = result;
                interrupted = result.Session?.Id.Value;
                using var dictation = interrupted is { } known
                    ? DictationScope.Begin(known)
                    : NoScope.Instance;
                RecordTransition(result);
                if (result.Kind == SessionTransitionKind.Started && result.Session is not null)
                {
                    result = result with { IsHandsFree = command.IsHandsFree };
                    transition = result;
                    // Before the recovery copy is cleared: an older write-up may no longer claim it.
                    _cancelledTakes?.NoteRecordingStarted();
                    // The microphone is already open; the load runs beside it (#512).
                    _effects.PreloadSpeechEngine();
                    // A NEW RECORDING SUPERSEDES THE WAITING RECOVERY ONLY ONCE IT HAS STARTED. Clearing
                    // before admission or capture opened would destroy the last copy when low memory or
                    // a microphone refusal turns the press away with no replacement recording.
                    if (_persistence.HasPendingRecovery)
                    {
                        await _persistence.ClearRecoveryTextAsync().ConfigureAwait(false);
                    }

                    var recordingSettings = _effects.RecordingSettings();
                    _activeTakeAllowsShortHold = command.IsHandsFree ||
                        recordingSettings.Dictation().RecordingMode == DictationRecordingMode.Toggle;
                    _activeTakePolishIntent = command.StartContext?.PolishIntent ?? command.PolishIntent;
                    _activeTakeTranslationTarget = command.StartContext?.TranslationTarget ?? command.TranslationTarget;
                    _escapeRecoveryForSession = _effects.EscapeRecoveryEnabled;
                    await _persistence.CommitOrOpenAudioSpoolAsync(
                            result.Session.Id,
                            recordingSettings.Dictation(),
                            _persistence.CanPersistRecovery,
                            _activeTakePolishIntent,
                            _activeTakeTranslationTarget?.Code,
                            none)
                        .ConfigureAwait(false);
                    BeginSalvageTakeTracking(result.Session.Id);
                    // THE SETTINGS ARE READ ONCE, HERE, and the background work is told them: a recording
                    // that started under one auto-stop preference finishes under it.
                    await _background.StartAsync(
                            result.Session.Id,
                            recordingSettings with { IsHandsFree = command.IsHandsFree })
                        .ConfigureAwait(false);
                    startedConfirmed = true;
                }
                else if (result.Kind == SessionTransitionKind.FinalizeReady &&
                    result.Session is not null &&
                    result.Audio is not null)
                {
                    _activeTakeAllowsShortHold = false;
                    if (recoverCancelledRecording && _cancelledTakes is not null)
                    {
                        return await HandOffCancelledTakeAsync(result.Session.Id, result.Audio).ConfigureAwait(false);
                    }

                    // Useful speech work may still be processing after capture ended. Reuse the
                    // existing capture-complete status instead of leaving the recording pill active.
                    if (!recoverCancelledRecording &&
                        !Volatile.Read(ref _closed) &&
                        !(optimisticProcessing && result.Error is null))
                    {
                        _effects.ShowTransitionStatus(result);
                    }

                    await FinalizeAsync(result.Session.Id, result.Audio, recoverCancelledRecording, preserving: null)
                        .ConfigureAwait(false);
                    return new SessionCommandResult(SessionCommandDisposition.Applied, result.Session);
                }
                else if (result.Kind is SessionTransitionKind.Cancelled or SessionTransitionKind.Failed or SessionTransitionKind.Discarded)
                {
                    _activeTakeAllowsShortHold = false;
                    AbandonActiveTakeSalvage(result.Session?.Id);
                    await _persistence.DiscardAudioSpoolAsync(result.Session?.Id).ConfigureAwait(false);
                    if (optimisticRecording || (result.Kind == SessionTransitionKind.Discarded && optimisticProcessing))
                    {
                        _effects.CancelRecordingCue();
                    }

                    await _background.StopAsync(none).ConfigureAwait(false);
                    await _controller.ResetAsync(none).ConfigureAwait(false);
                }
                else
                {
                    if (signal == PushToTalkSignal.Pressed && result.Kind != SessionTransitionKind.Started)
                    {
                        await _persistence.DiscardAudioSpoolAsync(result.Session?.Id).ConfigureAwait(false);
                    }

                    if (optimisticRecording)
                    {
                        _effects.CancelRecordingCue();
                    }
                }

                // AFTER A REFUSED PRESS THE PILL HOLDS THE REASON. A release or tap that finds nothing to end has a
                // blank status, which removed it.
                var nothingToEndAfterRefusal = _refusalOnScreen &&
                    result.Kind == SessionTransitionKind.Ignored &&
                    signal is PushToTalkSignal.Released or PushToTalkSignal.Discarded;
                if (!(optimisticRecording && result.Kind == SessionTransitionKind.Started) && !nothingToEndAfterRefusal)
                {
                    _effects.ShowTransitionStatus(result);
                }

                return new SessionCommandResult(SessionCommandDisposition.Applied, result.Session);
            }
            catch when (optimisticRecording && !startedConfirmed)
            {
                _effects.CancelRecordingCue();
                throw;
            }
        }
        catch (RetainedStopException)
        {
            RetainCleanup(
                new AppError(AppErrorCode.RuntimeResourceBusy, AppErrorStage.RuntimeResource, CanRetry: true),
                SessionFailureKind.Failed);
            return new SessionCommandResult(SessionCommandDisposition.Failed, transition?.Session);
        }
        catch (OperationCanceledException)
        {
            // THE CATCH RUNS AFTER THE TRY'S SCOPE HAS BEEN DISPOSED, so the id is carried in a
            // variable rather than inherited.
            using var failed = interrupted is { } timedOut
                ? DictationScope.Begin(timedOut)
                : NoScope.Instance;
            if (await TryHandleEscapeCancellationAsync(interrupted).ConfigureAwait(false) is { } escaped)
            {
                return escaped;
            }

            await RecoverFailedSessionAsync(
                    new AppError(AppErrorCode.SessionTimedOut, AppErrorStage.Session, CanRetry: true),
                    SessionFailureKind.TimedOut)
                .ConfigureAwait(false);
            return new SessionCommandResult(SessionCommandDisposition.Failed, transition?.Session);
        }
        catch (PreviewNotRetiredException)
        {
            // THE RUNTIME COULD NOT BE RETIRED, and the take is not transcribed beside it. Recorded
            // already as the preview's; the session is reset as a failed one with the runtime's own
            // error, so the log says what ended the dictation and the status says it was reset safely.
            using var failed = interrupted is { } busy
                ? DictationScope.Begin(busy)
                : NoScope.Instance;
            await RecoverFailedSessionAsync(
                    new AppError(AppErrorCode.RuntimeResourceBusy, AppErrorStage.RuntimeResource, CanRetry: true),
                    SessionFailureKind.Failed)
                .ConfigureAwait(false);
            return new SessionCommandResult(SessionCommandDisposition.Failed, transition?.Session);
        }
        catch (Exception exception) when (exception is not (StackOverflowException or OutOfMemoryException))
        {
            using var failed = interrupted is { } broken
                ? DictationScope.Begin(broken)
                : NoScope.Instance;
            _effects.RecordSessionFailure();
            await RecoverFailedSessionAsync(
                    new AppError(AppErrorCode.InvalidTransition, AppErrorStage.Session, CanRetry: true),
                    SessionFailureKind.Failed)
                .ConfigureAwait(false);
            return new SessionCommandResult(SessionCommandDisposition.Failed, transition?.Session);
        }
        finally
        {
            _finalization.ResetTranscriptionComplete();
            ReleaseProcessingDeadline();
            if (!HasRetainedCleanup)
            {
                await _effects.RecordDictationEdgeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The preview's worker was not seen gone after two kills: the finalisation does not begin.</summary>
    private sealed class PreviewNotRetiredException : Exception;

    /// <summary>Capture is complete: the background work is stopped and the audio becomes text, under one deadline.</summary>
    /// <remarks>
    /// THE DEADLINE IS ARMED BEFORE THE BACKGROUND WORK IS STOPPED and published before the first
    /// await, so it covers the preview's worker being waited for as well as the transcription and
    /// the delivery - the shell's order - and so a lock or an exit arriving during those stops finds
    /// something to cancel. THE CAPTURE HAS ALREADY STOPPED (the release before this), so the preview's
    /// worker is waited for after the microphone is closed, never before. The deadline stays armed
    /// until the command's finally, after any recovery, so a lock or an exit can still cancel a
    /// finalisation that is being recovered.
    ///
    /// PREVIEW RELEASES ITS RESOURCES BEFORE THE FINAL TRANSCRIPTION, AND A REFUSED STOP IS NOT A
    /// RELEASE. The stop's report is read, not dropped: a preview whose engine refused to stop - its
    /// worker still there, still holding the lease the final engine needs - is ended by force under
    /// <see cref="PreviewAbortDeadline"/>, and asked for once more under the same when the first kill
    /// was not seen through (a killed worker's exit takes time to see; the second attempt kills again
    /// and watches again). One still not seen gone after both is a runtime that cannot be retired,
    /// and the final engine is NOT put beside it: the dictation ends as a failed session, reset
    /// safely, recorded as the runtime's failure. A preview that fails to start or to answer never
    /// fails a recording; a worker that cannot be killed is not a preview failure but the machine's.
    /// </remarks>
    private async Task<SessionCommandResult?> TryHandleEscapeCancellationAsync(Guid? interrupted)
    {
        if (!_finalization.IsEscapeClaimed ||
            _controller.CurrentSession?.State is not (DictationSessionState.Recording or DictationSessionState.Finalizing))
        {
            return null;
        }

        _finalization.ResetTranscriptionComplete();
        if (_ownedStops.Count > 0 || HasRetainedCleanup)
        {
            RetainCleanup(
                new AppError(AppErrorCode.RuntimeResourceBusy, AppErrorStage.RuntimeResource, CanRetry: true),
                SessionFailureKind.Failed);
            return new SessionCommandResult(SessionCommandDisposition.Failed);
        }

        var none = CancellationToken.None;
        if (await StopBackgroundForCancelAsync().ConfigureAwait(false) is { } retained)
        {
            return retained;
        }

        if (_persistence.HasPendingRecovery)
        {
            await _persistence.ClearRecoveryTextAsync().ConfigureAwait(false);
        }

        AbandonActiveTakeSalvage(
            interrupted is { } activeEscapedId ? new DictationSessionId(activeEscapedId) : null);
        await _persistence.DiscardAudioSpoolAsync(interrupted is { } escapedId ? new DictationSessionId(escapedId) : null)
            .ConfigureAwait(false);

        var cancelledResult = await _controller.CancelAsync(none).ConfigureAwait(false);
        RecordTransition(cancelledResult);
        await _controller.ResetAsync(none).ConfigureAwait(false);
        _effects.ShowTransitionStatus(cancelledResult);
        return new SessionCommandResult(SessionCommandDisposition.Applied, cancelledResult.Session);
    }

    /// <summary>A cancelled take kept for Undo ends here as far as the session goes; it is written up afterwards. Ref: #635.</summary>
    private async Task<SessionCommandResult> HandOffCancelledTakeAsync(DictationSessionId sessionId, CapturedAudio audio)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        var take = new CancelledTake(
            sessionId,
            _salvageBuffer.ResolveFinalAudio(sessionId, audio, out _),
            _controller.CurrentSession?.Target ?? default,
            _activeTakePolishIntent,
            _activeTakeTranslationTarget);
        _activeTakePolishIntent = DictationPolishIntent.Configured;
        _activeTakeTranslationTarget = null;
        _ = _persistence.FlushAndFinalizeAudioSpoolAsync(sessionId, CancellationToken.None);
        AbandonActiveTakeSalvage(sessionId);
        if (await StopBackgroundForCancelAsync().ConfigureAwait(false) is { } retained)
        {
            return retained;
        }

        var ended = await _controller.HandOffAsync(sessionId).ConfigureAwait(false);
        _escapeRecoveryForSession = false;
        await _controller.ResetAsync(CancellationToken.None).ConfigureAwait(false);
        if (ended.Kind == SessionTransitionKind.Cancelled)
        {
            _cancelledTakes!.Enqueue(take);
        }

        return new SessionCommandResult(SessionCommandDisposition.Applied, ended.Session);
    }

    /// <summary>Stops the take's background work for a cancel; a result means something would not stop and the cleanup is kept.</summary>
    private async Task<SessionCommandResult?> StopBackgroundForCancelAsync()
    {
        try
        {
            await ObserveOwnedStopAsync(_background.StopWatchdogAsync).ConfigureAwait(false);
            var stopped = await ObserveBackgroundStopAsync(
                    () => _background.StopAsync(CleanupRemaining),
                    processingToken: CancellationToken.None)
                .ConfigureAwait(false);
            var previewStillRunning = stopped.Preview == StopOutcome.StillRunning &&
                await ObservePreviewAbortAsync().ConfigureAwait(false) == StopOutcome.StillRunning &&
                await ObservePreviewAbortAsync().ConfigureAwait(false) == StopOutcome.StillRunning;
            if (previewStillRunning)
            {
                _effects.RecordPreviewStillRunning();
            }

            if (previewStillRunning ||
                stopped.Streaming == StopOutcome.StillRunning ||
                stopped.AutoStop == StopOutcome.StillRunning)
            {
                RetainCleanup(
                    new AppError(AppErrorCode.RuntimeResourceBusy, AppErrorStage.RuntimeResource, CanRetry: true),
                    SessionFailureKind.Failed);
                return new SessionCommandResult(SessionCommandDisposition.Failed);
            }
        }
        catch (RetainedStopException)
        {
            RetainCleanup(
                new AppError(AppErrorCode.RuntimeResourceBusy, AppErrorStage.RuntimeResource, CanRetry: true),
                SessionFailureKind.Failed);
            return new SessionCommandResult(SessionCommandDisposition.Failed);
        }

        return null;
    }

    internal TimeSpan ComputeFinalizationDeadline(int sampleCount, int sampleRate)
    {
        if (_processingDeadline != MaximumFinalProcessingDuration)
        {
            return _processingDeadline;
        }

        var audioSeconds = sampleRate > 0
            ? sampleCount / (double)sampleRate
            : 0.0;
        var scaledSeconds = Math.Clamp(120.0 + (audioSeconds * 0.5), 180.0, 2100.0);
        return TimeSpan.FromSeconds(scaledSeconds);
    }

    private async Task FinalizeAsync(
        DictationSessionId sessionId,
        CapturedAudio audio,
        bool recoveryOnly,
        SystemLifecycleTransition? preserving,
        bool maxDurationReached = false)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        var recordingEndedAt = _clock.GetTimestamp();
        var polishIntent = _activeTakePolishIntent;
        var translationTarget = _activeTakeTranslationTarget;
        _activeTakePolishIntent = DictationPolishIntent.Configured;
        _activeTakeTranslationTarget = null;
        audio = _salvageBuffer.ResolveFinalAudio(sessionId, audio, out _);
        _ownedAudio = audio;
        var takeFence = EnsureActiveTakeFence(sessionId);
        // THE WORDS DO NOT WAIT FOR THE DISK (#663). A lock, a sleep and a quit do: there the file is what survives.
        var recordingCopy = _persistence.FlushAndFinalizeAudioSpoolAsync(sessionId, CancellationToken.None);
        if (preserving is not null || Volatile.Read(ref _closed))
        {
            await recordingCopy.ConfigureAwait(false);
        }
        if (recoveryOnly || preserving is not null)
        {
            _escapeRecoveryForSession = false;
        }

        try
        {
            var ordinary = !recoveryOnly && preserving is null && !Volatile.Read(ref _closed);
            var ordinaryPhase = ordinary ? BeginOrdinaryCleanupPhase() : null;
            if (!ordinary)
            {
                _ = CleanupRemaining;
            }

            var processing = new CancellationTokenSource(
                ComputeFinalizationDeadline(audio.Samples.Length, audio.SampleRate),
                _clock);
            Volatile.Write(ref _processing, processing);
            if (_finalization.IsEscapeClaimed)
            {
                Cancel(processing);
            }

            if (ordinary)
            {
                UatRuntimePhaseJournal.RecordSession(UatRuntimePhase.OrdinaryReleaseEntered, sessionId.Value);
            }

            var stopped = await ObserveBackgroundStopAsync(
                    () => ordinaryPhase is not null
                        ? _background.CompleteOrdinaryAsync(ordinaryPhase.Remaining, processing.Token)
                        : _background.StopAsync(CleanupRemaining),
                    ordinaryPhase,
                    processing.Token)
                .ConfigureAwait(false);
            if (stopped.Streaming == StopOutcome.StillRunning || stopped.AutoStop == StopOutcome.StillRunning)
            {
                RetainCleanup(
                    new AppError(AppErrorCode.RuntimeResourceBusy, AppErrorStage.RuntimeResource, CanRetry: true),
                    SessionFailureKind.Failed);
                throw new RetainedStopException();
            }

            if (stopped.Preview == StopOutcome.StillRunning &&
                await ObservePreviewAbortAsync().ConfigureAwait(false) == StopOutcome.StillRunning &&
                await ObservePreviewAbortAsync().ConfigureAwait(false) == StopOutcome.StillRunning)
            {
                _effects.RecordPreviewStillRunning();
                throw new PreviewNotRetiredException();
            }

            if (_finalization.IsEscapeClaimed)
            {
                Cancel(processing);
                processing.Token.ThrowIfCancellationRequested();
            }

            if (preserving is { } transition)
            {
                _effects.ShowInterruptionPreserving(transition);
            }

            // A FINALISATION THAT STARTS AFTER ADMISSION CLOSED KEEPS ITS WORDS: the app is leaving, and
            // a paste into whatever is in front is not the place for them. The recovery copy is.
            processing.Token.ThrowIfCancellationRequested();
            await _finalization.RunAsync(
                    sessionId,
                    audio,
                    recoveryOnly || _finalization.IsPromotedToEscapeRecovery || Volatile.Read(ref _closed),
                    maxDurationReached,
                    polishIntent,
                    translationTarget,
                    escapeRecoveryRequested: recoveryOnly || _finalization.IsPromotedToEscapeRecovery,
                    takeFence,
                    processing.Token,
                    recordingEndedAt)
                .ConfigureAwait(false);
        }
        finally
        {
            DetachWorkerExitSubscription();
            _escapeRecoveryForSession = false;
        }
    }

    /// <summary>Releases the deadline this command armed, if it armed one. Called last, after any recovery.</summary>
    private void ReleaseProcessingDeadline()
    {
        var escapeCancel = Interlocked.Exchange(ref _escapeCancel, null);
        if (escapeCancel is not null)
        {
            if (HasRetainedCleanup)
            {
                _retainedProcessing.Add(escapeCancel);
            }
            else
            {
                escapeCancel.Dispose();
            }
        }

        var processing = Interlocked.Exchange(ref _processing, null);
        if (processing is not null)
        {
            if (HasRetainedCleanup)
            {
                _retainedProcessing.Add(processing);
            }
            else
            {
                processing.Dispose();
            }
        }

        if (!HasRetainedCleanup)
        {
            EndCleanupPhase();
            _backgroundStopStarted = false;
            GC.KeepAlive(_ownedAudio);
            _ownedAudio = null;
        }
    }
}
