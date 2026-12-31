using System.Runtime.InteropServices;

namespace EnviousWispr.Services.Input;

/// <summary>Who is listening. The values are the order in which a press is offered.</summary>
/// <remarks>
/// THE RECORDING SHORTCUTS ARE ASKED FIRST. While a shortcut is being recorded they take a press only if a take is
/// going on, so a button can always end the take it started; otherwise they pass it and the shortcut field gets it.
/// </remarks>
internal enum SideButtonPriority
{
    Recording,
    Capture,
}

/// <summary>What the side-button owner needs from Windows. A test gives it a fake.</summary>
internal interface ISideButtonDriver
{
    /// <summary>Installs the mouse hook. <paramref name="onEvent"/> gets the message and the mouse data and answers whether to take the event.</summary>
    bool Install(Func<int, uint, bool> onEvent);

    /// <summary>Puts the hook in again, in place of one Windows may have dropped.</summary>
    void Reinstall();

    void Uninstall();

    /// <summary>Where the pointer is, or null when Windows will not say.</summary>
    (int X, int Y)? PointerPosition();
}

/// <summary>The side buttons of a mouse, for the whole PC. Ref: #835.</summary>
/// <remarks>
/// THE HOOK EXISTS ONLY WHILE IT IS NEEDED. A low-level mouse hook is called for every movement of the pointer on the
/// whole computer, so it is installed when a shortcut uses a side button or one is being recorded, and taken out when
/// neither is true. A person who never chooses a side button never has one.
///
/// A BUTTON THAT WAS TAKEN IS TAKEN UNTIL IT COMES UP, whoever is listening by then. Windows turns the release of a
/// side button into "go Back" or "go Forward", so a release handed on after its press was kept would move the page
/// behind the pointer. The press is remembered here, outside the shortcut that asked for it: changing the shortcut or
/// quitting while the button is down still keeps the release.
///
/// ONE OWNER FOR THE PROCESS, so two hooks never disagree about who took a press. The mark lives here and not in the
/// hook, so it survives the hook being put in again, held button or not.
/// </remarks>
public sealed class WindowsSideButtonHook : IDisposable
{
    internal const uint BackButton = 0x05;
    internal const uint ForwardButton = 0x06;
    internal const uint RightButton = 0x02;
    internal const uint MiddleButton = 0x04;

    internal const int WmMouseMove = 0x0200;
    internal const int WmRightButtonDown = 0x0204;
    internal const int WmMiddleButtonDown = 0x0207;
    internal const int WmXButtonDown = 0x020B;
    internal const int WmXButtonUp = 0x020C;

    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan LongestRetryWait = TimeSpan.FromMinutes(5);

    private static readonly Lazy<WindowsSideButtonHook> SharedOwner = new(static () => new WindowsSideButtonHook(new Driver()));

    private readonly ISideButtonDriver _driver;
    private readonly Func<TimeSpan> _now;
    private readonly Action<Action> _later;

    // TWO LOCKS, AND THE HOOK'S CALLBACK TAKES ONLY THE INNER ONE. Installing and removing wait for the hook's thread,
    // so a callback that waited on the same lock would stop both.
    private readonly Lock _lifecycle = new();
    private readonly Lock _gate = new();
    private readonly List<Listener> _listeners = [];
    private readonly Dictionary<uint, Listener> _taken = [];
    private System.Threading.Timer? _heartbeat;
    private bool _installed;

    private long _events;
    private long _eventsAtLastBeat;
    private (int X, int Y)? _pointerAtLastBeat;
    private int _retries;
    private TimeSpan _retryNotBefore;
    private volatile bool _slowCallback;

    internal WindowsSideButtonHook(ISideButtonDriver driver, Func<TimeSpan>? clock = null, Action<Action>? later = null)
    {
        _driver = driver;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        _now = clock ?? (() => stopwatch.Elapsed);
        _later = later ?? (action => ThreadPool.QueueUserWorkItem(static state => ((Action)state!)(), action));
    }

    public static WindowsSideButtonHook Shared => SharedOwner.Value;

    /// <summary>The pointer moved and the hook saw nothing of it: it was put in again. Once until it is seen again.</summary>
    public event Action? WentQuiet;

    internal bool IsInstalled
    {
        get
        {
            lock (_lifecycle)
            {
                return _installed;
            }
        }
    }

    /// <summary>Offers side button edges to <paramref name="onSideButton"/>; null when Windows refuses the hook.</summary>
    /// <param name="onSideButton">The button and whether it went down. Answering true to a press takes it and its release.</param>
    /// <param name="onOtherButton">A right or middle button went down. It is never taken.</param>
    internal IDisposable? Listen(
        SideButtonPriority priority,
        Func<uint, bool, bool> onSideButton,
        Action<uint>? onOtherButton = null)
    {
        ArgumentNullException.ThrowIfNull(onSideButton);
        lock (_lifecycle)
        {
            var listener = new Listener(this, priority, onSideButton, onOtherButton);
            lock (_gate)
            {
                _listeners.Add(listener);
            }

            if (!_installed)
            {
                if (!_driver.Install(HandleEvent))
                {
                    lock (_gate)
                    {
                        _listeners.Remove(listener);
                    }

                    return null;
                }

                _installed = true;
                ResetHeartbeat();
                _heartbeat = new System.Threading.Timer(
                    _ => Beat(),
                    state: null,
                    HeartbeatInterval,
                    HeartbeatInterval);
            }

            return listener;
        }
    }

    /// <summary>For a lock, a sleep or an unlock: a release that happened there is never coming.</summary>
    public void ForgetHeldButtons()
    {
        lock (_gate)
        {
            _taken.Clear();
        }

        RemoveIfIdle();
    }

    /// <summary>Puts the hook in again, after a resume or an unlock.</summary>
    internal void Reinstall()
    {
        lock (_lifecycle)
        {
            if (_installed)
            {
                _driver.Reinstall();
            }
        }
    }

    /// <summary>Waits, up to <paramref name="limit"/>, for a taken button to come up: for the moment the app quits.</summary>
    public async Task WaitForReleaseAsync(TimeSpan limit)
    {
        var until = _now() + limit;
        while (AnyTaken() && _now() < until)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(15)).ConfigureAwait(false);
        }
    }

    /// <summary>Takes the hook out whatever is listening. The process's own owner lives as long as the process.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _listeners.Clear();
            _taken.Clear();
        }

        RemoveIfIdle();
    }

    internal bool HandleEvent(int message, uint mouseData)
    {
        Interlocked.Increment(ref _events);
        if (message == WmMouseMove)
        {
            return false;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var taken = false;
        switch (message)
        {
            case WmXButtonDown:
            case WmXButtonUp:
                var button = (mouseData >> 16) switch
                {
                    1 => BackButton,
                    2 => ForwardButton,
                    _ => 0u,
                };
                if (button != 0)
                {
                    taken = message == WmXButtonDown ? Down(button) : Up(button);
                }

                break;

            case WmRightButtonDown:
                Other(RightButton);
                break;

            case WmMiddleButtonDown:
                Other(MiddleButton);
                break;
        }

        if (System.Diagnostics.Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(250))
        {
            _slowCallback = true;
        }

        return taken;
    }

    /// <summary>One heartbeat: Windows drops a slow low-level hook without saying, so silence while the pointer moves is checked.</summary>
    /// <remarks>
    /// SILENCE CAN BE INNOCENT: an administrator window under the pointer, a program that places the pointer itself,
    /// touch, a pen or a remote session all move it with nothing for this hook. So a retry that changes nothing waits
    /// twice as long before the next, and is reported once.
    ///
    /// A HELD BUTTON DOES NOT STOP IT. A dropped hook would never hear the release, so waiting for that release would
    /// leave the button dead. The mark stays through the change, and the driver installs the new hook before it removes
    /// the old one, so there is no gap for a release to slip through.
    /// </remarks>
    internal void Beat()
    {
        var report = false;
        lock (_lifecycle)
        {
            if (!_installed)
            {
                return;
            }

            var pointer = _driver.PointerPosition();
            var events = Interlocked.Read(ref _events);
            var saw = events != _eventsAtLastBeat;
            var moved = pointer is not null && _pointerAtLastBeat is not null && pointer != _pointerAtLastBeat;
            _eventsAtLastBeat = events;
            _pointerAtLastBeat = pointer;
            if (saw)
            {
                _retries = 0;
                _retryNotBefore = TimeSpan.Zero;
            }

            if (!_slowCallback && (saw || !moved || _now() < _retryNotBefore))
            {
                return;
            }

            if (!_slowCallback)
            {
                report = _retries == 0;
                var wait = TimeSpan.FromSeconds(HeartbeatInterval.TotalSeconds * Math.Pow(2, Math.Min(_retries, 16)));
                _retryNotBefore = _now() + (wait < LongestRetryWait ? wait : LongestRetryWait);
                _retries++;
            }

            _slowCallback = false;
            _driver.Reinstall();
        }

        if (report)
        {
            WentQuiet?.Invoke();
        }
    }

    private void ResetHeartbeat()
    {
        _eventsAtLastBeat = Interlocked.Read(ref _events);
        _pointerAtLastBeat = _driver.PointerPosition();
        _retries = 0;
        _retryNotBefore = TimeSpan.Zero;
        _slowCallback = false;
    }

    private bool Down(uint button)
    {
        Listener? taker = null;
        foreach (var listener in InOrder())
        {
            if (listener.OnSideButton(button, true))
            {
                taker = listener;
                break;
            }
        }

        lock (_gate)
        {
            if (taker is not null)
            {
                _taken[button] = taker;
            }
            else
            {
                // A press that goes on to the program takes its release with it, whatever an earlier one left behind.
                _taken.Remove(button);
            }
        }

        if (taker is null)
        {
            _later(RemoveIfIdle);
        }

        return taker is not null;
    }

    private bool Up(uint button)
    {
        Listener? owner;
        bool listening;
        lock (_gate)
        {
            if (!_taken.Remove(button, out owner))
            {
                return false;
            }

            listening = _listeners.Contains(owner);
        }

        if (listening)
        {
            _ = owner.OnSideButton(button, false);
        }

        _later(RemoveIfIdle);
        return true;
    }

    private void Other(uint button)
    {
        foreach (var listener in InOrder())
        {
            listener.OnOtherButton?.Invoke(button);
        }
    }

    private Listener[] InOrder()
    {
        lock (_gate)
        {
            return [.. _listeners.OrderBy(static listener => listener.Priority)];
        }
    }

    private bool AnyTaken()
    {
        lock (_gate)
        {
            return _taken.Count > 0;
        }
    }

    private void Remove(Listener listener)
    {
        lock (_gate)
        {
            _listeners.Remove(listener);
        }

        RemoveIfIdle();
    }

    private void RemoveIfIdle()
    {
        System.Threading.Timer? heartbeat;
        lock (_lifecycle)
        {
            lock (_gate)
            {
                if (!_installed || _listeners.Count > 0 || _taken.Count > 0)
                {
                    return;
                }
            }

            _installed = false;
            heartbeat = _heartbeat;
            _heartbeat = null;
            _driver.Uninstall();
        }

        heartbeat?.Dispose();
    }

    private sealed class Listener(
        WindowsSideButtonHook owner,
        SideButtonPriority priority,
        Func<uint, bool, bool> onSideButton,
        Action<uint>? onOtherButton) : IDisposable
    {
        public SideButtonPriority Priority { get; } = priority;

        public Func<uint, bool, bool> OnSideButton { get; } = onSideButton;

        public Action<uint>? OnOtherButton { get; } = onOtherButton;

        public void Dispose() => owner.Remove(this);
    }

    /// <summary>The real mouse hook, on a thread of its own so a busy window never holds the pointer.</summary>
    private sealed class Driver : ISideButtonDriver
    {
        private const int WhMouseLowLevel = 14;
        private const uint WmQuit = 0x0012;
        private const uint WmReinstallHook = 0x8001;
        private const uint PmNoRemove = 0x0000;
        private const int MouseDataOffset = 8;

        private readonly LowLevelMouseProcedure _procedure;
        private Func<int, uint, bool>? _onEvent;
        private volatile nint _hook;
        private Thread? _thread;
        private uint _threadId;

        // Touched only on the hook's thread.
        private bool _inside;

        public Driver() => _procedure = Callback;

        public bool Install(Func<int, uint, bool> onEvent)
        {
            _onEvent = onEvent;
            using var ready = new ManualResetEventSlim(false);
            var installed = false;
            uint threadId = 0;
            var thread = new Thread(() =>
            {
                // The message queue must exist before anyone posts to it.
                _ = PeekMessage(out _, 0, 0, 0, PmNoRemove);
                var hook = SetWindowsHookEx(WhMouseLowLevel, _procedure, GetModuleHandle(moduleName: null), threadId: 0);
                installed = hook != 0;
                threadId = GetCurrentThreadId();
                _hook = hook;
                ready.Set();
                if (hook == 0)
                {
                    return;
                }

                try
                {
                    Pump();
                }
                finally
                {
                    var current = Interlocked.Exchange(ref _hook, 0);
                    if (current != 0)
                    {
                        _ = UnhookWindowsHookEx(current);
                    }
                }
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.Highest,
                Name = "EnviousWispr.SideButtonHook",
            };
            thread.Start();
            ready.Wait();
            if (!installed)
            {
                return false;
            }

            _thread = thread;
            _threadId = threadId;
            return true;
        }

        public void Reinstall()
        {
            if (_threadId != 0)
            {
                _ = PostThreadMessage(_threadId, WmReinstallHook, 0, 0);
            }
        }

        public void Uninstall()
        {
            var thread = _thread;
            var threadId = _threadId;
            _thread = null;
            _threadId = 0;
            if (threadId != 0)
            {
                _ = PostThreadMessage(threadId, WmQuit, 0, 0);
            }

            if (thread is { IsAlive: true } && thread != Thread.CurrentThread)
            {
                _ = thread.Join(TimeSpan.FromSeconds(2));
            }
        }

        public (int X, int Y)? PointerPosition() =>
            GetCursorPos(out var point) ? (point.X, point.Y) : null;

        private void Pump()
        {
            while (GetMessage(out var message, 0, 0, 0) > 0)
            {
                if (message.Message != WmReinstallHook)
                {
                    continue;
                }

                // NEW FIRST, THEN THE OLD ONE OUT: no moment without a hook.
                var replacement = SetWindowsHookEx(WhMouseLowLevel, _procedure, GetModuleHandle(moduleName: null), threadId: 0);
                if (replacement == 0)
                {
                    continue;
                }

                var existing = Interlocked.Exchange(ref _hook, replacement);
                if (existing != 0)
                {
                    _ = UnhookWindowsHookEx(existing);
                }
            }
        }

        private nint Callback(int code, nint message, nint data)
        {
            // While the old and the new hook both stand, one event passes through both: the second only hands it on.
            if (code >= 0 && !_inside && _onEvent is { } onEvent)
            {
                _inside = true;
                try
                {
                    // A MOVE IS COUNTED AND HANDED ON, nothing read and nothing made: this runs for every one of them.
                    var mouseData = message == WmMouseMove ? 0u : (uint)Marshal.ReadInt32(data, MouseDataOffset);
                    if (onEvent((int)message, mouseData))
                    {
                        return 1;
                    }

                    return CallNextHookEx(_hook, code, message, data);
                }
                finally
                {
                    _inside = false;
                }
            }

            return CallNextHookEx(_hook, code, message, data);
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

        private delegate nint LowLevelMouseProcedure(int code, nint message, nint data);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint SetWindowsHookEx(int hookId, LowLevelMouseProcedure procedure, nint module, uint threadId);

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
        private static extern bool PeekMessage(out NativeMessage message, nint window, uint filterMin, uint filterMax, uint removeFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out NativePoint point);
    }
}
