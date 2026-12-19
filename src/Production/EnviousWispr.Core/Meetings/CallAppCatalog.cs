namespace EnviousWispr.Core.Meetings;

public enum CallAppRole
{
    Ignore = 0,
    CallApp = 1,
    Browser = 2,
}

public sealed record ActiveCaptureProcess(
    int ProcessId,
    string ProcessName,
    bool HasAudioSignal = true);

public sealed record OpenWindowInfo(
    int ProcessId,
    string ProcessName,
    string Title);

public sealed record DetectedCallSignal(
    string AppName,
    string ProcessName,
    bool IsBrowser,
    int ProcessId,
    bool HasAudioSignal = true,
    bool IsExactProcessMatch = true,
    bool HasCrossWindowAmbiguity = false);

public interface ICaptureSessionSource
{
    Task<IReadOnlyList<ActiveCaptureProcess>> GetActiveCaptureProcessesAsync(
        CancellationToken cancellationToken = default);
}

public interface ICallSignalSource
{
    Task<DetectedCallSignal?> ProbeActiveCallAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Pure catalog recognizing Windows native conferencing apps and active browser call tabs.
/// Standalone audio tools, screen recorders, bare landing pages, and EnviousWispr itself never count as calls.
/// </summary>
public static class CallAppCatalog
{
    private static readonly Dictionary<string, string> NativeCallProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zoom"] = "Zoom",
        ["cpthost"] = "Zoom",
        ["ms-teams"] = "Microsoft Teams",
        ["teams"] = "Microsoft Teams",
        ["slack"] = "Slack",
        ["ciscocollabhost"] = "Webex",
        ["webex"] = "Webex",
        ["atmgr"] = "Webex",
        ["discord"] = "Discord",
        ["discordptb"] = "Discord",
        ["discordcanary"] = "Discord",
    };

    private static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome",
        "msedge",
        "brave",
        "firefox",
        "opera",
        "vivaldi",
        "arc",
        "chromium",
        "waterfox",
    };

    public static CallAppRole ClassifyProcess(string? processName, out string? friendlyAppName)
    {
        friendlyAppName = null;
        var normalized = NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(normalized))
        {
            return CallAppRole.Ignore;
        }

        if (NativeCallProcessNames.TryGetValue(normalized, out var callApp))
        {
            friendlyAppName = callApp;
            return CallAppRole.CallApp;
        }

        if (BrowserProcessNames.Contains(normalized))
        {
            return CallAppRole.Browser;
        }

        return CallAppRole.Ignore;
    }

    public static string? ClassifyBrowserWindowTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var trimmed = title.Trim();
        if (IsActiveGoogleMeetTitle(trimmed))
        {
            return "Google Meet";
        }

        if (IsActiveTeamsTitle(trimmed))
        {
            return "Microsoft Teams";
        }

        if (ContainsIgnoreCase(trimmed, "zoom.us/wc") ||
            ContainsIgnoreCase(trimmed, "zoom.us/j") ||
            ContainsIgnoreCase(trimmed, "zoom meeting") ||
            ContainsIgnoreCase(trimmed, "zoom workplace"))
        {
            return "Zoom";
        }

        if (ContainsIgnoreCase(trimmed, "webex.com") ||
            ContainsIgnoreCase(trimmed, "cisco webex meeting") ||
            ContainsIgnoreCase(trimmed, "webex meeting"))
        {
            return "Webex";
        }

        if (ContainsIgnoreCase(trimmed, "slack") && ContainsIgnoreCase(trimmed, "huddle"))
        {
            return "Slack";
        }

        return null;
    }

    /// <summary>
    /// Selects the highest-confidence active call from WASAPI capture sessions and visible browser windows.
    /// Native call apps win over browser tabs when both are open, matching macOS call-detection priority.
    /// Preserves an ongoing tracked browser call across transient tab switches while that browser still holds the mic.
    /// </summary>
    public static DetectedCallSignal? MatchActiveCall(
        IReadOnlyList<ActiveCaptureProcess> captureProcesses,
        IReadOnlyList<OpenWindowInfo> openWindows,
        DetectedCallSignal? activeTrackedBrowserCall = null)
    {
        ArgumentNullException.ThrowIfNull(captureProcesses);
        ArgumentNullException.ThrowIfNull(openWindows);

        var browserCaptures = new List<(ActiveCaptureProcess Capture, string Normalized)>();
        foreach (var capture in captureProcesses)
        {
            var normalized = NormalizeProcessName(capture.ProcessName);
            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            var role = ClassifyProcess(normalized, out var friendlyName);
            if (role == CallAppRole.CallApp && friendlyName is not null)
            {
                return new DetectedCallSignal(
                    friendlyName,
                    normalized,
                    IsBrowser: false,
                    capture.ProcessId,
                    capture.HasAudioSignal,
                    IsExactProcessMatch: true,
                    HasCrossWindowAmbiguity: false);
            }

            if (role == CallAppRole.Browser)
            {
                browserCaptures.Add((capture, normalized));
            }
        }

        if (browserCaptures.Count == 0)
        {
            return null;
        }

        // First pass: prefer exact-PID match between capture session and call window.
        foreach (var (capture, normalized) in browserCaptures)
        {
            var sameBrowserWindows = openWindows.Where(w =>
                string.Equals(NormalizeProcessName(w.ProcessName), normalized, StringComparison.OrdinalIgnoreCase)).ToList();
            var samePidWindows = openWindows.Where(w => w.ProcessId == capture.ProcessId).ToList();
            foreach (var window in samePidWindows)
            {
                var webCallApp = ClassifyBrowserWindowTitle(window.Title);
                if (webCallApp is not null)
                {
                    var ambiguous = samePidWindows.Count > 1 ||
                                    sameBrowserWindows.Count > 1 ||
                                    !IsDefiniteInCallWindowTitle(window.Title);
                    return new DetectedCallSignal(
                        webCallApp,
                        normalized,
                        IsBrowser: true,
                        capture.ProcessId,
                        capture.HasAudioSignal,
                        IsExactProcessMatch: true,
                        HasCrossWindowAmbiguity: ambiguous);
                }
            }
        }

        // Second pass: if tracking an active browser call, preserve it across tab switches as long as
        // that browser capture PID (or sole matching browser capture) still holds the microphone.
        if (activeTrackedBrowserCall is { IsBrowser: true })
        {
            foreach (var (capture, normalized) in browserCaptures)
            {
                if (capture.ProcessId == activeTrackedBrowserCall.ProcessId ||
                    (string.Equals(normalized, activeTrackedBrowserCall.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                     browserCaptures.Count(c => string.Equals(c.Normalized, normalized, StringComparison.OrdinalIgnoreCase)) == 1))
                {
                    return activeTrackedBrowserCall with
                    {
                        ProcessId = capture.ProcessId,
                        HasAudioSignal = capture.HasAudioSignal,
                    };
                }
            }
        }

        // Third pass: multi-process browsers (Chrome/Edge audio service utility child PID != browser window PID).
        foreach (var (capture, normalized) in browserCaptures)
        {
            var sameBrowserCaptures = browserCaptures.Count(c =>
                string.Equals(c.Normalized, normalized, StringComparison.OrdinalIgnoreCase));
            var sameBrowserWindows = openWindows.Where(w =>
                string.Equals(NormalizeProcessName(w.ProcessName), normalized, StringComparison.OrdinalIgnoreCase)).ToList();
            var matchingApps = new List<string>();
            foreach (var window in sameBrowserWindows)
            {
                var webCallApp = ClassifyBrowserWindowTitle(window.Title);
                if (webCallApp is not null)
                {
                    matchingApps.Add(webCallApp);
                }
            }

            if (matchingApps.Count == 0)
            {
                continue;
            }

            // Ambiguous if multiple browser capture PIDs exist, multiple browser windows are open,
            // different call apps match simultaneously, or the title isn't an explicit live call view.
            var ambiguous = sameBrowserCaptures > 1 ||
                            sameBrowserWindows.Count > 1 ||
                            matchingApps.Distinct(StringComparer.Ordinal).Count() > 1 ||
                            !sameBrowserWindows.Any(w => ClassifyBrowserWindowTitle(w.Title) is not null && IsDefiniteInCallWindowTitle(w.Title));
            return new DetectedCallSignal(
                matchingApps[0],
                normalized,
                IsBrowser: true,
                capture.ProcessId,
                capture.HasAudioSignal,
                IsExactProcessMatch: false,
                HasCrossWindowAmbiguity: ambiguous);
        }

        return null;
    }

    public static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return string.Empty;
        }

        var trimmed = processName.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }

    private static bool IsActiveGoogleMeetTitle(string trimmed)
    {
        if (trimmed.StartsWith("Meet - ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Meet: ", StringComparison.OrdinalIgnoreCase) ||
            ContainsIgnoreCase(trimmed, "- meet.google.com") ||
            ContainsIgnoreCase(trimmed, " - Google Meet") ||
            ContainsIgnoreCase(trimmed, "| Google Meet"))
        {
            return true;
        }

        const string host = "meet.google.com/";
        var idx = trimmed.IndexOf(host, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var after = trimmed[(idx + host.Length)..].Trim();
            if (after.Length >= 3 && !after.StartsWith("landing", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsActiveTeamsTitle(string trimmed)
    {
        if (trimmed.StartsWith("Chat |", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Activity |", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Calendar |", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Assignments |", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Files |", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Teams |", StringComparison.OrdinalIgnoreCase) ||
            ContainsIgnoreCase(trimmed, "| Chat ") ||
            trimmed.StartsWith("Microsoft Teams - ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ContainsIgnoreCase(trimmed, "teams.microsoft.com/l/meetup") ||
            ContainsIgnoreCase(trimmed, "teams.live.com/l/meetup") ||
            trimmed.StartsWith("Call | Microsoft Teams", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Call - Microsoft Teams", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (ContainsIgnoreCase(trimmed, "teams.microsoft.com") ||
            ContainsIgnoreCase(trimmed, "teams.live.com"))
        {
            return true;
        }

        return ContainsIgnoreCase(trimmed, "microsoft teams") &&
               (ContainsIgnoreCase(trimmed, "call") || ContainsIgnoreCase(trimmed, "meeting"));
    }

    private static bool IsDefiniteInCallWindowTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var trimmed = title.Trim();
        return IsActiveGoogleMeetTitle(trimmed) ||
               trimmed.StartsWith("Call | Microsoft Teams", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Call - Microsoft Teams", StringComparison.OrdinalIgnoreCase) ||
               ContainsIgnoreCase(trimmed, "teams.microsoft.com/l/meetup") ||
               ContainsIgnoreCase(trimmed, "teams.live.com/l/meetup") ||
               (ContainsIgnoreCase(trimmed, "microsoft teams") &&
                (ContainsIgnoreCase(trimmed, "call") || ContainsIgnoreCase(trimmed, "meeting"))) ||
               ContainsIgnoreCase(trimmed, "zoom.us/wc") ||
               ContainsIgnoreCase(trimmed, "zoom.us/j") ||
               ContainsIgnoreCase(trimmed, "zoom meeting") ||
               ContainsIgnoreCase(trimmed, "zoom workplace") ||
               ContainsIgnoreCase(trimmed, "cisco webex meeting") ||
               ContainsIgnoreCase(trimmed, "webex meeting") ||
               (ContainsIgnoreCase(trimmed, "slack") && ContainsIgnoreCase(trimmed, "huddle"));
    }

    private static bool ContainsIgnoreCase(string haystack, string needle) =>
        haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
