using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Services.Meetings;

public interface IOpenWindowSource
{
    IReadOnlyList<OpenWindowInfo> GetVisibleWindows();
}

/// <summary>Enumerates visible top-level Windows titles for matching browser-based call tabs.</summary>
public sealed class WindowsVisibleWindowSource : IOpenWindowSource
{
    public IReadOnlyList<OpenWindowInfo> GetVisibleWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var windows = new List<OpenWindowInfo>();
        var currentProcessId = Environment.ProcessId;
        var processNames = new Dictionary<int, string>();

        _ = NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd))
            {
                return true;
            }

            var length = NativeMethods.GetWindowTextLengthW(hwnd);
            if (length <= 0)
            {
                return true;
            }

            if (NativeMethods.GetWindowThreadProcessId(hwnd, out var rawPid) == 0 ||
                rawPid == 0 ||
                rawPid == (uint)currentProcessId)
            {
                return true;
            }

            var buffer = new char[length + 1];
            var copied = NativeMethods.GetWindowTextW(hwnd, buffer, buffer.Length);
            if (copied <= 0)
            {
                return true;
            }

            var title = new string(buffer, 0, copied).Trim();
            if (string.IsNullOrEmpty(title))
            {
                return true;
            }

            var pid = unchecked((int)rawPid);
            var processName = ResolveProcessName(pid, processNames);
            if (!string.IsNullOrEmpty(processName))
            {
                windows.Add(new OpenWindowInfo(pid, processName, title));
            }

            return true;
        }, IntPtr.Zero);

        return windows;
    }

    private static string ResolveProcessName(int processId, Dictionary<int, string> cache)
    {
        if (cache.TryGetValue(processId, out var existing))
        {
            return existing;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            var name = process.ProcessName ?? string.Empty;
            cache[processId] = name;
            return name;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            cache[processId] = string.Empty;
            return string.Empty;
        }
    }

    private static class NativeMethods
    {
        public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hwnd);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        public static extern int GetWindowTextLengthW(IntPtr hwnd);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr hwnd, [Out] char[] lpString, int nMaxCount);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint lpdwProcessId);
    }
}

/// <summary>
/// Polls Windows capture audio sessions and visible call windows to drive <see cref="CallDetectionPolicy"/>.
/// </summary>
public sealed class WindowsCallDetector : ICallSignalSource, IDisposable, IAsyncDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly ICaptureSessionSource _captureSource;
    private readonly IOpenWindowSource _windowSource;
    private readonly Func<MeetingCallDetectionMode> _getMode;
    private readonly Func<bool> _isMeetingRecording;
    private readonly Func<bool> _isDictationActive;
    private readonly Func<bool>? _hasRecentMeetingAudio;
    private readonly TimeProvider _timeProvider;
    private readonly CallDetectionPolicy _policy = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private DetectedCallSignal? _latestSignal;
    private PeriodicTimer? _timer;
    private Task? _loopTask;
    private int _pollInProgress;
    private bool _disposed;

    public WindowsCallDetector(
        ICaptureSessionSource captureSource,
        IOpenWindowSource windowSource,
        Func<MeetingCallDetectionMode> getMode,
        Func<bool> isMeetingRecording,
        Func<bool> isDictationActive,
        TimeProvider? timeProvider = null,
        Func<bool>? hasRecentMeetingAudio = null)
    {
        _captureSource = captureSource ?? throw new ArgumentNullException(nameof(captureSource));
        _windowSource = windowSource ?? throw new ArgumentNullException(nameof(windowSource));
        _getMode = getMode ?? throw new ArgumentNullException(nameof(getMode));
        _isMeetingRecording = isMeetingRecording ?? throw new ArgumentNullException(nameof(isMeetingRecording));
        _isDictationActive = isDictationActive ?? throw new ArgumentNullException(nameof(isDictationActive));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _hasRecentMeetingAudio = hasRecentMeetingAudio;
    }

    public event Action<CallDetectionDecision>? DecisionRaised;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_timer is not null)
            {
                return;
            }

            _timer = new PeriodicTimer(PollInterval, _timeProvider);
            _loopTask = PollLoopAsync(_timer, _disposeCts.Token);
        }
    }

    public async Task<DetectedCallSignal?> ProbeActiveCallAsync(CancellationToken cancellationToken = default)
    {
        var captureProcesses = await _captureSource
            .GetActiveCaptureProcessesAsync(cancellationToken)
            .ConfigureAwait(false);
        if (captureProcesses.Count == 0)
        {
            return null;
        }

        DetectedCallSignal? trackedBrowser;
        lock (_gate)
        {
            trackedBrowser = _policy.ActiveTrackedBrowserCall;
        }

        var openWindows = _windowSource.GetVisibleWindows();
        return CallAppCatalog.MatchActiveCall(captureProcesses, openWindows, trackedBrowser);
    }

    public void NotifyRecordingStartedFromAsk(string? appName)
    {
        lock (_gate)
        {
            _policy.NotifyRecordingStartedFromAsk(appName, _timeProvider.GetUtcNow());
        }
    }

    public void NotifyAskDismissed()
    {
        lock (_gate)
        {
            _policy.NotifyAskDismissed(_latestSignal);
        }
    }

    public void NotifyAskPromptShown()
    {
        lock (_gate)
        {
            _policy.NotifyAskPromptShown();
        }
    }

    public void NotifyAskPromptDeferred()
    {
        lock (_gate)
        {
            _policy.NotifyAskPromptDeferred();
        }
    }

    public void NotifyEndCountdownShown()
    {
        lock (_gate)
        {
            _policy.NotifyEndCountdownShown(_timeProvider.GetUtcNow());
        }
    }

    public void NotifyEndCountdownDeferred()
    {
        lock (_gate)
        {
            _policy.NotifyEndCountdownDeferred();
        }
    }

    public void NotifyKeepRecording()
    {
        lock (_gate)
        {
            _policy.NotifyKeepRecording();
        }
    }

    public void NotifyRecordingStartedManually()
    {
        lock (_gate)
        {
            _policy.NotifyRecordingStartedManually(_getMode(), _latestSignal, _timeProvider.GetUtcNow());
        }
    }

    public void NotifyRecordingStopped()
    {
        lock (_gate)
        {
            _policy.NotifyRecordingStopped();
        }
    }

    public async Task EvaluateOnceAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || Interlocked.CompareExchange(ref _pollInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var mode = _getMode();
            var isRecording = _isMeetingRecording();
            if (mode == MeetingCallDetectionMode.Off)
            {
                CallDetectionDecision offDecision;
                lock (_gate)
                {
                    _latestSignal = null;
                    if (!_policy.RequiresActivePolling(mode, isRecording))
                    {
                        return;
                    }

                    offDecision = _policy.Evaluate(
                        _timeProvider.GetUtcNow(),
                        MeetingCallDetectionMode.Off,
                        activeCall: null,
                        isRecording,
                        _isDictationActive(),
                        hasRecentCaptureAudio: true);
                }

                if (offDecision.Action != CallDetectionActionKind.None)
                {
                    DecisionRaised?.Invoke(offDecision);
                }

                return;
            }

            lock (_gate)
            {
                if (!_policy.RequiresActivePolling(mode, isRecording))
                {
                    _latestSignal = null;
                    return;
                }
            }

            var signal = await ProbeActiveCallAsync(cancellationToken).ConfigureAwait(false);
            var hasRecentAudio = (signal?.HasAudioSignal ?? false) || (_hasRecentMeetingAudio?.Invoke() ?? false);
            CallDetectionDecision decision;
            lock (_gate)
            {
                _latestSignal = signal;
                decision = _policy.Evaluate(
                    _timeProvider.GetUtcNow(),
                    mode,
                    signal,
                    isRecording,
                    _isDictationActive(),
                    hasRecentAudio);
            }

            if (decision.Action != CallDetectionActionKind.None)
            {
                DecisionRaised?.Invoke(decision);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
        }
        finally
        {
            Interlocked.Exchange(ref _pollInProgress, 0);
        }
    }

    private async Task PollLoopAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await EvaluateOnceAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        PeriodicTimer? timer;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            timer = _timer;
            _timer = null;
        }

        _disposeCts.Cancel();
        timer?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_gate)
        {
            loop = _loopTask;
        }

        Dispose();
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromMilliseconds(350)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _disposeCts.Dispose();
    }
}
