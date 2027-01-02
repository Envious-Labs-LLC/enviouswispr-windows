using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Services.Meetings;

public interface IOpenWindowSource
{
    IReadOnlyList<OpenWindowInfo> GetVisibleWindows();

    IReadOnlyList<OpenWindowInfo> GetVisibleWindows(
        IReadOnlyCollection<ActiveCaptureProcess> captureProcesses,
        CancellationToken cancellationToken) =>
        GetVisibleWindows();
}

/// <summary>Enumerates visible top-level Windows titles and bounded browser tab URLs for matching call tabs.</summary>
public sealed class WindowsVisibleWindowSource : IOpenWindowSource
{
    private const int TotalUrlProbeBudgetMs = 200;
    private const int PerWindowUrlProbeBudgetMs = 90;
    private const int MaxUiaNodesVisited = 120;
    private const int MaxUiaDepth = 6;
    private const int MaxConcurrentUiaProbes = 2;

    internal readonly record struct EnumeratedWindowInfo(
        IntPtr Hwnd,
        int Pid,
        string ProcessName,
        string Title);

    private readonly Func<IReadOnlyList<EnumeratedWindowInfo>> _enumerateWindows;
    private readonly Func<IntPtr, long, CancellationToken, string?> _extractUrl;
    private readonly Func<IntPtr, bool> _showsSlackHuddle;
    private readonly Dictionary<IntPtr, string> _slackHuddles = [];
    private readonly int _totalUrlProbeBudgetMs;
    private readonly int _perWindowUrlProbeBudgetMs;
    private int _activeUiaProbes;

    public WindowsVisibleWindowSource()
        : this(enumerateWindows: null, extractUrl: null, TotalUrlProbeBudgetMs, PerWindowUrlProbeBudgetMs)
    {
    }

    internal WindowsVisibleWindowSource(
        Func<IReadOnlyList<EnumeratedWindowInfo>>? enumerateWindows = null,
        Func<IntPtr, long, CancellationToken, string?>? extractUrl = null,
        int totalUrlProbeBudgetMs = TotalUrlProbeBudgetMs,
        int perWindowUrlProbeBudgetMs = PerWindowUrlProbeBudgetMs,
        Func<IntPtr, bool>? showsSlackHuddle = null)
    {
        _showsSlackHuddle = showsSlackHuddle ?? SlackHuddlePage.IsShown;
        _enumerateWindows = enumerateWindows ?? EnumerateNativeVisibleWindows;
        _extractUrl = extractUrl ?? TryExtractBrowserUrlBounded;
        _totalUrlProbeBudgetMs = Math.Max(1, totalUrlProbeBudgetMs);
        _perWindowUrlProbeBudgetMs = Math.Max(1, perWindowUrlProbeBudgetMs);
    }

    public IReadOnlyList<OpenWindowInfo> GetVisibleWindows() =>
        GetVisibleWindows([], CancellationToken.None);

    public IReadOnlyList<OpenWindowInfo> GetVisibleWindows(
        IReadOnlyCollection<ActiveCaptureProcess> captureProcesses,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var browserCapturePids = new HashSet<int>();
        var browserCaptureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (captureProcesses is not null)
        {
            foreach (var capture in captureProcesses)
            {
                if (CallAppCatalog.ClassifyProcess(capture.ProcessName, out _) == CallAppRole.Browser)
                {
                    browserCapturePids.Add(capture.ProcessId);
                    browserCaptureNames.Add(CallAppCatalog.NormalizeProcessName(capture.ProcessName));
                }
            }
        }

        var candidates = _enumerateWindows();
        var windows = new List<OpenWindowInfo>(candidates.Count);
        var overallDeadlineTicks = browserCaptureNames.Count > 0
            ? Stopwatch.GetTimestamp() + (Stopwatch.Frequency * _totalUrlProbeBudgetMs / 1000)
            : 0L;

        foreach (var candidate in candidates)
        {
            string? url = null;
            if (browserCaptureNames.Count > 0 &&
                !cancellationToken.IsCancellationRequested &&
                ShouldInspectBrowserWindowUrl(candidate.Pid, candidate.ProcessName, candidate.Title, browserCapturePids, browserCaptureNames) &&
                Stopwatch.GetTimestamp() < overallDeadlineTicks &&
                !IsHungAppWindow(candidate.Hwnd))
            {
                var windowDeadlineTicks = Math.Min(
                    overallDeadlineTicks,
                    Stopwatch.GetTimestamp() + (Stopwatch.Frequency * _perWindowUrlProbeBudgetMs / 1000));
                url = ExtractUrlWithExternalTimeout(candidate.Hwnd, windowDeadlineTicks, cancellationToken);
            }

            var huddle = browserCaptureNames.Contains(CallAppCatalog.NormalizeProcessName(candidate.ProcessName)) &&
                         !cancellationToken.IsCancellationRequested &&
                         ShowsSlackHuddle(candidate);
            windows.Add(new OpenWindowInfo(candidate.Pid, candidate.ProcessName, candidate.Title, url, huddle));
        }

        return windows;
    }

    // Seen once, a huddle window stays one while its title does: its button is not asked for again each second.
    private bool ShowsSlackHuddle(EnumeratedWindowInfo window)
    {
        if (!CallAppCatalog.MayBeSlackHuddleWindow(window.Title) || IsHungAppWindow(window.Hwnd))
        {
            return false;
        }

        lock (_slackHuddles)
        {
            if (_slackHuddles.TryGetValue(window.Hwnd, out var title) && title == window.Title)
            {
                return true;
            }
        }

        if (!_showsSlackHuddle(window.Hwnd))
        {
            return false;
        }

        lock (_slackHuddles)
        {
            _slackHuddles[window.Hwnd] = window.Title;
        }

        return true;
    }

    private string? ExtractUrlWithExternalTimeout(
        IntPtr hwnd,
        long windowDeadlineTicks,
        CancellationToken cancellationToken)
    {
        var remainingTicks = windowDeadlineTicks - Stopwatch.GetTimestamp();
        if (remainingTicks <= 0)
        {
            return null;
        }

        var remainingMs = (int)Math.Clamp((remainingTicks * 1000) / Stopwatch.Frequency, 1, _perWindowUrlProbeBudgetMs);
        if (Interlocked.Increment(ref _activeUiaProbes) > MaxConcurrentUiaProbes)
        {
            Interlocked.Decrement(ref _activeUiaProbes);
            return null;
        }

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var scheduled = false;
        try
        {
            var probeTask = Task.Run(() =>
            {
                try
                {
                    return _extractUrl(hwnd, windowDeadlineTicks, probeCts.Token);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeUiaProbes);
                }
            }, CancellationToken.None);
            scheduled = true;

            if (probeTask.Wait(remainingMs, cancellationToken))
            {
                return probeTask.IsCompletedSuccessfully ? probeTask.Result : null;
            }

            probeCts.Cancel();
            return null;
        }
        catch (OperationCanceledException)
        {
            probeCts.Cancel();
            return null;
        }
        catch (AggregateException)
        {
            probeCts.Cancel();
            return null;
        }
        finally
        {
            if (!scheduled)
            {
                Interlocked.Decrement(ref _activeUiaProbes);
            }
        }
    }

    internal static List<EnumeratedWindowInfo> EnumerateNativeVisibleWindows()
    {
        var candidates = new List<EnumeratedWindowInfo>();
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
                candidates.Add(new EnumeratedWindowInfo(hwnd, pid, processName, title));
            }

            return true;
        }, IntPtr.Zero);

        return candidates;
    }

    internal static string? TryNormalizeAddressBarText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Any(char.IsWhiteSpace))
        {
            return null;
        }

        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var colonIndex = trimmed.IndexOf(':');
        if (colonIndex > 0)
        {
            var beforeColon = trimmed[..colonIndex];
            if (!beforeColon.Contains('.', StringComparison.Ordinal))
            {
                // Explicit scheme such as about:, edge:, chrome:, javascript:, data:.
                return trimmed;
            }
        }

        var hostCandidate = trimmed;
        var slashIndex = trimmed.IndexOf('/');
        if (slashIndex >= 0)
        {
            hostCandidate = trimmed[..slashIndex];
        }

        return hostCandidate.Contains('.', StringComparison.Ordinal)
            ? $"https://{trimmed}"
            : null;
    }

    private static bool ShouldInspectBrowserWindowUrl(
        int pid,
        string processName,
        string title,
        HashSet<int> browserCapturePids,
        HashSet<string> browserCaptureNames)
    {
        var normalized = CallAppCatalog.NormalizeProcessName(processName);
        if (!browserCapturePids.Contains(pid) && !browserCaptureNames.Contains(normalized))
        {
            return false;
        }

        // Query UIA URL when title alone did not resolve a standard conference call OR matched an AlwaysAsks title
        // so concrete URLs like google.com/search?q=doxy.me can veto title matches (#5458).
        var fromTitle = CallAppCatalog.ClassifyBrowserWindow(new OpenWindowInfo(pid, processName, title));
        return fromTitle is null || fromTitle.IsAlwaysAsks;
    }

    private static string? TryExtractBrowserUrlBounded(
        IntPtr hwnd,
        long deadlineTicks,
        CancellationToken cancellationToken)
    {
        AutomationElement? root;
        try
        {
            root = AutomationElement.FromHandle(hwnd);
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException or UnauthorizedAccessException)
        {
            return null;
        }

        if (root is null)
        {
            return null;
        }

        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;

        while (queue.Count > 0 && visited < MaxUiaNodesVisited)
        {
            if (cancellationToken.IsCancellationRequested ||
                ((visited & 15) == 0 && Stopwatch.GetTimestamp() >= deadlineTicks))
            {
                return null;
            }

            var (current, depth) = queue.Dequeue();
            visited++;

            try
            {
                var props = current.Current;
                var controlType = props.ControlType;

                if (controlType == ControlType.Edit && IsAddressBarEditControl(props))
                {
                    if (TryReadValuePatternUrl(current) is { } normalized)
                    {
                        return normalized;
                    }
                }
                else if (controlType == ControlType.Document)
                {
                    if (TryReadValuePatternUrl(current) is { } normalized)
                    {
                        return normalized;
                    }

                    // Never walk inside web DOM content nodes to prevent page content spoofing and UIA stalls.
                    continue;
                }

                if (depth >= MaxUiaDepth)
                {
                    continue;
                }

                var child = walker.GetFirstChild(current);
                while (child is not null && visited + queue.Count < MaxUiaNodesVisited)
                {
                    queue.Enqueue((child, depth + 1));
                    child = walker.GetNextSibling(child);
                }
            }
            catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    internal static bool IsHungAppWindow(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && NativeMethods.IsHungAppWindow(hwnd);

    internal static string? TryReadValuePatternUrl(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var patternObj) &&
                patternObj is ValuePattern valuePattern)
            {
                return TryNormalizeAddressBarText(valuePattern.Current.Value);
            }
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        return null;
    }

    internal static bool IsAddressBarEditControl(AutomationElement.AutomationElementInformation props)
    {
        var className = props.ClassName ?? string.Empty;
        if (className.EndsWith(WindowsBrowserAddressBarDetector.ChromiumOmniboxClassSuffix, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(props.AutomationId, "urlbar-input", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var name = props.Name ?? string.Empty;
        return name.Contains("address", StringComparison.OrdinalIgnoreCase) &&
               !name.Contains("email", StringComparison.OrdinalIgnoreCase);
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

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsHungAppWindow(IntPtr hwnd);
    }
}

/// <summary>Whether a browser window shows the button that leaves a Slack huddle.</summary>
internal static class SlackHuddlePage
{
    private const int SearchBudgetMs = 400;
    private static int _searching;

    public static bool IsShown(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || Interlocked.CompareExchange(ref _searching, 1, 0) != 0)
        {
            return false;
        }

        // Its own thread and time limit: a browser that stops answering holds one search, not the poll.
        var search = Task.Run(() =>
        {
            try
            {
                return AutomationElement.FromHandle(hwnd).FindFirst(
                    TreeScope.Descendants,
                    new AndCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                        new PropertyCondition(
                            AutomationElement.NameProperty, "Leave Huddle", PropertyConditionFlags.IgnoreCase))) is not null;
            }
            catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException or ArgumentException or UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                Interlocked.Exchange(ref _searching, 0);
            }
        });
        return search.Wait(SearchBudgetMs) && search.Result;
    }
}

/// <summary>
/// Polls Windows capture audio sessions and visible call windows to drive <see cref="CallDetectionPolicy"/>.
/// </summary>
public sealed class WindowsCallDetector : ICallSignalSource, IDisposable, IAsyncDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    // Reading a call window's buttons walks its whole tree, so it is asked less often than the microphone.
    public static readonly TimeSpan ButtonReadInterval = TimeSpan.FromSeconds(3);

    // A button still not there after this long may never be, and the walk goes on for the whole call.
    public static readonly TimeSpan ButtonSlowAfter = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan SlowButtonReadInterval = TimeSpan.FromSeconds(15);

    private readonly ICaptureSessionSource _captureSource;
    private readonly IOpenWindowSource _windowSource;
    private readonly Func<MeetingCallDetectionMode> _getMode;
    private readonly Func<bool> _isMeetingRecording;
    private readonly Func<bool> _isDictationActive;
    private readonly Func<bool>? _hasRecentMeetingAudio;
    private readonly Func<DateTimeOffset?>? _callSoundHeardAtUtc;
    private readonly Func<DetectedCallSignal, CancellationToken, Task<bool>>? _showsLeaveButton;
    private readonly TimeProvider _timeProvider;
    private readonly CallDetectionPolicy _policy = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private DetectedCallSignal? _latestSignal;
    private DetectedCallSignal? _seenCall;
    private PeriodicTimer? _timer;
    private Task? _loopTask;
    private int _pollInProgress;
    private bool _disposed;
    private string? _joinedCall; // The call whose leave button has been seen.
    private (string Call, Task<bool> Answer)? _buttonRead;
    private DateTimeOffset _nextButtonReadUtc;
    private (string Call, DateTimeOffset Since)? _buttonSought;

    private readonly Func<IReadOnlyList<AddedCallApp>>? _addedApps;
    private readonly Func<IReadOnlyList<string>>? _callAppsOff;
    private readonly IRunningProgramSource? _programs;
    private readonly string _windowsFolder;

    // What each program on the microphone is, by process id, for as long as it holds it: it is read once.
    private readonly Dictionary<int, string[]> _holders = [];

    public WindowsCallDetector(
        ICaptureSessionSource captureSource,
        IOpenWindowSource windowSource,
        Func<MeetingCallDetectionMode> getMode,
        Func<bool> isMeetingRecording,
        Func<bool> isDictationActive,
        TimeProvider? timeProvider = null,
        Func<bool>? hasRecentMeetingAudio = null,
        Func<DateTimeOffset?>? callSoundHeardAtUtc = null,
        Func<DetectedCallSignal, CancellationToken, Task<bool>>? showsLeaveButton = null,
        Func<IReadOnlyList<AddedCallApp>>? addedApps = null,
        IRunningProgramSource? programs = null,
        string? windowsFolder = null,
        Func<IReadOnlyList<string>>? callAppsOff = null)
    {
        _captureSource = captureSource ?? throw new ArgumentNullException(nameof(captureSource));
        _windowSource = windowSource ?? throw new ArgumentNullException(nameof(windowSource));
        _getMode = getMode ?? throw new ArgumentNullException(nameof(getMode));
        _isMeetingRecording = isMeetingRecording ?? throw new ArgumentNullException(nameof(isMeetingRecording));
        _isDictationActive = isDictationActive ?? throw new ArgumentNullException(nameof(isDictationActive));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _hasRecentMeetingAudio = hasRecentMeetingAudio;
        _callSoundHeardAtUtc = callSoundHeardAtUtc;
        _showsLeaveButton = showsLeaveButton;
        _addedApps = addedApps;
        _callAppsOff = callAppsOff;
        _programs = programs;
        _windowsFolder = windowsFolder ?? WindowsProgramReader.WindowsFolder;
    }

    public event Action<CallDetectionDecision>? DecisionRaised;

    /// <summary>The call on the microphone, also when its app is switched off: who is calling goes with the recording.</summary>
    public DetectedCallSignal? LatestSignal
    {
        get
        {
            lock (_gate)
            {
                return _seenCall;
            }
        }
    }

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
        return KnownCall(captureProcesses, captureProcesses, cancellationToken);
    }

    // A call the app knows by itself. Added apps are the poll's alone: call mute and names never read them.
    // The call is chosen from the watched programs; a switched-off one still counts as a second call beside it.
    private DetectedCallSignal? KnownCall(
        IReadOnlyList<ActiveCaptureProcess> watched,
        IReadOnlyList<ActiveCaptureProcess> captureProcesses,
        CancellationToken cancellationToken)
    {
        if (watched.Count == 0)
        {
            return null;
        }

        DetectedCallSignal? trackedBrowser;
        DetectedCallSignal? declinedBrowser;
        lock (_gate)
        {
            trackedBrowser = _policy.ActiveTrackedBrowserCall;
            declinedBrowser = _policy.DeclinedBrowserCall;
        }

        var openWindows = _windowSource.GetVisibleWindows(captureProcesses, cancellationToken);
        var call = CallAppCatalog.MatchActiveCall(watched, openWindows, trackedBrowser, declinedBrowser);
        return call is null ? null : call with { SharesMicrophone = CallAppCatalog.HasSecondCall(captureProcesses, openWindows) };
    }

    private bool IsSwitchedOff(string? processName) =>
        CallAppCatalog.SwitchFor(processName) is { } id && _callAppsOff?.Invoke().Contains(id) == true;

    private List<AddedCallApp> AddedAppsOn() => [.. (_addedApps?.Invoke() ?? []).Where(app => !app.IsOff)];

    /// <summary>The added apps on the microphone, directly or through a helper of theirs.</summary>
    private List<DetectedCallSignal> AddedCalls(IReadOnlyList<ActiveCaptureProcess> holders)
    {
        var added = AddedAppsOn();
        var calls = new List<DetectedCallSignal>();
        if (added.Count == 0 || _programs is null)
        {
            _holders.Clear();
            return calls;
        }

        foreach (var gone in _holders.Keys.Where(id => !holders.Any(holder => holder.ProcessId == id)).ToArray())
        {
            _holders.Remove(gone);
        }

        foreach (var holder in holders)
        {
            if (!_holders.TryGetValue(holder.ProcessId, out var identities))
            {
                _holders[holder.ProcessId] = identities = _programs.Read(holder.ProcessId) is { } program
                    ? [.. AddedCallApp.SelfAndOwners(program, _programs, _windowsFolder)
                        .Select(owner => AddedCallApp.From(owner).Identity)]
                    : [];
            }

            if (added.FirstOrDefault(app => identities.Contains(app.Identity, StringComparer.OrdinalIgnoreCase)) is { } match)
            {
                calls.Add(new DetectedCallSignal(
                    match.Name,
                    holder.ProcessName,
                    IsBrowser: false,
                    holder.ProcessId,
                    holder.HasAudioSignal,
                    IsAlwaysAsks: true,
                    CallingRoomKey: match.Identity,
                    IsMicrophoneOnly: true) { IsAddedApp = true });
            }
        }

        return calls;
    }

    /// <summary>
    /// A held microphone or a meeting page is also the screen before joining. Where that matters, the call counts
    /// as microphone only until its leave button is seen: Teams before it starts by itself, and Teams or a browser
    /// call before a hand-started recording takes it up.
    /// </summary>
    private DetectedCallSignal? RequireLeaveButton(
        DetectedCallSignal? call,
        MeetingCallDetectionMode mode,
        bool isRecording,
        CancellationToken cancellationToken)
    {
        if (call is null)
        {
            ForgetLeaveButton();
            return null;
        }

        // A button seen, or still being read, counts for this call only: another one in between ends it.
        var key = $"{(call.IsTeamsApp ? 0 : call.ProcessId)}:{call.AppName}:{call.CallingRoomKey}";
        if (_buttonSought is { } sought && sought.Call != key)
        {
            ForgetLeaveButton();
        }

        bool awaited;
        bool declined;
        lock (_gate)
        {
            awaited = _policy.AwaitsCallAfterHandStart(_timeProvider.GetUtcNow());
            declined = _policy.IsDeclined(call);
        }

        // The Zoom and Slack apps are proven by their call window; a call that could not be taken up is not read.
        var needed = isRecording
            ? awaited && call is { IsMicrophoneOnly: false, IsAlwaysAsks: false, SharesMicrophone: false } &&
                (call.IsBrowser || call.AppName is not ("Zoom" or "Slack"))
            : mode == MeetingCallDetectionMode.AutoStart && call.AppName == "Microsoft Teams";
        if (!needed)
        {
            return call;
        }

        TakeButtonAnswer();
        var now = _timeProvider.GetUtcNow();
        // A declined call cannot start, so it is not read.
        if (!declined && _joinedCall != key && _buttonRead is null && _showsLeaveButton is not null &&
            now >= _nextButtonReadUtc)
        {
            _buttonSought ??= (key, now);
            _nextButtonReadUtc = now +
                (now - _buttonSought.Value.Since >= ButtonSlowAfter ? SlowButtonReadInterval : ButtonReadInterval);
            // Never waited for: a call app that does not answer holds up no poll, and no second read starts.
            _buttonRead = (key, _showsLeaveButton(call, cancellationToken));
            TakeButtonAnswer();
        }

        return _joinedCall == key ? call : call with { IsMicrophoneOnly = true };
    }

    private void ForgetLeaveButton()
    {
        _joinedCall = null;
        _buttonRead = null;
        _buttonSought = null;
        _nextButtonReadUtc = default;
    }

    private void TakeButtonAnswer()
    {
        if (_buttonRead is { Answer.IsCompleted: true } read)
        {
            _buttonRead = null;
            if (read.Answer.IsCompletedSuccessfully && read.Answer.Result)
            {
                _joinedCall = read.Call;
            }
        }
    }

    /// <summary>Evaluates an explicit signal through the policy gate, used by synthetic UI UAT hooks.</summary>
    internal CallDetectionDecision EvaluateSignalForUat(MeetingCallDetectionMode mode, DetectedCallSignal? signal)
    {
        CallDetectionDecision decision;
        lock (_gate)
        {
            _latestSignal = _seenCall = signal;
            decision = _policy.Evaluate(
                _timeProvider.GetUtcNow(),
                mode,
                signal,
                _isMeetingRecording(),
                _isDictationActive(),
                hasRecentCaptureAudio: signal?.HasAudioSignal ?? false);
        }

        if (decision.Action != CallDetectionActionKind.None)
        {
            DecisionRaised?.Invoke(decision);
        }

        return decision;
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
            _policy.NotifyAskDismissed(_latestSignal, _timeProvider.GetUtcNow());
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
                ForgetLeaveButton();
                _holders.Clear();
                CallDetectionDecision offDecision;
                lock (_gate)
                {
                    _latestSignal = _seenCall = null;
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
                    _latestSignal = _seenCall = null;
                    return;
                }
            }

            var holders = await _captureSource.GetActiveCaptureProcessesAsync(cancellationToken).ConfigureAwait(false);
            // Call mute and names still find a switched-off app's call (ProbeActiveCallAsync): the switch is about
            // being asked and about starting, not about a recording the person made.
            var watched = holders.Where(holder => !IsSwitchedOff(holder.ProcessName)).ToList();
            var signal = RequireLeaveButton(KnownCall(watched, holders, cancellationToken), mode, isRecording, cancellationToken);
            var seen = watched.Count < holders.Count ? KnownCall(holders, holders, cancellationToken) : null;
            var addedCalls = AddedCalls(holders);
            var recentMeetingAudio = _hasRecentMeetingAudio?.Invoke() ?? false;
            var withdrawCountdown = false;
            CallDetectionDecision decision;
            lock (_gate)
            {
                // The switches and the list are read again here: an app turned off or removed while this poll ran
                // is not offered by it.
                if (IsSwitchedOff(signal?.ProcessName))
                {
                    signal = null;
                }

                var added = AddedAppsOn();
                bool Listed(string? identity) =>
                    added.Any(app => string.Equals(app.Identity, identity, StringComparison.OrdinalIgnoreCase));
                if (_policy.FollowedAddedApp is { } removed
                    ? !Listed(removed)
                    : IsSwitchedOff(_policy.FollowedCall?.ProcessName))
                {
                    withdrawCountdown = _policy.ForgetFollowedCall();
                }

                // An added app being recorded stays the call while it holds the microphone. Otherwise a known call wins.
                var followed = _policy.FollowedAddedApp;
                addedCalls.RemoveAll(call => !Listed(call.CallingRoomKey));
                // A dismissed added app does not stand in the way of another one.
                signal = addedCalls.Find(call => call.CallingRoomKey == followed) ?? signal ??
                    addedCalls.Find(call => !_policy.IsDeclined(call)) ?? addedCalls.FirstOrDefault();
                var hasRecentAudio = (signal?.HasAudioSignal ?? false) || recentMeetingAudio;
                _latestSignal = signal;
                _seenCall = seen ?? signal;
                decision = _policy.Evaluate(
                    _timeProvider.GetUtcNow(),
                    mode,
                    signal,
                    isRecording,
                    _isDictationActive(),
                    hasRecentAudio,
                    _callSoundHeardAtUtc?.Invoke());
            }

            if (withdrawCountdown)
            {
                DecisionRaised?.Invoke(new CallDetectionDecision(CallDetectionActionKind.DismissEndCountdown));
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
