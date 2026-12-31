using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace EnviousWispr.Services.Input;

public sealed class WindowsPushToTalkHook : IGlobalPushToTalk
{
    private const int WhKeyboardLowLevel = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSystemKeyDown = 0x0104;
    private const int WmSystemKeyUp = 0x0105;
    private const uint WmQuit = 0x0012;
    private const uint WmReinstallHook = 0x8001;
    private const uint PmNoRemove = 0x0000;
    private const int ErrorHotkeyAlreadyRegistered = 1409;
    private const uint VirtualKeyShift = 0x10;
    private const uint VirtualKeyControl = 0x11;
    private const uint VirtualKeyAlt = 0x12;
    private const uint VirtualKeyLeftWindows = 0x5B;
    private const uint VirtualKeyRightWindows = 0x5C;
    private const uint ModifierNoRepeat = 0x4000;
    private const int MaxProcessNameCacheEntries = 256;

    private static int _probeId = 0x5100;
    private static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SlowCallbackThreshold = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ProcessNameCacheTtl = TimeSpan.FromSeconds(10);

    private readonly LowLevelKeyboardProcedure _procedure;
    private readonly HotkeyEdgeTracker _edgeTracker;
    private readonly HeldModifierKeys _heldModifiers = new();
    private readonly Channel<PushToTalkSignalEvent> _signals = Channel.CreateUnbounded<PushToTalkSignalEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _dispatchTask;
    private readonly Lock _timerGate = new();
    private readonly Lock _hookLifecycleGate = new();
    private readonly nint _hookModule;
    private readonly ConcurrentDictionary<(nint Window, uint ProcessId), (string? ProcessName, long ExpiresAtTicks)> _processNameCache = new();
    private volatile nint _hook;
    private Thread? _hookThread;
    private uint _hookThreadId;
    // Fully qualified: this project also sees System.Windows.Forms.Timer, and a Forms timer
    // needs a message pump, which the timer thread does not have.
    private readonly System.Threading.Timer _gestureTimer;
    private readonly System.Threading.Timer _watchdogTimer;
    private bool _timerRunning;
    private volatile bool _disposed;
    private int _disposedFlag;
    private volatile bool _reinstallRequested;
    private TargetWindowId? _pasteLastPressedWindow;
    private volatile bool _recordTranslateEligible;

    /// <summary>Set only while a recording shortcut uses a mouse side button.</summary>
    private IDisposable? _sideButtons;

    /// <summary>How often a pending gesture or held-key reconciliation check runs.</summary>
    /// <remarks>
    /// Comfortably finer than the shortest deadline it has to catch, so the worst case adds a few
    /// tens of milliseconds to a gesture that already waits two hundred, and recovers any orphaned
    /// physical key whose WM_KEYUP was swallowed by UAC/UIPI/lock within 40 ms.
    /// </remarks>
    private static readonly TimeSpan GestureTickInterval = TimeSpan.FromMilliseconds(15);

    private void PumpGesture()
    {
        lock (_timerGate)
        {
            if (_disposed || _hook == 0)
            {
                return;
            }
        }

        // Reconcile held modifiers and ordinary keys against GetAsyncKeyState first so orphaned keys
        // (e.g. released on an elevated UAC window or secure desktop) are cleanly released before ticking.
        var missingModifiers = _heldModifiers.Reconcile(IsPressed, out var gestureModifiers);
        if (missingModifiers.Count > 0)
        {
            var activeModifiers = ReadActiveModifiers();
            foreach (var missingKey in missingModifiers)
            {
                EmitDecision(_edgeTracker.Process(missingKey, isKeyDown: false, activeModifiers, gestureModifiers));
            }
        }

        _edgeTracker.ReconcileHeldKeys(IsPressed);

        if (_edgeTracker.TickDecision() is { } tickDecision)
        {
            EmitDecision(tickDecision);
        }

        UpdateGestureTimer();
    }

    private void EmitDecision(HotkeyEdgeDecision decision)
    {
        if (decision.ArmPasteLastTarget)
        {
            _pasteLastPressedWindow = CaptureForegroundWindowIdLightweight();
        }

        if (decision.Signal is { } signal)
        {
            TargetWindowId? targetWindow = null;
            if (signal == PushToTalkSignal.PasteLast)
            {
                targetWindow = _pasteLastPressedWindow;
                _pasteLastPressedWindow = null;
            }

            _signals.Writer.TryWrite(
                new PushToTalkSignalEvent(
                    signal,
                    decision.IsHandsFree,
                    targetWindow,
                    decision.RecordRole,
                    decision.HoldDurationOffset));
        }

        if (decision.MaskMenuKey)
        {
            MenuKeyMask.Send();
        }
    }

    private static TargetWindowId? CaptureForegroundWindowIdLightweight()
    {
        var handle = GetForegroundWindow();
        if (handle == 0)
        {
            return null;
        }

        _ = GetWindowThreadProcessId(handle, out var processId);
        return new TargetWindowId(handle, processId);
    }

    private void UpdateGestureTimer()
    {
        var shouldRun = _edgeTracker.NextDeadline is not null ||
            _edgeTracker.HasHeldState ||
            _heldModifiers.HasAny;

        lock (_timerGate)
        {
            if (_disposed)
            {
                return;
            }

            if (shouldRun && !_timerRunning)
            {
                _timerRunning = true;
                _gestureTimer.Change(GestureTickInterval, GestureTickInterval);
            }
            else if (!shouldRun && _timerRunning)
            {
                _timerRunning = false;
                _gestureTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private WindowsPushToTalkHook(
        HotkeyGesture gesture,
        DictationRecordingMode recordingMode,
        uint virtualKey,
        OptionalShortcut cancel,
        OptionalShortcut quickAdd,
        OptionalShortcut pasteLast,
        OptionalShortcut copyLast,
        OptionalShortcut recordUnpolished,
        OptionalShortcut recordTranslate,
        bool recordTranslateEligible)
    {
        Gesture = gesture;
        PasteLastGesture = pasteLast.Gesture;
        PasteLastState = pasteLast.State;
        CopyLastGesture = copyLast.Gesture;
        CopyLastState = copyLast.State;
        RecordUnpolishedGesture = recordUnpolished.Gesture;
        RecordUnpolishedState = recordUnpolished.State;
        RecordTranslateGesture = recordTranslate.Gesture;
        RecordTranslateState = recordTranslate.State;
        _recordTranslateEligible = recordTranslateEligible;
        CancelGesture = cancel.Gesture!.Value;
        CancelState = cancel.State;
        QuickAddGesture = quickAdd.Gesture!.Value;
        QuickAddState = quickAdd.State;
        RecordingMode = recordingMode;
        _edgeTracker = new HotkeyEdgeTracker(
            new HotkeyBinding(virtualKey, gesture.Modifiers),
            cancel.Binding!.Value,
            quickAdd.Binding!.Value,
            recordingMode,
            KeyboardLayoutTyping.TypesInForegroundLayout,
            pasteLast.Binding,
            copyLast.Binding,
            recordUnpolished.Binding,
            recordTranslate.Binding,
            recordTranslateEligible);
        _procedure = HookCallback;
        _hookModule = GetModuleHandle(moduleName: null);
        _dispatchTask = Task.Run(DispatchAsync);
        _gestureTimer = new System.Threading.Timer(
            _ => PumpGesture(),
            state: null,
            dueTime: Timeout.InfiniteTimeSpan,
            period: Timeout.InfiniteTimeSpan);
        _watchdogTimer = new System.Threading.Timer(
            _ => CheckWatchdog(),
            state: null,
            dueTime: Timeout.InfiniteTimeSpan,
            period: Timeout.InfiniteTimeSpan);

        // Install WH_KEYBOARD_LL on a dedicated high-priority Win32 message-pump thread so UI-thread
        // freezes never stall hook delivery past Windows LowLevelHooksTimeout and cause silent eviction.
        if (!TryStartHookThread(out var hookError))
        {
            _disposed = true;
            Interlocked.Exchange(ref _disposedFlag, 1);
            _gestureTimer.Dispose();
            _watchdogTimer.Dispose();
            _signals.Writer.TryComplete();
            try
            {
                _dispatchTask.GetAwaiter().GetResult();
            }
            catch
            {
                // Ignore dispatch shutdown errors on aborted constructor.
            }

            throw new Win32Exception(hookError, "Global keyboard hook unavailable.");
        }

        // A HOLD COMPLETES ON TIME, NOT ON A KEYSTROKE. Without something looking at the clock, a
        // modifier binding waits for a threshold that never elapses and can never start a recording
        // at all - a whole feature that builds, tests green at the policy level, and does nothing.
        //
        // Armed only when a modifier binding is in use, so an ordinary key runs no timer and the
        // common path keeps exactly the cost it has today.
        var startTimer = _edgeTracker.NextDeadline is not null || _edgeTracker.UsesAnyGestureTimer;
        lock (_timerGate)
        {
            if (!_disposed && startTimer)
            {
                _timerRunning = true;
                _gestureTimer.Change(GestureTickInterval, GestureTickInterval);
            }
        }

        _watchdogTimer.Change(WatchdogInterval, WatchdogInterval);
    }

    public event EventHandler<PushToTalkSignalEvent>? Signalled;

    public HotkeyGesture Gesture { get; }

    public HotkeyGesture CancelGesture { get; }

    /// <summary>Unavailable when another program holds the cancel key: it is left to that program.</summary>
    public LastDictationShortcutState CancelState { get; }

    public HotkeyGesture QuickAddGesture { get; }

    public LastDictationShortcutState QuickAddState { get; }

    /// <summary>Paste Last Dictation's shortcut, when it is listening.</summary>
    public HotkeyGesture? PasteLastGesture { get; }

    public LastDictationShortcutState PasteLastState { get; }

    /// <summary>Copy Last Dictation's shortcut, when it is listening.</summary>
    public HotkeyGesture? CopyLastGesture { get; }

    public LastDictationShortcutState CopyLastState { get; }

    /// <summary>Record without AI Polish shortcut, when configured and listening.</summary>
    public HotkeyGesture? RecordUnpolishedGesture { get; }

    public LastDictationShortcutState RecordUnpolishedState { get; private set; }

    /// <summary>Record and translate shortcut, when configured and listening when eligible.</summary>
    public HotkeyGesture? RecordTranslateGesture { get; }

    public LastDictationShortcutState RecordTranslateState { get; private set; }

    public bool IsRecordTranslateEligible => _recordTranslateEligible;

    public void SetRecordTranslateEligible(bool eligible)
    {
        _recordTranslateEligible = eligible;
        _edgeTracker.SetRecordTranslateEligible(eligible);
    }

    public DictationRecordingMode RecordingMode { get; }

    public bool IsInstalled => _hook != 0;

    public static bool TryCreate(
        string configuredGesture,
        out WindowsPushToTalkHook? hook,
        out AppError? error) => TryCreate(
            configuredGesture,
            DictationRecordingMode.PushToTalk,
            "Escape",
            "Ctrl+Alt+W",
            out hook,
            out error);

    public static bool TryCreate(
        string configuredGesture,
        DictationRecordingMode recordingMode,
        string configuredCancelGesture,
        string configuredQuickAddGesture,
        out WindowsPushToTalkHook? hook,
        out AppError? error) =>
        TryCreate(
            configuredGesture,
            recordingMode,
            configuredCancelGesture,
            configuredQuickAddGesture,
            configuredPasteLastGesture: string.Empty,
            configuredCopyLastGesture: string.Empty,
            out hook,
            out error);

    /// <remarks>
    /// THE LAST-DICTATION SHORTCUTS CAN NEVER COST THE RECORDING KEY. A required key that fails still fails the whole
    /// hook, as before; an optional one that does not parse, clashes with another of the app's shortcuts, or is held
    /// by another application is switched off on its own and says why in its state, and everything else listens.
    /// Ref: #206.
    /// </remarks>
    public static bool TryCreate(
        string configuredGesture,
        DictationRecordingMode recordingMode,
        string configuredCancelGesture,
        string configuredQuickAddGesture,
        string configuredPasteLastGesture,
        string configuredCopyLastGesture,
        out WindowsPushToTalkHook? hook,
        out AppError? error) =>
        TryCreate(
            configuredGesture,
            recordingMode,
            configuredCancelGesture,
            configuredQuickAddGesture,
            configuredPasteLastGesture,
            configuredCopyLastGesture,
            configuredRecordUnpolishedGesture: string.Empty,
            configuredRecordTranslateGesture: string.Empty,
            recordTranslateEligible: false,
            out hook,
            out error);

    public static bool TryCreate(
        string configuredGesture,
        DictationRecordingMode recordingMode,
        string configuredCancelGesture,
        string configuredQuickAddGesture,
        string configuredPasteLastGesture,
        string configuredCopyLastGesture,
        string configuredRecordUnpolishedGesture,
        string configuredRecordTranslateGesture,
        bool recordTranslateEligible,
        out WindowsPushToTalkHook? hook,
        out AppError? error)
    {
        hook = null;
        var parsed = HotkeyGestureParser.Parse(configuredGesture);
        var parsedCancel = HotkeyGestureParser.Parse(configuredCancelGesture);
        var parsedQuickAdd = HotkeyGestureParser.Parse(configuredQuickAddGesture);
        if (!parsed.Succeeded || parsed.Gesture is null ||
            !parsedCancel.Succeeded || parsedCancel.Gesture is null ||
            !parsedQuickAdd.Succeeded || parsedQuickAdd.Gesture is null ||
            HotkeyGestureParser.IsMouseButton(parsedCancel.Gesture.Value.Key) ||
            HotkeyGestureParser.IsMouseButton(parsedQuickAdd.Gesture.Value.Key) ||
            !Enum.IsDefined(recordingMode) ||
            parsed.Gesture.Value == parsedCancel.Gesture.Value ||
            parsed.Gesture.Value == parsedQuickAdd.Gesture.Value ||
            parsedCancel.Gesture.Value == parsedQuickAdd.Gesture.Value)
        {
            error = parsed.Error;
            return false;
        }

        var gesture = parsed.Gesture.Value;
        var cancelGesture = parsedCancel.Gesture.Value;
        var quickAddGesture = parsedQuickAdd.Gesture.Value;
        if (!TryMapRecordKey(gesture, out var virtualKey) ||
            !WindowsVirtualKeyMap.TryMap(cancelGesture.Key, out var cancelVirtualKey) ||
            !WindowsVirtualKeyMap.TryMap(quickAddGesture.Key, out var quickAddVirtualKey))
        {
            error = new AppError(
                AppErrorCode.HotkeyInvalid,
                AppErrorStage.HotkeyConfiguration,
                CanRetry: false);
            return false;
        }

        var conflict = ProbeRecordKey(gesture, virtualKey, ProbeConflict);
        if (conflict is not null)
        {
            error = conflict;
            return false;
        }

        var cancel = ResolveSideKey(cancelGesture, cancelVirtualKey, ProbeConflict);
        var quickAdd = ResolveSideKey(quickAddGesture, quickAddVirtualKey, ProbeConflict);
        var taken = new List<HotkeyGesture> { gesture, cancelGesture, quickAddGesture };
        var pasteLast = ResolveOptional(configuredPasteLastGesture, taken);
        if (pasteLast.Gesture is { } pasteGesture)
        {
            taken.Add(pasteGesture);
        }

        var copyLast = ResolveOptional(configuredCopyLastGesture, taken);
        if (copyLast.Gesture is { } copyGesture)
        {
            taken.Add(copyGesture);
        }

        var recordUnpolished = ResolveOptionalRecord(configuredRecordUnpolishedGesture, taken);
        if (recordUnpolished.Gesture is { } unpolishedGesture)
        {
            taken.Add(unpolishedGesture);
        }

        var recordTranslate = ResolveOptionalRecord(configuredRecordTranslateGesture, taken);

        try
        {
            hook = new WindowsPushToTalkHook(
                gesture,
                recordingMode,
                virtualKey,
                cancel,
                quickAdd,
                pasteLast,
                copyLast,
                recordUnpolished,
                recordTranslate,
                recordTranslateEligible);
            if (!hook.TryListenForSideButtons(virtualKey, recordUnpolished, recordTranslate))
            {
                hook.DisposeAsync().AsTask().GetAwaiter().GetResult();
                hook = null;
                error = new AppError(
                    AppErrorCode.HotkeyUnavailable,
                    AppErrorStage.HotkeyHook,
                    CanRetry: true);
                return false;
            }

            error = null;
            return true;
        }
        catch (Win32Exception)
        {
            error = new AppError(
                AppErrorCode.HotkeyUnavailable,
                AppErrorStage.HotkeyHook,
                CanRetry: true);
            return false;
        }
    }

    /// <summary>
    /// Asks for the mouse's side buttons when a recording shortcut uses one. False only when the main shortcut needs
    /// them and Windows refuses the mouse hook; an optional one is switched off and says so in its state.
    /// </summary>
    private bool TryListenForSideButtons(uint virtualKey, OptionalShortcut recordUnpolished, OptionalShortcut recordTranslate)
    {
        var unpolished = recordUnpolished.Binding?.VirtualKey ?? 0;
        var translate = recordTranslate.Binding?.VirtualKey ?? 0;
        var (needed, listener) = ListenForSideButtons(
            static () => WindowsSideButtonHook.Shared,
            OnSideButton,
            [virtualKey, unpolished, translate]);
        _sideButtons = listener;
        if (!needed || listener is not null)
        {
            return true;
        }

        if (HotkeyEdgeTracker.IsSideButton(unpolished))
        {
            RecordUnpolishedState = LastDictationShortcutState.Unavailable;
        }

        if (HotkeyEdgeTracker.IsSideButton(translate))
        {
            RecordTranslateState = LastDictationShortcutState.Unavailable;
        }

        return !HotkeyEdgeTracker.IsSideButton(virtualKey);
    }

    /// <summary>
    /// Listens to the mouse only when a recording shortcut uses a side button: <paramref name="owner"/> is not even
    /// asked for otherwise, so a shortcut made of keys never puts a hook on the pointer.
    /// </summary>
    internal static (bool Needed, IDisposable? Listener) ListenForSideButtons(
        Func<WindowsSideButtonHook> owner,
        Func<uint, bool, bool> onSideButton,
        IReadOnlyList<uint> recordKeys) =>
        recordKeys.Any(HotkeyEdgeTracker.IsSideButton)
            ? (true, owner().Listen(SideButtonPriority.Recording, onSideButton))
            : (false, null);

    private bool OnSideButton(uint button, bool isDown)
    {
        if (_disposed)
        {
            return false;
        }

        var decision = _edgeTracker.ProcessSideButton(
            button,
            isDown,
            ReadActiveModifiers(),
            _heldModifiers.Current(IsPressed));
        EmitDecision(decision);
        UpdateGestureTimer();
        return decision.Consume;
    }

    /// <summary>
    /// Ensures the low-level keyboard hook is alive on its dedicated Win32 pump thread, reinstalling it
    /// if missing or stale (for example after Windows resume, session unlock, or hook eviction).
    /// </summary>
    public bool ReinstallIfNeeded(bool force = true)
    {
        if (_disposed)
        {
            return false;
        }

        // A forced call follows a resume or an unlock. The keyboard's own watchdog asks without force.
        if (force && _sideButtons is not null)
        {
            WindowsSideButtonHook.Shared.Reinstall();
        }

        lock (_hookLifecycleGate)
        {
            if (_disposed)
            {
                return false;
            }

            if (!force && _hook != 0 && !_reinstallRequested && _hookThread is { IsAlive: true })
            {
                return true;
            }

            if (_hookThread is { IsAlive: true } && _hookThreadId != 0)
            {
                _reinstallRequested = false;
                return PostThreadMessage(_hookThreadId, WmReinstallHook, 0, 0);
            }

            var restarted = TryStartHookThread(out _);
            if (restarted)
            {
                _reinstallRequested = false;
            }

            return restarted;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
        {
            return;
        }

        // Stop the clock BEFORE closing the channel. A tick that lands after the writer completes
        // would try to write to a closed channel, which is a fault raised on a timer thread nobody
        // is watching - the kind that shows up as a mysterious process exit rather than an error.
        lock (_timerGate)
        {
            _disposed = true;
            _timerRunning = false;
        }

        // A button still down stays taken: the side-button owner keeps its release after this shortcut is gone.
        _sideButtons?.Dispose();
        _sideButtons = null;

        await _watchdogTimer.DisposeAsync().ConfigureAwait(false);
        await _gestureTimer.DisposeAsync().ConfigureAwait(false);

        Thread? hookThread;
        uint hookThreadId;
        lock (_hookLifecycleGate)
        {
            hookThread = _hookThread;
            hookThreadId = _hookThreadId;
            _hookThread = null;
            _hookThreadId = 0;
        }

        if (hookThreadId != 0)
        {
            PostThreadMessage(hookThreadId, WmQuit, 0, 0);
        }

        if (hookThread is { IsAlive: true })
        {
            hookThread.Join(TimeSpan.FromSeconds(2));
        }

        var remainingHook = Interlocked.Exchange(ref _hook, 0);
        if (remainingHook != 0)
        {
            UnhookWindowsHookEx(remainingHook);
        }

        _signals.Writer.TryComplete();
        await _dispatchTask.ConfigureAwait(false);
    }

    private bool TryStartHookThread(out int win32Error)
    {
        using var startup = new HookThreadStartup();
        var thread = new Thread(RunHookThread)
        {
            IsBackground = true,
            Priority = ThreadPriority.Highest,
            Name = "EnviousWispr.PushToTalkHook",
        };
        thread.Start(startup);
        startup.Ready.Wait();
        win32Error = startup.Error;
        if (startup.Hook == 0)
        {
            return false;
        }

        _hookThread = thread;
        _hookThreadId = startup.ThreadId;
        return true;
    }

    private void RunHookThread(object? state)
    {
        var startup = (HookThreadStartup)state!;
        // Force creation of this thread's Win32 message queue before signaling readiness so
        // PostThreadMessage(WM_REINSTALL / WM_QUIT) succeeds immediately after constructor returns.
        _ = PeekMessage(out _, 0, 0, 0, PmNoRemove);

        var installed = SetWindowsHookEx(
            WhKeyboardLowLevel,
            _procedure,
            _hookModule,
            threadId: 0);
        if (installed == 0)
        {
            startup.Error = Marshal.GetLastWin32Error();
            startup.Hook = 0;
            startup.Ready.Set();
            return;
        }

        _hook = installed;
        startup.Hook = installed;
        startup.ThreadId = GetCurrentThreadId();
        startup.Ready.Set();

        try
        {
            while (!_disposed && GetMessage(out var msg, 0, 0, 0) > 0)
            {
                if (msg.Message == WmReinstallHook)
                {
                    ReinstallOnHookThread();
                    continue;
                }

                _ = TranslateMessage(ref msg);
                _ = DispatchMessage(ref msg);
            }
        }
        finally
        {
            var current = Interlocked.Exchange(ref _hook, 0);
            if (current != 0)
            {
                UnhookWindowsHookEx(current);
            }
        }
    }

    private void ReinstallOnHookThread()
    {
        if (_disposed)
        {
            return;
        }

        var existing = Interlocked.Exchange(ref _hook, 0);
        var replacement = SetWindowsHookEx(
            WhKeyboardLowLevel,
            _procedure,
            _hookModule,
            threadId: 0);
        if (replacement != 0)
        {
            _hook = replacement;
            if (existing != 0)
            {
                UnhookWindowsHookEx(existing);
            }
        }
        else if (existing != 0)
        {
            _hook = existing;
        }
    }

    private void CheckWatchdog()
    {
        if (_disposed)
        {
            return;
        }

        var needsRecover = _hook == 0 || _hookThread is not { IsAlive: true };
        var wantsRefresh = _reinstallRequested && !_heldModifiers.HasAny && !_edgeTracker.HasHeldState;
        if (!needsRecover && !wantsRefresh)
        {
            return;
        }

        // Without force: a keyboard recovery leaves the mouse hook alone. Both conditions above still reinstall.
        ReinstallIfNeeded(force: false);
    }

    public void SetRecordingActive(bool active) => _edgeTracker.SetRecordingActive(active);

    /// <summary>
    /// Taken as a press is handed on: what to call if the app refuses it. See <see cref="HotkeyEdgeTracker.RefusePress"/>.
    /// </summary>
    public Action CapturePressRefusal()
    {
        var press = _edgeTracker.PressNumber;
        return () => _edgeTracker.RefusePress(press);
    }

    /// <summary>Whether Windows still refuses this saved key: asked before a retry, so a working hook is left alone.</summary>
    public static bool IsStillTaken(string configuredGesture) =>
        HotkeyGestureParser.Parse(configuredGesture).Gesture is { } gesture &&
        WindowsVirtualKeyMap.TryMap(gesture.Key, out var virtualKey) &&
        ProbeRecordKey(gesture, virtualKey, ProbeConflict) is not null;

    public void SetCancelArmed(bool armed) => _edgeTracker.SetCancelArmed(armed);

    public void SetPasteWaitArmed(bool armed) => _edgeTracker.SetPasteWaitArmed(armed);

    public void SetCapturingKeybind(bool capturing) => _edgeTracker.SetCapturingKeybind(capturing);

    /// <summary>Clears held key and modifier tracking state (for suspend/lock/unlock/capture).</summary>
    public void ResetHeldKeys(bool preserveActiveRecording = false)
    {
        if (!preserveActiveRecording)
        {
            _heldModifiers.Clear();
        }

        _pasteLastPressedWindow = null;
        _edgeTracker.ResetHeldKeys(preserveActiveRecording);
        UpdateGestureTimer();
    }

    private nint HookCallback(int code, nint message, nint data)
    {
        var startedTicks = Stopwatch.GetTimestamp();
        if (code >= 0 && IsKeyboardEdge(message))
        {
            var keyboard = Marshal.PtrToStructure<LowLevelKeyboardData>(data);

            // OUR OWN KEYSTROKES, COMING BACK THROUGH - the mask, the clipboard route's Ctrl+V and Ctrl+C: handed on
            // untouched, never offered to a binding. A person's key and another program's synthetic key carry no tag.
            if (keyboard.ExtraInfo == MenuKeyMask.Tag)
            {
                return CallNextHookEx(_hook, code, message, data);
            }

            // TWO READINGS, EACH WHERE IT IS RIGHT. A modifier-set gesture (Ctrl+Win) needs this hook's own event edges:
            // the keyboard state lags the key moving now, and the shell echoes a Control press when Win is let go, so
            // the state made a hold see nothing and one tap count as two (HeldModifierKeys). Keyed shortcuts keep the
            // keyboard state - it lags only for the key moving now, which for them is the ordinary key, and it still
            // counts a modifier held since before this hook was installed. Ref: #66.
            var isKeyDown = IsKeyDown(message);

            // FROM IN HERE, unlike the other masks: what is sent now reaches the app ahead of the release this callback
            // holds, so it always arrives while Ctrl is down. After a paste new Outlook opens a menu on a Ctrl press,
            // and that menu takes the next Ctrl+V; another key closes it, but only with Ctrl held. Sent from another
            // thread on the press, the mask could arrive before Ctrl and close nothing. Ref: #825.
            if (_edgeTracker.EndsLoneControlPress(keyboard.VirtualKey, isKeyDown))
            {
                _ = MenuKeyMask.SendNow();
            }

            var gestureModifiers = _heldModifiers.Observe(keyboard.VirtualKey, isKeyDown, IsPressed);
            var decision = _edgeTracker.Process(
                keyboard.VirtualKey,
                isKeyDown,
                ReadActiveModifiers(),
                gestureModifiers);
            EmitDecision(decision);
            UpdateGestureTimer();

            if (Stopwatch.GetElapsedTime(startedTicks) >= SlowCallbackThreshold)
            {
                _reinstallRequested = true;
            }

            if (decision.Consume)
            {
                return 1;
            }
        }

        return CallNextHookEx(_hook, code, message, data);
    }

    private async Task DispatchAsync()
    {
        await foreach (var signalEvent in _signals.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                var enriched = signalEvent;
                if (signalEvent.TargetWindow is { IsValid: true, ProcessName: null } rawTarget &&
                    ResolveCachedProcessName(rawTarget.Value, rawTarget.ProcessId) is { } processName)
                {
                    enriched = signalEvent with
                    {
                        TargetWindow = rawTarget with { ProcessName = processName },
                    };
                }

                Signalled?.Invoke(this, enriched);
            }
            catch
            {
                // Subscribers cannot be allowed to tear down the native hook dispatch loop.
            }
        }
    }

    private string? ResolveCachedProcessName(nint windowHandle, uint processId)
    {
        if (windowHandle == 0 || processId == 0)
        {
            return null;
        }

        var nowTicks = Stopwatch.GetTimestamp();
        var key = (windowHandle, processId);
        if (_processNameCache.TryGetValue(key, out var cached) && nowTicks <= cached.ExpiresAtTicks)
        {
            return cached.ProcessName;
        }

        if (_processNameCache.Count >= MaxProcessNameCacheEntries)
        {
            _processNameCache.Clear();
        }

        var resolved = WindowsWindowIdentity.TryGetProcessName(processId);
        var expiresAt = nowTicks + (long)(ProcessNameCacheTtl.TotalSeconds * Stopwatch.Frequency);
        _processNameCache[key] = (resolved, expiresAt);
        return resolved;
    }

    private sealed class HookThreadStartup : IDisposable
    {
        public ManualResetEventSlim Ready { get; } = new(false);
        public nint Hook { get; set; }
        public uint ThreadId { get; set; }
        public int Error { get; set; }
        public void Dispose() => Ready.Dispose();
    }

    /// <summary>An optional shortcut as resolved: its state, and the gesture and binding when it is listening.</summary>
    internal readonly record struct OptionalShortcut(
        LastDictationShortcutState State,
        HotkeyGesture? Gesture = null,
        HotkeyBinding? Binding = null);

    /// <summary>
    /// The cancel and add-a-word keys. One another program holds is left out rather than failing the whole hook: its
    /// binding is key 0, which the keyboard never sends, so the other program keeps the key.
    /// </summary>
    internal static OptionalShortcut ResolveSideKey(
        HotkeyGesture gesture,
        uint virtualKey,
        Func<HotkeyGesture, uint, AppError?> probe) =>
        probe(gesture, virtualKey) is null
            ? new(LastDictationShortcutState.Bound, gesture, new HotkeyBinding(virtualKey, gesture.Modifiers))
            : new(LastDictationShortcutState.Unavailable, gesture, new HotkeyBinding(0, HotkeyModifiers.None));

    /// <summary>
    /// A last-dictation shortcut needs an ordinary key: a modifier-only gesture has no key-down of its own to fire on,
    /// and a lone modifier is a recording gesture's shape.
    /// </summary>
    internal static OptionalShortcut ResolveOptional(string? configured, IReadOnlyCollection<HotkeyGesture> taken)
    {
        var parsed = HotkeyGestureParser.ParseOneShot(configured);
        if (parsed.Succeeded && parsed.Gesture is null)
        {
            return new OptionalShortcut(LastDictationShortcutState.Unset);
        }

        if (parsed.Gesture is not { } gesture ||
            string.IsNullOrEmpty(gesture.Key) ||
            !WindowsVirtualKeyMap.TryMap(gesture.Key, out var virtualKey) ||
            HotkeyEdgeTracker.IsModifierKey(virtualKey))
        {
            return new OptionalShortcut(LastDictationShortcutState.Invalid);
        }

        if (taken.Contains(gesture))
        {
            return new OptionalShortcut(LastDictationShortcutState.Clashes);
        }

        if (ProbeConflict(gesture, virtualKey) is not null)
        {
            return new OptionalShortcut(LastDictationShortcutState.Unavailable);
        }

        return new OptionalShortcut(
            LastDictationShortcutState.Bound,
            gesture,
            new HotkeyBinding(virtualKey, gesture.Modifiers));
    }

    internal static OptionalShortcut ResolveOptionalRecord(
        string? configured,
        IReadOnlyCollection<HotkeyGesture> taken)
    {
        var parsed = HotkeyGestureParser.ParseOptional(configured);
        if (parsed.Succeeded && parsed.Gesture is null)
        {
            return new OptionalShortcut(LastDictationShortcutState.Unset);
        }

        if (!parsed.Succeeded ||
            parsed.Gesture is not { } gesture ||
            !TryMapRecordKey(gesture, out var virtualKey))
        {
            return new OptionalShortcut(LastDictationShortcutState.Invalid);
        }

        if (taken.Contains(gesture))
        {
            return new OptionalShortcut(LastDictationShortcutState.Clashes);
        }

        if (ProbeRecordKey(gesture, virtualKey, ProbeConflict) is not null)
        {
            return new OptionalShortcut(LastDictationShortcutState.Unavailable);
        }

        return new OptionalShortcut(
            LastDictationShortcutState.Bound,
            gesture,
            new HotkeyBinding(virtualKey, gesture.Modifiers));
    }

    /// <summary>The record binding's key, or 0 for a modifier set such as Ctrl+Win. Ref: #66.</summary>
    /// <remarks>
    /// A MODIFIER-ONLY BINDING HAS NO KEY, and the key map knows no empty key - so every Ctrl+Win binding was refused
    /// here as invalid, at every launch, although the parser accepts it and the tracker implements it. The chosen
    /// default could not start. 0 is the tracker's own name for a modifier set.
    /// </remarks>
    internal static bool TryMapRecordKey(HotkeyGesture gesture, out uint virtualKey)
    {
        if (string.IsNullOrEmpty(gesture.Key) && gesture.Modifiers != HotkeyModifiers.None)
        {
            virtualKey = 0;
            return true;
        }

        return WindowsVirtualKeyMap.TryMap(gesture.Key ?? string.Empty, out virtualKey);
    }

    /// <summary>Whether another program holds a recording shortcut; asked only for one RegisterHotKey can name.</summary>
    /// <remarks>A MODIFIER SET HAS NO KEY, and a mouse button is not a key: RegisterHotKey answers for neither.</remarks>
    internal static AppError? ProbeRecordKey(
        HotkeyGesture gesture,
        uint virtualKey,
        Func<HotkeyGesture, uint, AppError?> probe) =>
        virtualKey == 0 || HotkeyEdgeTracker.IsSideButton(virtualKey) ? null : probe(gesture, virtualKey);

    private static AppError? ProbeConflict(HotkeyGesture gesture, uint virtualKey)
    {
        var id = Interlocked.Increment(ref _probeId);
        if (RegisterHotKey(0, id, ToWindowsModifiers(gesture.Modifiers) | ModifierNoRepeat, virtualKey))
        {
            UnregisterHotKey(0, id);
            return null;
        }

        return new AppError(
            Marshal.GetLastWin32Error() == ErrorHotkeyAlreadyRegistered
                ? AppErrorCode.HotkeyConflict
                : AppErrorCode.HotkeyUnavailable,
            AppErrorStage.HotkeyConfiguration,
            CanRetry: true);
    }

    private static HotkeyModifiers ReadActiveModifiers()
    {
        var modifiers = HotkeyModifiers.None;
        if (IsPressed(VirtualKeyControl))
        {
            modifiers |= HotkeyModifiers.Control;
        }

        if (IsPressed(VirtualKeyAlt))
        {
            modifiers |= HotkeyModifiers.Alt;
        }

        if (IsPressed(VirtualKeyShift))
        {
            modifiers |= HotkeyModifiers.Shift;
        }

        if (IsPressed(VirtualKeyLeftWindows) || IsPressed(VirtualKeyRightWindows))
        {
            modifiers |= HotkeyModifiers.Windows;
        }

        return modifiers;
    }

    private static bool IsPressed(uint virtualKey) => (GetAsyncKeyState((int)virtualKey) & 0x8000) != 0;

    private static bool IsKeyboardEdge(nint message) =>
        message is WmKeyDown or WmKeyUp or WmSystemKeyDown or WmSystemKeyUp;

    private static bool IsKeyDown(nint message) => message is WmKeyDown or WmSystemKeyDown;

    private static uint ToWindowsModifiers(HotkeyModifiers modifiers)
    {
        uint result = 0;
        if (modifiers.HasFlag(HotkeyModifiers.Alt))
        {
            result |= 0x0001;
        }

        if (modifiers.HasFlag(HotkeyModifiers.Control))
        {
            result |= 0x0002;
        }

        if (modifiers.HasFlag(HotkeyModifiers.Shift))
        {
            result |= 0x0004;
        }

        if (modifiers.HasFlag(HotkeyModifiers.Windows))
        {
            result |= 0x0008;
        }

        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public NativePoint Point;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct LowLevelKeyboardData
    {
        public readonly uint VirtualKey;
        public readonly uint ScanCode;
        public readonly uint Flags;
        public readonly uint Time;
        public readonly nint ExtraInfo;
    }

    private delegate nint LowLevelKeyboardProcedure(int code, nint message, nint data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(
        int hookId,
        LowLevelKeyboardProcedure procedure,
        nint module,
        uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? moduleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMessage message, nint window, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(
        out NativeMessage message,
        nint window,
        uint filterMin,
        uint filterMax,
        uint removeFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMessage message);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref NativeMessage message);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint window, int id);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}

internal static class WindowsVirtualKeyMap
{
    public static bool TryMap(string key, out uint virtualKey)
    {
        if (key.Length == 1 && key[0] is >= 'A' and <= 'Z' or >= '0' and <= '9')
        {
            virtualKey = key[0];
            return true;
        }

        if (key.Length is 2 or 3 &&
            key[0] == 'F' &&
            int.TryParse(key.AsSpan(1), out var functionKey) &&
            functionKey is >= 1 and <= 24)
        {
            virtualKey = checked((uint)(0x70 + functionKey - 1));
            return true;
        }

        virtualKey = key switch
        {
            "Space" => 0x20,
            "Pause" => 0x13,
            "PageUp" => 0x21,
            "PageDown" => 0x22,
            "End" => 0x23,
            "Home" => 0x24,
            "Insert" => 0x2D,
            "Delete" => 0x2E,
            "ScrollLock" => 0x91,
            "Escape" => 0x1B,

            // The mouse's side buttons, watched by the mouse hook rather than the keyboard one.
            "MouseBack" => 0x05,
            "MouseForward" => 0x06,

            // The sided modifiers, each naming one physical key. HotkeyEdgeTracker recognises these
            // codes and routes them through the tap gesture rather than hold-to-talk.
            "RightCtrl" => 0xA3,
            "LeftCtrl" => 0xA2,
            "RightAlt" => 0xA5,
            "LeftAlt" => 0xA4,
            "RightShift" => 0xA1,
            "LeftShift" => 0xA0,
            "RightWin" => 0x5C,
            "LeftWin" => 0x5B,
            _ => 0,
        };
        return virtualKey != 0;
    }
}
