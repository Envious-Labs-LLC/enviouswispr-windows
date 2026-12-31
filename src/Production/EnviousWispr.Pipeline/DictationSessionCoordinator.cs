using System.Threading.Channels;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Sessions;

namespace EnviousWispr.Pipeline;

/// <summary>What became of a submitted push-to-talk signal.</summary>
public enum SessionCommandDisposition
{
    /// <summary>The executor ran the command; <see cref="SessionCommandResult.Session"/> is its answer.</summary>
    Applied,

    /// <summary>A terminal signal arrived while an identical one was already waiting; the first one carries it.</summary>
    Ignored,

    /// <summary>A press arrived while the session gate was held or a command was pending; nothing was recorded.</summary>
    Busy,

    /// <summary>Admission had closed for shutdown before the command could run.</summary>
    Stopping,

    /// <summary>The executor threw; the exception was observed and logged by whoever owns the executor.</summary>
    Failed,
}

/// <param name="Disposition">What happened to the command.</param>
/// <param name="Session">The session the executor reported, when it reported one.</param>
/// <param name="BusyHolder">
/// For a press refused Busy: what held the session at that moment, or null when it was a dictation's own
/// command. Decided under the same lock as the refusal, so the reason cannot drift from the decision.
/// </param>
/// <param name="WasQueued">
/// True when the command had to wait for an earlier command or an outside holder of the session gate
/// before it ran. This is the evidence that the window the queue exists for was actually entered.
/// </param>
public sealed record SessionCommandResult(
    SessionCommandDisposition Disposition,
    DictationSessionSnapshot? Session = null,
    bool WasQueued = false,
    SessionHolder? BusyHolder = null,
    bool PressRefused = false);

/// <summary>What is holding the session when it is not a dictation.</summary>
public enum SessionHolder
{
    UpdateApply,
    LastDictationReuse,
    FileTranscription,

    /// <summary>"Delete all EnviousWispr data" is running: held from the confirmation until the app has left.</summary>
    DataDeletion,

    /// <summary>A final speech engine switch or model removal is tearing down and reconfiguring transcription.</summary>
    SpeechEngineSwitch,

    /// <summary>A saved dictation is being pasted from Home's Undo or History's Paste; it borrows the clipboard and a target.</summary>
    SavedDictationPaste,

    /// <summary>"Relaunch to apply" is closing the app to open it again: held until the app has left.</summary>
    AppRelaunch,
}

/// <summary>Why a hold was refused.</summary>
public enum SessionHoldRefusal
{
    /// <summary>The app is shutting down.</summary>
    Closed,

    /// <summary>A dictation is recording, or one of its commands is waiting or running.</summary>
    Dictation,

    /// <summary>Something else holds the session; <see cref="SessionHoldAttempt.HeldBy"/> says what.</summary>
    Held,
}

/// <summary>A hold, or why there is none.</summary>
/// <param name="Hold">The hold; disposing gives the session back. Null when refused.</param>
/// <param name="Refusal">Why it was refused, when it was.</param>
/// <param name="HeldBy">What holds the session, when <see cref="SessionHoldRefusal.Held"/>.</param>
public sealed record SessionHoldAttempt(
    IDisposable? Hold,
    SessionHoldRefusal? Refusal = null,
    SessionHolder? HeldBy = null);

/// <summary>What a session command is: a key, Windows interrupting, or the recording's own limit.</summary>
public enum SessionCommandKind
{
    /// <summary>A push-to-talk signal from the hook, the auto-stop, or the shell.</summary>
    PushToTalk,

    /// <summary>Windows is locking or suspending: whatever is recording is preserved, whatever else is reset.</summary>
    Interruption,

    /// <summary>The recording has run for as long as it is allowed; if it is still the one recording, capture stops and is transcribed.</summary>
    Timeout,

    /// <summary>Active audio capture stalled or disconnected unexpectedly mid-take; transition immediately out of recording.</summary>
    CaptureFault,
}

/// <param name="Kind">What the command is.</param>
/// <param name="Signal">For a push-to-talk command: the signal. Ignored for the other kinds.</param>
/// <param name="StartContext">For a press: what it was about, captured at admission. Null otherwise.</param>
/// <param name="Transition">For an interruption: which one.</param>
/// <param name="TimedOutSession">For a timeout: the recording that was armed.</param>
/// <param name="ForSession">
/// For a terminal that a loop posted on a recording's behalf - the auto-stop's release - the recording
/// it was for. Validated when the command runs, not when it was queued: a release a retired loop
/// posts late is for a recording that has ended, and must not end the one after it.
/// </param>
public sealed record SessionCommand(
    SessionCommandKind Kind,
    PushToTalkSignal Signal,
    RecordingStartContext? StartContext = null,
    SystemLifecycleTransition? Transition = null,
    DictationSessionId? TimedOutSession = null,
    DictationSessionId? ForSession = null,
    bool IsHandsFree = false,
    bool PromotionOnly = false,
    ReleaseTargetContext? ReleaseTarget = null,
    AppError? CaptureError = null,
    DictationPolishIntent PolishIntent = DictationPolishIntent.Configured,
    DictationTranslationTarget? TranslationTarget = null,
    TimeSpan HoldDurationOffset = default)
{
    public SessionCommand(PushToTalkSignal signal, RecordingStartContext? startContext = null)
        : this(SessionCommandKind.PushToTalk, signal, startContext)
    {
    }

    /// <summary>A press takes the gate at admission; nothing else does.</summary>
    public bool IsPress => Kind == SessionCommandKind.PushToTalk && Signal == PushToTalkSignal.Pressed && !PromotionOnly;

    /// <summary>The recording a terminal is for - a loop's release or a timeout names one; a key's terminal is for whatever is in flight.</summary>
    public DictationSessionId? TerminalIdentity => ForSession ?? TimedOutSession;

    /// <summary>
    /// A command that ends the recording in flight. One may wait at a time; a second is ignored,
    /// because the recording it would end is already ending. An interruption is not one: it runs
    /// whatever came before it, since Windows locking is a fact whether or not a release was queued.
    /// </summary>
    public bool IsTerminal => Kind switch
    {
        SessionCommandKind.PushToTalk => Signal != PushToTalkSignal.Pressed,
        SessionCommandKind.Timeout or SessionCommandKind.CaptureFault => true,
        _ => false,
    };
}

/// <summary>The body of one session command, run by the coordinator one at a time.</summary>
public interface ISessionCommandExecutor
{
    Task<SessionCommandResult> ExecuteAsync(SessionCommand command, CancellationToken stoppingToken);

    bool HasRetainedCleanup => false;

    /// <summary>Runs retained cleanup in the original command slot; false means unsafe reuse.</summary>
    Task<bool> JoinRetainedCleanupAsync() => Task.FromResult(true);

    /// <summary>
    /// A queued interruption has waited longer than it may behind the command that was running when
    /// Windows locked. Runs outside the session, while that command is still running, as the shell's
    /// five-second wait used to report from outside the gate; the command itself will not run.
    /// </summary>
    Task ExpireAsync(SessionCommand command) => Task.CompletedTask;

    /// <summary>Whether a finalisation is in flight under its processing deadline.</summary>
    bool IsProcessing => false;

    /// <summary>
    /// Cancels the finalisation in flight, if any, now - not when the next command reaches the front
    /// of the queue. The shell's exit policy: the transcription it is waiting behind stops first.
    /// </summary>
    void CancelProcessing()
    {
    }

    /// <summary>
    /// Cancels the active transcription decode immediately for Escape without queueing behind FinalizeAsync.
    /// Returns true when an active finalising transcription was cancelled.
    /// </summary>
    bool TryCancelProcessingForEscape() => false;

    /// <summary>Whether a cancelled take, already let go of by the session, is still being written up.</summary>
    bool IsFinishingCancelledTake => false;

    /// <summary>Waits up to the budget for cancelled takes to be written up; false when some are left.</summary>
    Task<bool> FinishCancelledTakesAsync(TimeSpan budget) => Task.FromResult(true);

    /// <summary>Nothing more is written up.</summary>
    void StopCancelledTakes()
    {
    }

    /// <summary>Admission has closed for good: a delivery not yet issued is not issued from now on.</summary>
    void Close()
    {
    }

    /// <summary>
    /// The session's teardown, run only once nothing is using the session: the background work stopped
    /// under the deadline, each owner saying whether it finished, then whatever the executor's port
    /// disposes.
    /// </summary>
    Task<SessionTeardownReport> TearDownAsync(TimeSpan deadline) => Task.FromResult(SessionTeardownReport.Nothing);
}

/// <summary>
/// Accepts push-to-talk signals and runs them one at a time, keeping a release or a cancel that arrives
/// while the previous command is still running instead of throwing it away.
/// </summary>
/// <remarks>
/// THE ZERO-TIMEOUT GATE IT REPLACES DROPPED THE KEY-UP. A press holds the session gate for as long as
/// starting the recording takes, and starting a recording includes opening the microphone and starting
/// live preview, which on a busy machine is longer than a quick tap. The release arrived, found the gate
/// held, and was discarded without a word - so the recording ran on until the next press, and the person
/// who tapped the key saw nothing happen. Ref #86, and finding 1 on #148.
///
/// A PRESS AND A RELEASE ARE ADMITTED DIFFERENTLY, ON PURPOSE. A release or cancel is queued and runs when
/// the gate is next free, because the recording it ends already exists and must end. A press takes the
/// gate synchronously at admission or is refused as <see cref="SessionCommandDisposition.Busy"/>: a press
/// that ran later - after an update check that held the gate through a download, after lock recovery -
/// would open a microphone nobody was still asking for. That is the same answer the old zero-timeout
/// probe gave a press, now said out loud. The refusal happens before the first await, so a caller that
/// fires and forgets still gets the decision made at the moment it called.
///
/// ONE CONSUMER, SO A COMMAND RUNS AFTER THE ONE BEFORE IT FINISHES. A queued release therefore runs
/// after the press it belongs to has fully started, which is what the state machine expects. Two terminal
/// signals in a row are one: the second is <see cref="SessionCommandDisposition.Ignored"/>. The queue is
/// never longer than a press and the terminal that ends it.
///
/// THE SESSION IS OWNED HERE. The watchdog's timeout and Windows locking or suspending are commands on
/// this queue; the update check holds the session through <see cref="TryHold"/>; shutdown is
/// <see cref="ShutdownAsync"/>, which runs the executor's teardown after the last command. Nothing
/// outside this class takes the gate.
///
/// AN INTERRUPTION HAS FIVE SECONDS TO REACH THE FRONT. The shell used to wait that long for its gate
/// and then report recovery as pending, while whatever held the gate carried on. The queue keeps that:
/// an interruption admitted behind a running command expires if the command has not finished in
/// <see cref="InterruptionPatience"/>, the executor is told so at that moment - outside the session,
/// as the shell reported it - and the command is skipped when its turn comes.
/// </remarks>
public sealed class DictationSessionCoordinator : IAsyncDisposable
{
    /// <summary>How long an interruption may wait behind the command that was running when Windows locked.</summary>
    public static readonly TimeSpan InterruptionPatience = TimeSpan.FromSeconds(5);

    private readonly PasteKeyGate? _keyGate;
    private readonly ISessionCommandExecutor _executor;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly TimeProvider _clock;
    private int _holds;
    /// <summary>What holds the session while <see cref="_holds"/> is above zero. One at a time: the gate admits one.</summary>
    private SessionHolder? _heldBy;
    private bool _gateDisposed;
    private readonly Func<RecordingStartContext>? _captureStartContext;
    private readonly Func<ReleaseTargetContext?>? _captureReleaseTarget;
    private readonly Func<TextDeliveryOptions?, ReleaseTargetContext?>? _captureReleaseTargetWithOptions;
    private readonly Func<DictationPolishIntent, DictationTranslationTarget?>? _captureTranslationTarget;
    private readonly Action? _onDispose;
    private readonly Channel<QueuedCommand> _queue;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _admission = new();
    private readonly List<Task> _expiries = [];

    public event Action? HoldReleased;

    /// <summary>Raised outside the admission lock whenever a hold or command leaves the session completely idle.</summary>
    public event Action? BecameIdle;

    /// <summary>Raised outside the admission lock when a command is refused with <see cref="SessionCommandDisposition.Busy"/>.</summary>
    public event Action<PushToTalkSignal, SessionHolder?>? CommandBusy;

    private bool _expiryFaulted;
    private readonly Task _consumer;
    private QueuedCommand? _activeQueued;
    private TextDeliveryOptions? _admittedPressDeliveryOptions;
    private int _pendingOrRunning;

    /// <summary>The newest command written to the queue, under the admission lock.</summary>
    private QueuedCommand? _newestAdmitted;
    private int _queuedPresses;
    private int _gateWaitsEntered;
    /// <summary>The recordings the pending terminals are for: null for a key's or a timeout's, which is for whatever is in flight.</summary>
    private readonly List<DictationSessionId?> _pendingTerminals = [];
    /// <summary>The recording in flight as the commands' results reported it: set by a press that started one, cleared by the terminal that ended it.</summary>
    private DictationSessionId? _recording;
    private bool _recordingIsHandsFree;
    private bool _closed;
    /// <summary>How many commands the executor is inside right now: one, or none. Read by the shutdown's report.</summary>
    private int _running;
    /// <summary>How many commands the consumer loop is currently inside <see cref="RunAsync"/> for, through gate release and completion.</summary>
    private int _inRunAsync;
    // Completion observation only: the original RunAsync slot remains the cleanup owner.
    private TaskCompletionSource? _retainedSlotReleased;
    internal Task? RetainedSlotCompletion => Volatile.Read(ref _retainedSlotReleased)?.Task;
    private TaskCompletionSource? _noHolds;
    private Task<ShutdownReport>? _shutdown;

    /// <param name="executor">Runs one command at a time.</param>
    /// <param name="captureStartContext">
    /// Called synchronously when a press is admitted, before any await, so the target and delivery
    /// choice belong to the instant of the press rather than to whenever the consumer gets to it.
    /// </param>
    /// <param name="clock">Stamps admissions; an interruption that waited too long behind a running command stands down.</param>
    /// <param name="captureReleaseTarget">
    /// Called synchronously when a key release is admitted, before any await, so cursor-at-release
    /// targeting freezes the foreground window at the instant of release.
    /// </param>
    public DictationSessionCoordinator(
        ISessionCommandExecutor executor,
        Func<RecordingStartContext>? captureStartContext = null,
        TimeProvider? clock = null,
        Func<ReleaseTargetContext?>? captureReleaseTarget = null,
        Func<TextDeliveryOptions?, ReleaseTargetContext?>? captureReleaseTargetWithOptions = null,
        Action? onDispose = null,
        Func<DictationPolishIntent, DictationTranslationTarget?>? captureTranslationTarget = null,
        PasteKeyGate? keyGate = null)
    {
        ArgumentNullException.ThrowIfNull(executor);
        _keyGate = keyGate;
        _executor = executor;
        _clock = clock ?? TimeProvider.System;
        _captureStartContext = captureStartContext;
        _captureReleaseTarget = captureReleaseTarget;
        _captureReleaseTargetWithOptions = captureReleaseTargetWithOptions;
        _captureTranslationTarget = captureTranslationTarget;
        _onDispose = onDispose;
        _queue = Channel.CreateUnbounded<QueuedCommand>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        _consumer = ConsumeAsync();
    }

    /// <summary>How many commands are waiting or running. Exposed for tests and shutdown accounting.</summary>
    public int PendingCount => Volatile.Read(ref _pendingOrRunning);

    /// <summary>What holds the session right now, or null when no hold is taken.</summary>
    public SessionHolder? HeldBy
    {
        get
        {
            lock (_admission)
            {
                return _holds > 0 ? _heldBy : null;
            }
        }
    }

    /// <summary>Whether nothing holds the session: no command running, no hold taken.</summary>
    internal bool IsIdle => !_gateDisposed && _sessionGate.CurrentCount == 1;

    /// <summary>
    /// Takes the session for something that is not a dictation - an update check that must not run
    /// under a recording - and refuses if anything is pending, running, or already holding it. A
    /// press admitted while the hold is held is <see cref="SessionCommandDisposition.Busy"/>; a
    /// terminal or an interruption waits for the hold to be released, as it waits for a command.
    /// </summary>
    public SessionHoldAttempt TryHold(SessionHolder holder)
    {
        lock (_admission)
        {
            if (_closed)
            {
                return new SessionHoldAttempt(null, SessionHoldRefusal.Closed);
            }

            // ANOTHER HOLDER IS NAMED BEFORE A DICTATION IS BLAMED. A key released while a file job
            // holds the session queues a terminal behind the hold, so the pending count is not zero -
            // but the file is still why nothing else can have the session.
            if (_holds > 0)
            {
                return new SessionHoldAttempt(null, SessionHoldRefusal.Held, _heldBy);
            }

            // A RECORDING IN FLIGHT IS NOT IDLE, though its press has finished and handed the gate back:
            // capture runs between the press and the release with nothing holding the gate. A hold taken
            // then made the release wait behind it, and the microphone ran on past the key. Ref: #211.
            // A CANCELLED TAKE BEING WRITTEN UP IS STILL A DICTATION to whatever wants the speech engine or a
            // restart; a paste from History does not. Ref: #635.
            var writingUp = holder is SessionHolder.UpdateApply or SessionHolder.FileTranscription or SessionHolder.SpeechEngineSwitch or SessionHolder.AppRelaunch &&
                _executor.IsFinishingCancelledTake;
            if (writingUp || _recording is not null || _pendingOrRunning > 0 || !_sessionGate.Wait(0))
            {
                return new SessionHoldAttempt(null, SessionHoldRefusal.Dictation);
            }

            _holds++;
            _heldBy = holder;
            return new SessionHoldAttempt(new Hold(this));
        }
    }

    /// <summary>A hold is given back under the admission lock; a gate already disposed is not released.</summary>
    private void ReleaseHold()
    {
        var notifyAvailable = false;
        lock (_admission)
        {
            _holds--;
            if (!_gateDisposed)
            {
                _sessionGate.Release();
            }

            if (_holds == 0)
            {
                _heldBy = null;
                _noHolds?.TrySetResult();
                notifyAvailable = !_closed && _recording is null && _pendingOrRunning == 0;
            }
        }

        if (notifyAvailable)
        {
            HoldReleased?.Invoke();
            BecameIdle?.Invoke();
        }
    }

    /// <summary>
    /// Windows is locking or suspending. Admitted whatever else is queued - the fact is a fact - and
    /// run after it. If it has not reached the session in <see cref="InterruptionPatience"/>, the
    /// executor is told at that moment that recovery is pending - what the shell's five-second wait
    /// for its gate used to report - and the interruption is skipped when its turn comes.
    /// </summary>
    /// <remarks>
    /// A FINALISATION IN FLIGHT IS LEFT TO FINISH. It used to be cancelled so this command got its turn
    /// inside those five seconds, which threw away a dictation a healthy engine needed one more second
    /// for. It ends under the same delivery rules as one this command starts: typed only into the window
    /// it was dictated into, otherwise kept on the clipboard and in History. Only the shell's exit
    /// cancels. Ref #577.
    /// </remarks>
    public Task<SessionCommandResult> InterruptAsync(SystemLifecycleTransition transition)
    {
        // A PASTE WAITING FOR KEYS ENDS HERE, not when its turn comes: a lock or a sleep no longer cancels the
        // take in flight (#577), and the wait must not paste into what is in front afterwards. Ref: #499.
        _keyGate?.Stop();
        return Submit(new SessionCommand(SessionCommandKind.Interruption, PushToTalkSignal.Cancelled, Transition: transition));
    }

    /// <summary>Whether a finalisation is in flight: a transcription or a delivery under its deadline.</summary>
    public bool IsProcessing => _executor.IsProcessing;

    /// <summary>
    /// True while a dictation start is queued or running, or a take is active and no terminal has been queued yet.
    /// </summary>
    public bool IsStartingOrRecording
    {
        get
        {
            lock (_admission)
            {
                if (_pendingTerminals.Count > 0 || _activeQueued?.Command.IsTerminal == true)
                {
                    return false;
                }

                return _recording is not null || _queuedPresses > 0 || _activeQueued?.Command.IsPress == true;
            }
        }
    }

    /// <summary>Cancels the finalisation in flight, if any: the shell's exit policy, made by its lifetime after admission has closed and before the session is asked to shut down.</summary>
    public void CancelProcessing() => _executor.CancelProcessing();

    /// <summary>
    /// The recording armed as <paramref name="sessionId"/> has run for as long as it is allowed. A
    /// terminal like a release: if one is already waiting, the recording is ending anyway and this is
    /// ignored; when it runs, the executor checks the recording is still the one that was armed.
    /// </summary>
    public Task<SessionCommandResult> TimeOutAsync(DictationSessionId sessionId) =>
        Submit(new SessionCommand(SessionCommandKind.Timeout, PushToTalkSignal.Cancelled, TimedOutSession: sessionId));

    /// <summary>
    /// Refuses everything from now on, without waiting: nothing more is admitted, and a command already
    /// queued but not yet started is refused when its turn comes. The command running now finishes on
    /// its own terms. The shell calls this before its first await when leaving.
    /// </summary>
    public void Close()
    {
        lock (_admission)
        {
            _closed = true;
            _queue.Writer.TryComplete();
        }

        _keyGate?.StopForGood();
        _executor.Close();
        _stopping.Cancel();
    }

    /// <summary>
    /// Closes admission against new presses while preserving any active take (enqueuing an exit-preservation
    /// release if currently recording) so the in-flight take can finish cleanly inside a bounded exit window.
    /// </summary>
    public void CloseForExitPreservation()
    {
        _keyGate?.StopForGood();
        lock (_admission)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            var recordingInFlight = _recording is not null || _activeQueued?.Command.IsPress == true;
            if (recordingInFlight &&
                _pendingTerminals.Count == 0 &&
                _activeQueued?.Command.IsTerminal != true)
            {
                var exitRelease = new QueuedCommand(
                    new SessionCommand(SessionCommandKind.PushToTalk, PushToTalkSignal.Released),
                    gateReserved: false)
                {
                    AllowAfterClose = true,
                };
                _pendingTerminals.Add(null);
                _pendingOrRunning++;
                if (!_queue.Writer.TryWrite(exitRelease))
                {
                    _pendingOrRunning--;
                    _pendingTerminals.Remove(null);
                }
                else
                {
                    _newestAdmitted = exitRelease;
                }
            }

            _queue.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Waits up to <paramref name="budget"/> for an active or exit-flushed dictation command to settle.
    /// Returns immediately when no session command is running or queued. A command admitted after the
    /// wait began does not extend it.
    /// </summary>
    public async Task<bool> WaitForInFlightOnExitAsync(TimeSpan budget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(budget, TimeSpan.Zero);
        var started = _clock.GetTimestamp();
        if (!await OutstandingWorkFinishedAsync(budget, admittedSoFarOnly: true).ConfigureAwait(false))
        {
            return false;
        }

        // The command just finished may have handed a cancelled take over: it gets what is left of the budget.
        var left = budget - _clock.GetElapsedTime(started);
        return await _executor.FinishCancelledTakesAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero).ConfigureAwait(false);
    }

    /// <summary>Whether a cancelled take the session has let go of is still being written up.</summary>
    public bool IsFinishingCancelledTake => _executor.IsFinishingCancelledTake;

    /// <summary>The person is deleting all their data: a cancelled take still being written up saves nothing.</summary>
    public void StopCancelledTakes() => _executor.StopCancelledTakes();

    /// <summary>
    /// Shutdown: admission closes at once (the finalisation in flight is not cancelled here - that is
    /// the shell's exit policy, made through <see cref="CancelProcessing"/> before this is asked for);
    /// the command running now, every expiry notification and every hold are then given
    /// <paramref name="budget"/> to finish; and only once nothing is using the session does the
    /// executor's teardown run under it, with what is left of the budget. What did not finish is named
    /// in the report, and nothing is torn down beside it. A second call shares the first's completion.
    /// </summary>
    /// <remarks>
    /// CANCELLATION IS NOT QUIESCENCE. A command asked to stop is still running until it says it has
    /// stopped; a hold is still held until it is given back. The old protocol ran the teardown beside a
    /// command that outlived its waits and made every command answer for a session gone from under it;
    /// this one waits, and if the wait is not enough, says so and leaves the command what it holds.
    /// </remarks>
    public Task<ShutdownReport> ShutdownAsync(TimeSpan budget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(budget, TimeSpan.Zero);
        lock (_admission)
        {
            return _shutdown ??= ShutdownCoreAsync(budget);
        }
    }

    private async Task<ShutdownReport> ShutdownCoreAsync(TimeSpan budget)
    {
        var started = _clock.GetTimestamp();
        TimeSpan Remaining()
        {
            var remaining = budget - _clock.GetElapsedTime(started);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        // CLOSED SYNCHRONOUSLY, before the first await: a press that lands after this call was made
        // is refused, whatever the caller does next. The finalisation in flight is NOT cancelled
        // here: whether to wait for a transcription or cut it short is the shell's exit policy, and
        // the shell cancels before it asks for the shutdown when it means to.
        Close();

        var workFinished = await OutstandingWorkFinishedAsync(Remaining()).ConfigureAwait(false);
        var holdsReleased = await HoldsReleasedAsync(Remaining()).ConfigureAwait(false);
        int holds;
        lock (_admission)
        {
            holds = _holds;
        }

        // EACH KIND OF WORK IS READ FOR ITSELF. The command and the notifications are waited for
        // together, but a report that said only "the wait ran out" would hide which of them did; a
        // notification that threw is over, not outstanding - it is reported because the shell's
        // status line faulted, but nothing of it is still running, and the teardown may proceed.
        // A COMMAND IS OUTSTANDING WHILE THE EXECUTOR IS INSIDE IT, not while the consumer loop is
        // still on its way out behind a command that has finished: the loop's exit after the last
        // command is a continuation the budget can end an instant before, and it uses nothing.
        var commandOutstanding = Volatile.Read(ref _running) > 0;
        var expiriesOutstanding = ExpiriesOutstanding();
        var expiryFaulted = Volatile.Read(ref _expiryFaulted);
        if (!workFinished || !holdsReleased)
        {
            return new ShutdownReport(ShutdownOutcome.Unclean, commandOutstanding, expiriesOutstanding, expiryFaulted, holds, Teardown: null);
        }

        // THE SESSION IS TAKEN FOR THE TEARDOWN. With no command and no hold left it is free; if it is
        // not, something this accounting did not see is using it, and the teardown does not run.
        if (!_sessionGate.Wait(0))
        {
            return new ShutdownReport(ShutdownOutcome.Unclean, CommandOutstanding: true, expiriesOutstanding, expiryFaulted, holds, Teardown: null);
        }

        try
        {
            // WHAT IS LEFT, EVEN WHEN THAT IS NOTHING. The teardown given zero still stops and observes
            // its owners - a finished one is reported finished - and waits for none of them.
            var teardown = await _executor.TearDownAsync(Remaining()).ConfigureAwait(false);
            return new ShutdownReport(ShutdownOutcome.Quiescent, CommandOutstanding: false, expiriesOutstanding, expiryFaulted, holds, teardown);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>Whether an expiry notification is still in flight, read for itself rather than inferred from the wait.</summary>
    private bool ExpiriesOutstanding()
    {
        lock (_admission)
        {
            return _expiries.Any(expiry => !expiry.IsCompleted);
        }
    }

    /// <summary>Waits up to the timeout for every hold to be given back; true when none is out.</summary>
    private async Task<bool> HoldsReleasedAsync(TimeSpan timeout)
    {
        TaskCompletionSource waiter;
        lock (_admission)
        {
            if (_holds == 0)
            {
                return true;
            }

            waiter = _noHolds ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        using var delayCancellation = new CancellationTokenSource();
        var delay = Task.Delay(timeout, _clock, delayCancellation.Token);
        var finished = await Task.WhenAny(waiter.Task, delay).ConfigureAwait(false);
        if (ReferenceEquals(finished, waiter.Task))
        {
            await delayCancellation.CancelAsync().ConfigureAwait(false);
            return true;
        }

        return false;
    }

    /// <summary>
    /// How many times the consumer has actually parked on the session gate - counted only once the
    /// asynchronous wait exists, never on the fast path, so a test that reads one here knows a waiter
    /// is registered and not merely about to be.
    /// </summary>
    internal int GateWaitsEntered => Volatile.Read(ref _gateWaitsEntered);

    /// <summary>
    /// Admits the signal synchronously and returns a task that completes once it has run or been refused.
    /// </summary>
    public Task<SessionCommandResult> SubmitAsync(PushToTalkSignal signal) => SubmitAsync(signal, forSession: null, isHandsFree: false);

    /// <summary>
    /// Admits the signal on a recording's behalf: a terminal posted by a loop that was watching that
    /// recording, ignored when it runs if that recording is no longer the one in flight.
    /// </summary>
    public Task<SessionCommandResult> SubmitAsync(PushToTalkSignal signal, DictationSessionId? forSession) =>
        SubmitAsync(signal, forSession, isHandsFree: false);

    public Task<SessionCommandResult> SubmitAsync(
        PushToTalkSignal signal,
        DictationSessionId? forSession,
        bool isHandsFree) =>
        SubmitAsync(
            signal,
            forSession,
            isHandsFree,
            DictationPolishIntent.Configured,
            translationTarget: null);

    public Task<SessionCommandResult> SubmitAsync(
        PushToTalkSignal signal,
        DictationSessionId? forSession,
        bool isHandsFree,
        DictationPolishIntent polishIntent,
        DictationTranslationTarget? translationTarget = null,
        TimeSpan holdDurationOffset = default,
        RecordingStartContext? startContext = null)
    {
        if (signal is PushToTalkSignal.QuickAdd or PushToTalkSignal.PasteLast or PushToTalkSignal.CopyLast)
        {
            throw new ArgumentOutOfRangeException(
                nameof(signal),
                signal,
                "Quick add and the last-dictation shortcuts are not dictation session commands.");
        }

        return Submit(new SessionCommand(signal, startContext) with
        {
            ForSession = forSession,
            IsHandsFree = isHandsFree,
            PolishIntent = polishIntent,
            TranslationTarget = translationTarget,
            HoldDurationOffset = holdDurationOffset,
        });
    }

    /// <summary>
    /// Transitions an active recording immediately when audio capture stalls or stops unexpectedly mid-take.
    /// </summary>
    public Task<SessionCommandResult> NotifyCaptureFaultedAsync(
        DictationSessionId forSession,
        AppError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return Submit(new SessionCommand(
            SessionCommandKind.CaptureFault,
            PushToTalkSignal.Released,
            ForSession: forSession,
            CaptureError: error));
    }

    private Task<SessionCommandResult> Submit(SessionCommand command)
    {
        QueuedCommand queued;
        SessionHolder? refusedBusyHolder = null;
        var refusedBusy = false;
        lock (_admission)
        {
            if (_closed)
            {
                return Task.FromResult(new SessionCommandResult(SessionCommandDisposition.Stopping));
            }

            // A HOLD PROVES THERE IS NO DICTATION TO INTERRUPT: one is granted only when nothing records
            // or waits, and a press while it is held is refused. An interruption queued behind it used to
            // wait out its patience and then report a dictation's recovery as pending - during a healthy
            // file transcription, which runs on across a lock and ends through its own result. Ref: #211.
            if (command.Kind == SessionCommandKind.Interruption && _holds > 0)
            {
                return Task.FromResult(new SessionCommandResult(SessionCommandDisposition.Ignored));
            }

            // WHILE A PASTE WAITS FOR KEYS (#499), Escape ends the wait and is done: nothing is queued. A record
            // press ends it too, and is then refused as busy like any press while a take is in flight.
            if (command.Kind == SessionCommandKind.PushToTalk &&
                command.Signal == PushToTalkSignal.Cancelled &&
                _keyGate?.Stop() == true)
            {
                return Task.FromResult(new SessionCommandResult(SessionCommandDisposition.Applied));
            }

            if (command.IsPress)
            {
                _keyGate?.Stop();
            }

            if (command.Kind == SessionCommandKind.PushToTalk &&
                command.Signal == PushToTalkSignal.Cancelled &&
                _executor.TryCancelProcessingForEscape())
            {
                return _activeQueued?.Completion.Task ??
                    Task.FromResult(new SessionCommandResult(SessionCommandDisposition.Applied));
            }

            var gateReserved = false;
            var startContext = command.StartContext;
            var releaseTarget = command.ReleaseTarget;
            if (IsHandsFreePromotion(command))
            {
                // A modifier recording started immediately at press-down and just completed a
                // double-tap before (or right after) WASAPI finished opening; queue behind the
                // active start without holding the gate so it upgrades cleanly to hands-free, and
                // drop it harmlessly if that start fails.
                command = command with { PromotionOnly = true };
            }
            else if (command.IsPress)
            {
                // The counter covers commands this queue knows about; the gate covers everybody else.
                // Both have to be free for a press, and the gate is taken here, now, so that nothing
                // can slip in between the decision and the start.
                if (_pendingOrRunning > 0 || !_sessionGate.Wait(0))
                {
                    refusedBusy = true;
                    refusedBusyHolder = _holds > 0 ? _heldBy : null;
                }
                else
                {
                    gateReserved = true;
                    // STILL INSIDE THE CALLER'S FRAME. The hook reached the target capture synchronously
                    // before this queue existed; capturing here keeps that true. A capture that throws hands
                    // the gate back first: nothing has been queued yet, so nothing else ever would.
                    try
                    {
                        startContext ??= _captureStartContext?.Invoke();
                        var effectivePolishIntent = command.PolishIntent != DictationPolishIntent.Configured
                            ? command.PolishIntent
                            : startContext?.PolishIntent ?? DictationPolishIntent.Configured;
                        var effectiveTranslationTarget = command.TranslationTarget
                            ?? _captureTranslationTarget?.Invoke(effectivePolishIntent)
                            ?? startContext?.TranslationTarget;
                        if (startContext is not null)
                        {
                            startContext = startContext with
                            {
                                PolishIntent = effectivePolishIntent,
                                TranslationTarget = effectiveTranslationTarget,
                            };
                        }

                        command = command with
                        {
                            PolishIntent = effectivePolishIntent,
                            TranslationTarget = effectiveTranslationTarget,
                        };
                    }
                    catch
                    {
                        _sessionGate.Release();
                        throw;
                    }
                }
            }

            if (!refusedBusy)
            {
                if (!gateReserved && command.IsTerminal && IsDuplicateTerminal(command))
                {
                    return Task.FromResult(new SessionCommandResult(SessionCommandDisposition.Ignored));
                }

                if (!gateReserved && command.IsTerminal)
                {
                    if (((command.Kind == SessionCommandKind.PushToTalk &&
                          command.Signal is PushToTalkSignal.Released or PushToTalkSignal.Cancelled) ||
                         command.Kind is SessionCommandKind.Timeout or SessionCommandKind.CaptureFault) &&
                        releaseTarget is null)
                    {
                        if (_captureReleaseTargetWithOptions is not null)
                        {
                            releaseTarget = _captureReleaseTargetWithOptions(_admittedPressDeliveryOptions);
                        }
                        else if (_captureReleaseTarget is not null)
                        {
                            releaseTarget = _captureReleaseTarget();
                        }
                    }

                    _pendingTerminals.Add(command.TerminalIdentity);
                }

                // A terminal admitted while anything is ahead of it has, by definition, waited in the queue.
                // A press is admitted only when nothing is ahead, so it never has.
                queued = new QueuedCommand(command with { StartContext = startContext, ReleaseTarget = releaseTarget }, gateReserved)
                {
                    WaitedInQueue = _pendingOrRunning > 0,
                };
                if (!_queue.Writer.TryWrite(queued))
                {
                    // The writer is completed only by StopAsync, under this same lock and after _closed is
                    // set, so an unbounded channel cannot refuse here. Loud rather than silent if that
                    // ordering ever changes.
                    if (gateReserved)
                    {
                        _sessionGate.Release();
                    }

                    if (command.IsTerminal)
                    {
                        _pendingTerminals.Remove(command.TerminalIdentity);
                    }

                    throw new InvalidOperationException("The session command queue refused a write while open.");
                }

                _newestAdmitted = queued;

                if (command.IsPress && !command.PromotionOnly)
                {
                    _admittedPressDeliveryOptions = startContext?.DeliveryOptions;
                    _queuedPresses++;
                }

                _pendingOrRunning++;

                if (command.Kind == SessionCommandKind.Interruption)
                {
                    // OWNED WORK, NOT FIRE-AND-FORGET, AND OWNED FROM THE SAME LOCK THAT ADMITTED IT: the
                    // stop's snapshot is taken under this lock after admission has closed, so an expiry
                    // registered here is either in that snapshot or was refused before it existed. The
                    // stop waits for every one it started, so a notification that finishes inside the
                    // shutdown's patience lands before the shell tears down what it touches; one that
                    // does not is reported as an unclean stop.
                    _expiries.RemoveAll(expiry => expiry.IsCompleted);
                    _expiries.Add(ExpireIfLateAsync(queued));
                }

                return queued.Completion.Task;
            }
        }

        CommandBusy?.Invoke(command.Signal, refusedBusyHolder);
        return Task.FromResult(new SessionCommandResult(
            SessionCommandDisposition.Busy,
            BusyHolder: refusedBusyHolder));
    }

    /// <summary>
    /// The five seconds an interruption may wait. If the command has not started by then - whether it
    /// is behind a running command or parked behind a hold - it is marked expired, under the admission
    /// lock, so it either starts or expires, never both, and the executor is told, outside the
    /// session, while whatever is ahead of it carries on. Nothing is told after admission has closed.
    /// </summary>
    private async Task ExpireIfLateAsync(QueuedCommand queued)
    {
        try
        {
            await Task.Delay(InterruptionPatience, _clock, _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutting down: the command is refused when its turn comes, and nothing is reported.
            return;
        }

        lock (_admission)
        {
            if (queued.Started || _closed)
            {
                return;
            }

            queued.Expired = true;
        }

        try
        {
            await _executor.ExpireAsync(queued.Command).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // OBSERVED, NOT LOST. A notification that threw is a fault in the shell's status line, not
            // in the session; it is remembered and reported by the stop as an unclean one.
            Volatile.Write(ref _expiryFaulted, true);
        }
    }

    /// <summary>
    /// Closes admission, refuses everything still waiting, and waits for the running command to finish.
    /// </summary>
    /// <returns>True when the consumer reached quiescence within the timeout.</returns>
    public async Task<bool> StopAsync(TimeSpan timeout)
    {
        Close();

        // THE STOPPING TOKEN CANCELS A WAIT ON THE GATE, NOT THE COMMAND ALREADY RUNNING. A command in
        // flight owns a microphone or a transcription and finishes on its own terms; what must not
        // happen is a consumer parked on the shared gate forever after the shell has moved on.
        await _stopping.CancelAsync().ConfigureAwait(false);
        return await OutstandingWorkFinishedAsync(timeout).ConfigureAwait(false) &&
            !Volatile.Read(ref _expiryFaulted) &&
            Volatile.Read(ref _running) == 0;
    }

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for the consumer and every expiry notification it owns
    /// to complete - faulted or not. THE EXPIRIES ARE JOINED WITH THE CONSUMER: each is either
    /// cancelled by the stopping token or already notifying, and a notification that finishes inside
    /// the wait is reported before anything it touches is torn down. False when the work outlived
    /// the wait; the shutdown then reports what is outstanding and retains everything it would have
    /// disposed. Whether a notification threw is a separate fact, kept in <c>_expiryFaulted</c>.
    /// </summary>
    private async Task<bool> OutstandingWorkFinishedAsync(TimeSpan timeout, bool admittedSoFarOnly = false)
    {
        Task[] expiries;
        Task commands;
        bool noWorkInFlight;
        lock (_admission)
        {
            expiries = [.. _expiries];
            // ONE LOOK, UNDER THE LOCK: what is counted now and which command is newest now. The exit wait
            // has nothing to wait for once every command is counted out; a stop also joins the expiries.
            noWorkInFlight = _pendingOrRunning == 0 &&
                Volatile.Read(ref _running) == 0 &&
                Volatile.Read(ref _inRunAsync) == 0 &&
                (admittedSoFarOnly || expiries.All(e => e.IsCompleted));
            // THE CONSUMER ENDS ONLY ONCE ADMISSION HAS CLOSED, so waiting for it alone never woke on an
            // open queue, and a command's result is published before it is counted out (#680). The newest
            // command admitted by now is enough: one consumer takes them in order.
            commands = admittedSoFarOnly && _newestAdmitted is { } newest
                ? Task.WhenAny(newest.CountedOut.Task, _consumer)
                : _consumer;
        }

        var work = Task.WhenAll([commands, .. expiries]);
        if (work.IsCompleted || noWorkInFlight)
        {
            return true;
        }

        using var delayCancellation = new CancellationTokenSource();
        var delay = Task.Delay(timeout, _clock, delayCancellation.Token);
        var finished = await Task.WhenAny(work, delay).ConfigureAwait(false);
        if (ReferenceEquals(finished, work))
        {
            await delayCancellation.CancelAsync().ConfigureAwait(false);
            return true;
        }

        return false;
    }

    public async ValueTask DisposeAsync()
    {
        _onDispose?.Invoke();
        // THE CANCELLATION SOURCE AND THE GATE OUTLIVE A CONSUMER THAT WOULD NOT STOP, AND THE GATE
        // OUTLIVES A HOLD STILL OUT. Disposing them under a running consumer turns the next token read
        // or gate release into an ObjectDisposedException inside the loop, and disposing the gate under
        // an update check still downloading would throw when that check gave its hold back. A stranded
        // pair is a few bytes, and an unclean stop has already been reported by StopAsync.
        if (await StopAsync(TimeSpan.Zero).ConfigureAwait(false) &&
            !Volatile.Read(ref _expiryFaulted) &&
            Volatile.Read(ref _running) == 0 &&
            Volatile.Read(ref _pendingOrRunning) == 0)
        {
            _stopping.Dispose();
            lock (_admission)
            {
                if (_holds == 0)
                {
                    _gateDisposed = true;
                    _sessionGate.Dispose();
                }
            }
        }
    }

    private async Task ConsumeAsync()
    {
        await Task.Yield();
        var reader = _queue.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out var queued))
            {
                if (!await RunAsync(queued).ConfigureAwait(false))
                {
                    // Cleanup closed admission and retained the unsafe slot. Queued callers still
                    // need an outcome, without running against or releasing that slot.
                    while (reader.TryRead(out var refused))
                    {
                        Undo(refused.Command);
                        refused.Completion.TrySetResult(new SessionCommandResult(
                            SessionCommandDisposition.Stopping,
                            WasQueued: refused.WaitedInQueue));
                    }

                    return;
                }
            }
        }
    }

    private async Task<bool> RunAsync(QueuedCommand queued)
    {
        Interlocked.Increment(ref _inRunAsync);
        var goesOn = false;
        try
        {
            goesOn = await RunCoreAsync(queued).ConfigureAwait(false);
            return goesOn;
        }
        finally
        {
            Interlocked.Decrement(ref _inRunAsync);
            // A command whose cleanup failed keeps its slot: a wait for it then ends with the consumer.
            if (goesOn)
            {
                queued.CountedOut.TrySetResult();
            }
        }
    }

    private async Task<bool> RunCoreAsync(QueuedCommand queued)
    {
        SessionCommandResult result;
        var holdingGate = queued.GateReserved;
        var running = false;
        var published = false;
        try
        {
            var waited = false;
            if (!holdingGate && _stopping.IsCancellationRequested &&
                (queued.Command.Kind == SessionCommandKind.Interruption || queued.AllowAfterClose))
            {
                // AN INTERRUPTION ADMITTED BEFORE THE CLOSURE takes the gate if it is free now - the
                // finalisation it cancelled has just let go of it - and does not park on it: the
                // stopping token that would end a parked wait is already cancelled, and a take behind
                // a hold that outlives the closure is the shutdown's to report, not this command's.
                holdingGate = _sessionGate.Wait(0);
            }
            else if (!holdingGate && !_stopping.IsCancellationRequested)
            {
                if (!_sessionGate.Wait(0))
                {
                    // THE WAITER EXISTS BEFORE IT IS COUNTED. A test that reads the count and then
                    // releases the gate must find a registered waiter, not a consumer about to
                    // probe again and succeed on its own.
                    var pending = _sessionGate.WaitAsync(_stopping.Token);
                    Interlocked.Increment(ref _gateWaitsEntered);
                    await pending.ConfigureAwait(false);
                    waited = true;
                }

                holdingGate = true;
            }

            // COMMITTED UNDER ONE LOCK, WITH THE GATE OWNED: still open, not expired, and only now
            // started. A wait on the gate that ended just before admission closed does not run; an
            // interruption that expired while parked behind a hold does not run; one that starts
            // here can no longer expire.
            // AN INTERRUPTION ADMITTED BEFORE THE CLOSURE STILL RUNS: it may be what ends a live
            // recording and keeps its words, and the shutdown waits for it as for any command.
            // Everything else admitted before the closure is refused at its turn, as it always was.
            bool committed;
            lock (_admission)
            {
                committed = holdingGate &&
                    (!_closed || queued.Command.Kind == SessionCommandKind.Interruption || queued.AllowAfterClose) &&
                    !queued.Expired;
                queued.Started = committed;
            }

            if (committed)
            {
                Interlocked.Increment(ref _running);
                running = true;
                lock (_admission)
                {
                    _activeQueued = queued;
                }

                SessionCommandResult executed;
                try
                {
                    executed = await _executor
                        .ExecuteAsync(queued.Command, _stopping.Token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    lock (_admission)
                    {
                        _activeQueued = null;
                    }
                }

                result = executed with { WasQueued = executed.WasQueued || waited || queued.WaitedInQueue };
                if (_executor.HasRetainedCleanup)
                {
                    _retainedSlotReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    queued.Completion.TrySetResult(result);
                    published = true;
                    if (!await JoinRetainedAsync().ConfigureAwait(false))
                    {
                        return false;
                    }
                }
            }
            else if (queued.Expired)
            {
                result = new SessionCommandResult(SessionCommandDisposition.Ignored, WasQueued: true);
            }
            else
            {
                result = new SessionCommandResult(SessionCommandDisposition.Stopping);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            result = new SessionCommandResult(SessionCommandDisposition.Stopping);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            if (_executor.HasRetainedCleanup)
            {
                _retainedSlotReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
                queued.Completion.TrySetException(exception);
                published = true;
                if (!await JoinRetainedAsync().ConfigureAwait(false))
                {
                    return false;
                }
            }

            if (running)
            {
                Interlocked.Decrement(ref _running);
            }

            if (published)
            {
                NoteRecording(queued.Command, new SessionCommandResult(SessionCommandDisposition.Failed));
            }

            Undo(queued.Command);
            ReleaseGate(ref holdingGate);
            if (!published)
            {
                queued.Completion.TrySetException(exception);
            }
            else
            {
                _retainedSlotReleased?.TrySetResult();
            }

            NotifyIfBecameIdle();
            return true;
        }

        if (!published && _executor.HasRetainedCleanup)
        {
            _retainedSlotReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
            queued.Completion.TrySetResult(result);
            published = true;
            if (!await JoinRetainedAsync().ConfigureAwait(false))
            {
                return false;
            }
        }

        if (running)
        {
            Interlocked.Decrement(ref _running);
        }

        // THE COUNT COMES DOWN BEFORE THE GATE GOES UP. A terminal admitted in the gap between the two
        // would otherwise be marked as having waited behind a press whose work and gate ownership had
        // both already ended, and the journey that reads that mark would certify an overlap that never
        // happened. Undercounting in the other direction only makes that journey say "not proven".
        NoteRecording(queued.Command, published ? new SessionCommandResult(SessionCommandDisposition.Failed) : result);
        Undo(queued.Command);
        ReleaseGate(ref holdingGate);
        if (!published)
        {
            queued.Completion.TrySetResult(result);
        }
        else
        {
            _retainedSlotReleased?.TrySetResult();
        }

        NotifyIfBecameIdle();
        return true;
    }

    /// <summary>Raises <see cref="BecameIdle"/> if nothing is recording, queued or held; also asked when the last write-up ends (#635).</summary>
    public void NotifyIfBecameIdle()
    {
        bool becameIdle;
        lock (_admission)
        {
            becameIdle = !_closed && !_gateDisposed && _holds == 0 && _recording is null && _pendingOrRunning == 0;
        }

        if (becameIdle)
        {
            BecameIdle?.Invoke();
        }
    }

    private async Task<bool> JoinRetainedAsync()
    {
        try
        {
            if (await _executor.JoinRetainedCleanupAsync().ConfigureAwait(false))
            {
                return true;
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // Observed cleanup fault; keep the original gate/counters, and stop consuming commands.
        }

        Close();
        return false;
    }

    private void ReleaseGate(ref bool holdingGate)
    {
        if (holdingGate)
        {
            holdingGate = false;
            _sessionGate.Release();
        }
    }

    private void Undo(SessionCommand command)
    {
        lock (_admission)
        {
            _pendingOrRunning--;
            if (command.IsPress && !command.PromotionOnly)
            {
                _admittedPressDeliveryOptions = null;
                if (_queuedPresses > 0)
                {
                    _queuedPresses--;
                }
            }

            if (command.IsTerminal)
            {
                _pendingTerminals.Remove(command.TerminalIdentity);
            }
        }
    }

    /// <summary>
    /// Whether a terminal is already waiting to end the same recording. A key's or a timeout's terminal
    /// is for whatever is in flight and stands in for any; one a loop posted for a named recording
    /// stands in for that recording only - for a key's terminal when that recording is the one in
    /// flight, never when it has ended. A release posted late for a take that is over must not swallow
    /// the key that ends the take after it.
    /// </summary>
    private bool IsDuplicateTerminal(SessionCommand command) =>
        _pendingTerminals.Contains(null) ||
        (command.TerminalIdentity is { } named
            ? _pendingTerminals.Contains(named)
            : _recording is { } recording && _pendingTerminals.Contains(recording));

    private bool IsHandsFreePromotion(SessionCommand command) =>
        command.Kind == SessionCommandKind.PushToTalk &&
        command.Signal == PushToTalkSignal.Pressed &&
        command.IsHandsFree &&
        _holds == 0 &&
        _pendingTerminals.Count == 0 &&
        ((_recording is not null && !_recordingIsHandsFree) ||
         _activeQueued is { Command: { IsPress: true, IsHandsFree: false } });

    /// <summary>What a command's result says about the recording in flight, kept for the terminal coalescing above.</summary>
    private void NoteRecording(SessionCommand command, SessionCommandResult result)
    {
        lock (_admission)
        {
            if (command.IsPress || command.PromotionOnly)
            {
                if (result.Disposition == SessionCommandDisposition.Applied && result.Session is { } session)
                {
                    _recording = session.Id;
                    _recordingIsHandsFree = command.PromotionOnly || command.IsHandsFree;
                }
            }
            else if (!command.PromotionOnly &&
                result.Disposition is SessionCommandDisposition.Applied or SessionCommandDisposition.Failed)
            {
                // A terminal or an interruption that ran ended the take, one way or another; one that
                // was ignored - for a recording that had already ended - says nothing about this one.
                _recording = null;
                _recordingIsHandsFree = false;
                _admittedPressDeliveryOptions = null;
            }
        }
    }

    /// <summary>The session, held by something that is not a dictation; disposing gives it back.</summary>
    private sealed class Hold(DictationSessionCoordinator owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseHold();
            }
        }
    }

    private sealed class QueuedCommand(SessionCommand command, bool gateReserved)
    {
        public SessionCommand Command { get; } = command;

        /// <summary>A press reserved the gate at admission; the consumer inherits it rather than waiting again.</summary>
        public bool GateReserved { get; } = gateReserved;

        /// <summary>A terminal admitted behind another command: it waited in the queue, not only on the gate.</summary>
        public bool WaitedInQueue { get; init; }

        /// <summary>An exit-preservation release enqueued atomically while closing admission.</summary>
        public bool AllowAfterClose { get; init; }

        /// <summary>Set under the admission lock when the consumer takes the command up.</summary>
        public bool Started { get; set; }

        /// <summary>Set under the admission lock when an interruption waited too long; it will not run.</summary>
        public bool Expired { get; set; }

        public TaskCompletionSource<SessionCommandResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes once the consumer has finished with it and it is no longer counted; never for a retained slot.</summary>
        public TaskCompletionSource CountedOut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
