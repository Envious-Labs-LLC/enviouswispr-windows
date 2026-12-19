using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;
using System.ComponentModel;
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
    private const int ErrorHotkeyAlreadyRegistered = 1409;
    private const uint VirtualKeyShift = 0x10;
    private const uint VirtualKeyControl = 0x11;
    private const uint VirtualKeyAlt = 0x12;
    private const uint VirtualKeyLeftWindows = 0x5B;
    private const uint VirtualKeyRightWindows = 0x5C;
    private const uint ModifierNoRepeat = 0x4000;

    private static int _probeId = 0x5100;

    private readonly LowLevelKeyboardProcedure _procedure;
    private readonly HotkeyEdgeTracker _edgeTracker;
    private readonly HeldModifierKeys _heldModifiers = new();
    private readonly Channel<PushToTalkSignalEvent> _signals = Channel.CreateUnbounded<PushToTalkSignalEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _dispatchTask;
    private readonly Lock _timerGate = new();
    private nint _hook;
    // Fully qualified: this project also sees System.Windows.Forms.Timer, and a Forms timer
    // needs a message pump, which the hook thread does not have.
    private readonly System.Threading.Timer _gestureTimer;
    private bool _timerRunning;
    private bool _disposed;
    private TargetWindowId? _pasteLastPressedWindow;
    private volatile bool _recordTranslateEligible;

    /// <summary>How often a pending gesture or held-key reconciliation check runs.</summary>
    /// <remarks>
    /// Comfortably finer than the shortest deadline it has to catch, so the worst case adds a few
    /// tens of milliseconds to a gesture that already waits two hundred, and recovers any orphaned
    /// physical key whose WM_KEYUP was swallowed by UAC/UIPI/lock within 40 ms.
    /// </remarks>
    private static readonly TimeSpan GestureTickInterval = TimeSpan.FromMilliseconds(40);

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
            _pasteLastPressedWindow = WindowsForegroundTargetProvider.ForegroundWindow();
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
                new PushToTalkSignalEvent(signal, decision.IsHandsFree, targetWindow, decision.RecordRole));
        }

        if (decision.MaskMenuKey)
        {
            MenuKeyMask.Send();
        }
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
        HotkeyGesture cancelGesture,
        HotkeyGesture quickAddGesture,
        DictationRecordingMode recordingMode,
        uint virtualKey,
        uint cancelVirtualKey,
        uint quickAddVirtualKey,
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
        CancelGesture = cancelGesture;
        QuickAddGesture = quickAddGesture;
        RecordingMode = recordingMode;
        _edgeTracker = new HotkeyEdgeTracker(
            new HotkeyBinding(virtualKey, gesture.Modifiers),
            new HotkeyBinding(cancelVirtualKey, cancelGesture.Modifiers),
            new HotkeyBinding(quickAddVirtualKey, quickAddGesture.Modifiers),
            recordingMode,
            KeyboardLayoutTyping.TypesInForegroundLayout,
            pasteLast.Binding,
            copyLast.Binding,
            recordUnpolished.Binding,
            recordTranslate.Binding,
            recordTranslateEligible);
        _procedure = HookCallback;
        _dispatchTask = Task.Run(DispatchAsync);

        // A HOLD COMPLETES ON TIME, NOT ON A KEYSTROKE. Without something looking at the clock, a
        // modifier binding waits for a threshold that never elapses and can never start a recording
        // at all - a whole feature that builds, tests green at the policy level, and does nothing.
        //
        // Armed only when a modifier binding is in use, so an ordinary key runs no timer and the
        // common path keeps exactly the cost it has today.
        var startTimer = _edgeTracker.NextDeadline is not null || _edgeTracker.UsesAnyGestureTimer;
        _timerRunning = startTimer;
        _gestureTimer = new System.Threading.Timer(
            _ => PumpGesture(),
            state: null,
            dueTime: startTimer ? GestureTickInterval : Timeout.InfiniteTimeSpan,
            period: startTimer ? GestureTickInterval : Timeout.InfiniteTimeSpan);
        _hook = SetWindowsHookEx(
            WhKeyboardLowLevel,
            _procedure,
            GetModuleHandle(moduleName: null),
            threadId: 0);

        if (_hook == 0)
        {
            _signals.Writer.TryComplete();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Global keyboard hook unavailable.");
        }
    }

    public event EventHandler<PushToTalkSignalEvent>? Signalled;

    public HotkeyGesture Gesture { get; }

    public HotkeyGesture CancelGesture { get; }

    public HotkeyGesture QuickAddGesture { get; }

    /// <summary>Paste Last Dictation's shortcut, when it is listening.</summary>
    public HotkeyGesture? PasteLastGesture { get; }

    public LastDictationShortcutState PasteLastState { get; }

    /// <summary>Copy Last Dictation's shortcut, when it is listening.</summary>
    public HotkeyGesture? CopyLastGesture { get; }

    public LastDictationShortcutState CopyLastState { get; }

    /// <summary>Record without AI Polish shortcut, when configured and listening.</summary>
    public HotkeyGesture? RecordUnpolishedGesture { get; }

    public LastDictationShortcutState RecordUnpolishedState { get; }

    /// <summary>Record and translate shortcut, when configured and listening when eligible.</summary>
    public HotkeyGesture? RecordTranslateGesture { get; }

    public LastDictationShortcutState RecordTranslateState { get; }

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

        // A MODIFIER SET CANNOT BE PROBED: RegisterHotKey needs a key, and there is none for another app to hold.
        var conflict = (virtualKey == 0 ? null : ProbeConflict(gesture, virtualKey)) ??
            ProbeConflict(cancelGesture, cancelVirtualKey) ??
            ProbeConflict(quickAddGesture, quickAddVirtualKey);
        if (conflict is not null)
        {
            error = conflict;
            return false;
        }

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
                cancelGesture,
                quickAddGesture,
                recordingMode,
                virtualKey,
                cancelVirtualKey,
                quickAddVirtualKey,
                pasteLast,
                copyLast,
                recordUnpolished,
                recordTranslate,
                recordTranslateEligible);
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

    public async ValueTask DisposeAsync()
    {
        var hook = Interlocked.Exchange(ref _hook, 0);
        if (hook == 0)
        {
            return;
        }

        UnhookWindowsHookEx(hook);

        // Stop the clock BEFORE closing the channel. A tick that lands after the writer completes
        // would try to write to a closed channel, which is a fault raised on a timer thread nobody
        // is watching - the kind that shows up as a mysterious process exit rather than an error.
        lock (_timerGate)
        {
            _disposed = true;
            _timerRunning = false;
        }

        await _gestureTimer.DisposeAsync().ConfigureAwait(false);

        _signals.Writer.TryComplete();
        await _dispatchTask.ConfigureAwait(false);
    }

    public void SetRecordingActive(bool active) => _edgeTracker.SetRecordingActive(active);

    public void SetCancelArmed(bool armed) => _edgeTracker.SetCancelArmed(armed);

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
            var gestureModifiers = _heldModifiers.Observe(keyboard.VirtualKey, isKeyDown, IsPressed);
            var decision = _edgeTracker.Process(
                keyboard.VirtualKey,
                isKeyDown,
                ReadActiveModifiers(),
                gestureModifiers);
            EmitDecision(decision);
            UpdateGestureTimer();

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
                Signalled?.Invoke(this, signalEvent);
            }
            catch
            {
                // Subscribers cannot be allowed to tear down the native hook dispatch loop.
            }
        }
    }

    /// <summary>An optional shortcut as resolved: its state, and the gesture and binding when it is listening.</summary>
    internal readonly record struct OptionalShortcut(
        LastDictationShortcutState State,
        HotkeyGesture? Gesture = null,
        HotkeyBinding? Binding = null);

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

        if (virtualKey != 0 && ProbeConflict(gesture, virtualKey) is not null)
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
