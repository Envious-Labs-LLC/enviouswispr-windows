using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Services.Meetings;

/// <summary>
/// Bounded fail-open reader inspecting active call UI controls (UI Automation) and optional
/// per-process capture session mute state. Any error, timeout, or ambiguity returns
/// <see cref="CallSelfMuteReading.Unavailable"/> so the microphone is never silenced silently.
/// </summary>
public sealed class WindowsCallMuteReader : ICallMuteReader
{
    private const string UatEnvironmentVariable = "ENVIOUSWISPR_UAT_MEETING_MUTE";
    private const int MaxUiaNodesVisited = 400;
    private const int MaxUiaDepth = 9;
    private static readonly TimeSpan LiveReadBudget = TimeSpan.FromMilliseconds(220);

    private readonly ICaptureSessionMuteProbe? _captureMuteProbe;
    private readonly TimeProvider _timeProvider;
    private int _staReadInFlight;

    public WindowsCallMuteReader(
        ICaptureSessionMuteProbe? captureMuteProbe = null,
        TimeProvider? timeProvider = null)
    {
        _captureMuteProbe = captureMuteProbe;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<CallSelfMuteReading> ReadSelfMuteAsync(
        DetectedCallSignal? activeCall,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = _timeProvider.GetUtcNow();
        if (TryReadUatOverride(activeCall?.AppName, nowUtc, out var uatReading))
        {
            return uatReading;
        }

        if (activeCall is null || !OperatingSystem.IsWindows())
        {
            return CallSelfMuteReading.Unavailable(activeCall?.AppName, nowUtc);
        }

        if (activeCall.IsBrowser && activeCall.HasCrossWindowAmbiguity)
        {
            return CallSelfMuteReading.Unavailable(activeCall.AppName, nowUtc);
        }

        var uiaState = await ReadViaUiAutomationAsync(activeCall, cancellationToken).ConfigureAwait(false);
        if (uiaState != CallSelfMuteState.Unknown)
        {
            return new CallSelfMuteReading(uiaState, activeCall.AppName, _timeProvider.GetUtcNow(), CanSeeMuteState: true);
        }

        // Only treat per-app WASAPI capture mute == true as Muted (unmuted WASAPI cannot distinguish internal DSP mute).
        if (!activeCall.IsBrowser && _captureMuteProbe is not null)
        {
            try
            {
                var sessionMuted = await _captureMuteProbe
                    .TryReadProcessCaptureMuteAsync(activeCall.ProcessId, cancellationToken)
                    .ConfigureAwait(false);
                if (sessionMuted == true)
                {
                    return new CallSelfMuteReading(
                        CallSelfMuteState.Muted,
                        activeCall.AppName,
                        _timeProvider.GetUtcNow(),
                        CanSeeMuteState: true);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
            }
        }

        return CallSelfMuteReading.Unavailable(activeCall.AppName, _timeProvider.GetUtcNow());
    }

    public static bool TryReadUatOverride(
        string? appName,
        DateTimeOffset nowUtc,
        out CallSelfMuteReading reading)
    {
        var raw = Environment.GetEnvironmentVariable(UatEnvironmentVariable)?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            reading = default!;
            return false;
        }

        var resolvedApp = string.IsNullOrWhiteSpace(appName) ? "Zoom" : appName.Trim();
        if (string.Equals(raw, "muted", StringComparison.OrdinalIgnoreCase))
        {
            reading = new CallSelfMuteReading(CallSelfMuteState.Muted, resolvedApp, nowUtc, CanSeeMuteState: true);
            return true;
        }

        if (string.Equals(raw, "unmuted", StringComparison.OrdinalIgnoreCase))
        {
            reading = new CallSelfMuteReading(CallSelfMuteState.Unmuted, resolvedApp, nowUtc, CanSeeMuteState: true);
            return true;
        }

        if (string.Equals(raw, "cannot-see", StringComparison.OrdinalIgnoreCase))
        {
            reading = CallSelfMuteReading.Unavailable(resolvedApp, nowUtc);
            return true;
        }

        reading = default!;
        return false;
    }

    /// <summary>
    /// Classifies an accessible button label strictly; ignores ambiguous, participant-targeting,
    /// deafen, or system-speaker controls so unknown labels always fail open.
    /// </summary>
    public static CallSelfMuteState ClassifyControlLabel(string? controlName)
    {
        if (string.IsNullOrWhiteSpace(controlName))
        {
            return CallSelfMuteState.Unknown;
        }

        var normalized = StripTrailingShortcutHint(controlName);
        if (string.IsNullOrEmpty(normalized))
        {
            return CallSelfMuteState.Unknown;
        }

        if (ContainsIgnoreCase(normalized, "everyone") ||
            ContainsIgnoreCase(normalized, "all") ||
            ContainsIgnoreCase(normalized, "participant") ||
            ContainsIgnoreCase(normalized, "deafen") ||
            ContainsIgnoreCase(normalized, "ask to") ||
            ContainsIgnoreCase(normalized, "speaker") ||
            ContainsIgnoreCase(normalized, "tab") ||
            ContainsIgnoreCase(normalized, "site"))
        {
            return CallSelfMuteState.Unknown;
        }

        if (EqualsAny(
                normalized,
                "unmute",
                "unmute mic",
                "unmute my mic",
                "unmute microphone",
                "unmute my microphone",
                "unmute my audio",
                "unmute audio",
                "turn on microphone",
                "microphone off",
                "microphone is muted",
                "audio is muted"))
        {
            return CallSelfMuteState.Muted;
        }

        if (EqualsAny(
                normalized,
                "mute",
                "mute mic",
                "mute my mic",
                "mute microphone",
                "mute my microphone",
                "mute my audio",
                "mute audio",
                "turn off microphone",
                "microphone on"))
        {
            return CallSelfMuteState.Unmuted;
        }

        return CallSelfMuteState.Unknown;
    }

    /// <summary>
    /// Evaluates accessible controls collected from a single window; browser windows require live
    /// hangup/leave evidence and reject pre-join lobby screens so background calls are never muted.
    /// </summary>
    public static CallSelfMuteState EvaluateWindowControls(
        bool isBrowserWindow,
        IEnumerable<(bool IsButtonOrCheckBox, string? Label)> controls)
    {
        ArgumentNullException.ThrowIfNull(controls);

        var foundState = CallSelfMuteState.Unknown;
        var matchCount = 0;
        var hasActiveLeaveControl = false;
        var hasPreJoinControl = false;

        foreach (var (isButtonOrCheckBox, label) in controls)
        {
            if (!isButtonOrCheckBox || string.IsNullOrWhiteSpace(label))
            {
                continue;
            }

            if (isBrowserWindow)
            {
                if (IsBrowserPreJoinLabel(label))
                {
                    hasPreJoinControl = true;
                }
                else if (IsBrowserLeaveCallLabel(label))
                {
                    hasActiveLeaveControl = true;
                }
            }

            var labelState = ClassifyControlLabel(label);
            if (labelState != CallSelfMuteState.Unknown)
            {
                matchCount++;
                if (foundState == CallSelfMuteState.Unknown)
                {
                    foundState = labelState;
                }
                else if (foundState != labelState || matchCount > 2)
                {
                    return CallSelfMuteState.Unknown;
                }
            }
        }

        if (isBrowserWindow && (hasPreJoinControl || !hasActiveLeaveControl))
        {
            return CallSelfMuteState.Unknown;
        }

        return foundState;
    }

    private static bool IsBrowserLeaveCallLabel(string label)
    {
        var normalized = StripTrailingShortcutHint(label);
        return EqualsAny(
            normalized,
            "leave",
            "leave call",
            "leave meeting",
            "leave huddle",
            "leave room",
            "hang up",
            "end call",
            "disconnect");
    }

    private static bool IsBrowserPreJoinLabel(string label)
    {
        var normalized = StripTrailingShortcutHint(label);
        return EqualsAny(
            normalized,
            "join now",
            "ask to join",
            "join meeting",
            "join call",
            "enter waiting room");
    }

    private async Task<CallSelfMuteState> ReadViaUiAutomationAsync(
        DetectedCallSignal activeCall,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested ||
            Interlocked.CompareExchange(ref _staReadInFlight, 1, 0) != 0)
        {
            return CallSelfMuteState.Unknown;
        }

        var tcs = new TaskCompletionSource<CallSelfMuteState>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(LiveReadBudget);
        var budgetToken = budgetCts.Token;

        var thread = new Thread(() =>
        {
            try
            {
                tcs.TrySetResult(InspectCallWindowsOnSta(activeCall, budgetToken));
            }
            catch
            {
                tcs.TrySetResult(CallSelfMuteState.Unknown);
            }
            finally
            {
                Interlocked.Exchange(ref _staReadInFlight, 0);
            }
        })
        {
            IsBackground = true,
            Name = "EnviousWispr-CallMuteReader",
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        try
        {
            thread.Start();
        }
        catch
        {
            Interlocked.Exchange(ref _staReadInFlight, 0);
            return CallSelfMuteState.Unknown;
        }

        try
        {
            return await tcs.Task.WaitAsync(LiveReadBudget + TimeSpan.FromMilliseconds(40), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            return CallSelfMuteState.Unknown;
        }
    }

    private static CallSelfMuteState InspectCallWindowsOnSta(
        DetectedCallSignal activeCall,
        CancellationToken cancellationToken)
    {
        var candidates = FindMatchingCallWindowHandles(activeCall);
        if (candidates.Count == 0)
        {
            return CallSelfMuteState.Unknown;
        }

        var observed = CallSelfMuteState.Unknown;
        var verifiedWindowCount = 0;
        var deadlineTicks = Stopwatch.GetTimestamp() +
            (long)(LiveReadBudget.TotalSeconds * Stopwatch.Frequency);

        foreach (var hwnd in candidates)
        {
            if (cancellationToken.IsCancellationRequested || Stopwatch.GetTimestamp() >= deadlineTicks)
            {
                return CallSelfMuteState.Unknown;
            }

            var windowState = InspectSingleWindowBfs(hwnd, activeCall.IsBrowser, deadlineTicks, cancellationToken);
            if (windowState == CallSelfMuteState.Unknown)
            {
                continue;
            }

            verifiedWindowCount++;
            if (activeCall.IsBrowser && verifiedWindowCount > 1)
            {
                // Ambiguous multiple live browser call windows: fail open rather than guessing.
                return CallSelfMuteState.Unknown;
            }

            if (observed == CallSelfMuteState.Unknown)
            {
                observed = windowState;
            }
            else if (observed != windowState)
            {
                // Conflicting states across windows must fail open.
                return CallSelfMuteState.Unknown;
            }
        }

        return observed;
    }

    private static CallSelfMuteState InspectSingleWindowBfs(
        IntPtr hwnd,
        bool isBrowserWindow,
        long deadlineTicks,
        CancellationToken cancellationToken)
    {
        AutomationElement? root;
        try
        {
            root = AutomationElement.FromHandle(hwnd);
        }
        catch
        {
            return CallSelfMuteState.Unknown;
        }

        if (root is null)
        {
            return CallSelfMuteState.Unknown;
        }

        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;
        var controls = new List<(bool IsButtonOrCheckBox, string? Label)>(64);

        while (queue.Count > 0 && visited < MaxUiaNodesVisited)
        {
            if (cancellationToken.IsCancellationRequested ||
                ((visited & 15) == 0 && Stopwatch.GetTimestamp() >= deadlineTicks))
            {
                return CallSelfMuteState.Unknown;
            }

            var (current, depth) = queue.Dequeue();
            visited++;

            try
            {
                var controlType = current.Current.ControlType;
                var isButtonOrCheckBox = controlType == ControlType.Button || controlType == ControlType.CheckBox;
                if (isButtonOrCheckBox)
                {
                    controls.Add((true, current.Current.Name));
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
            catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException)
            {
            }
        }

        return EvaluateWindowControls(isBrowserWindow, controls);
    }

    private static List<IntPtr> FindMatchingCallWindowHandles(DetectedCallSignal activeCall)
    {
        var exactPidResults = new List<IntPtr>();
        var fallbackResults = new List<IntPtr>();
        var processNames = new Dictionary<int, string>();
        var currentPid = Environment.ProcessId;

        _ = NativeMethods.EnumWindows((hwnd, lParam) =>
        {
            _ = lParam;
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
                rawPid == (uint)currentPid)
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
            var pid = unchecked((int)rawPid);
            var processName = CallAppCatalog.NormalizeProcessName(ResolveProcessName(pid, processNames));

            if (activeCall.IsBrowser)
            {
                if (string.Equals(processName, activeCall.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(CallAppCatalog.ClassifyBrowserWindowTitle(title), activeCall.AppName, StringComparison.Ordinal))
                {
                    if (activeCall.ProcessId > 0 && pid == activeCall.ProcessId)
                    {
                        exactPidResults.Add(hwnd);
                    }
                    else
                    {
                        fallbackResults.Add(hwnd);
                    }
                }

                return true;
            }

            if (activeCall.ProcessId > 0 && pid == activeCall.ProcessId)
            {
                exactPidResults.Add(hwnd);
            }
            else if (string.Equals(processName, activeCall.ProcessName, StringComparison.OrdinalIgnoreCase) ||
                     (CallAppCatalog.ClassifyProcess(processName, out var friendlyName) == CallAppRole.CallApp &&
                      string.Equals(friendlyName, activeCall.AppName, StringComparison.Ordinal)))
            {
                fallbackResults.Add(hwnd);
            }

            return true;
        }, IntPtr.Zero);

        return exactPidResults.Count > 0 ? exactPidResults : fallbackResults;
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

    private static string StripTrailingShortcutHint(string input)
    {
        var trimmed = input.Trim();
        var openParen = trimmed.LastIndexOf('(');
        if (openParen > 0 && trimmed.EndsWith(')'))
        {
            trimmed = trimmed[..openParen].TrimEnd();
        }

        var commaIndex = trimmed.IndexOf(',', StringComparison.Ordinal);
        if (commaIndex > 0)
        {
            var prefix = trimmed[..commaIndex].Trim();
            if (prefix.Length > 0)
            {
                trimmed = prefix;
            }
        }

        return trimmed;
    }

    private static bool EqualsAny(string value, params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.Equals(value, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsIgnoreCase(string haystack, string needle) =>
        haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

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
