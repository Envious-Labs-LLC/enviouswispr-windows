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
    bool HasAudioSignal = true);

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
/// Standalone audio tools, screen recorders, and EnviousWispr itself never count as calls.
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
        if (ContainsIgnoreCase(trimmed, "meet.google.com") ||
            ContainsIgnoreCase(trimmed, "google meet") ||
            trimmed.StartsWith("Meet - ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Meet: ", StringComparison.OrdinalIgnoreCase))
        {
            return "Google Meet";
        }

        if (ContainsIgnoreCase(trimmed, "teams.microsoft.com") ||
            ContainsIgnoreCase(trimmed, "teams.live.com") ||
            ContainsIgnoreCase(trimmed, "microsoft teams"))
        {
            return "Microsoft Teams";
        }

        if (ContainsIgnoreCase(trimmed, "zoom.us") ||
            ContainsIgnoreCase(trimmed, "zoom meeting") ||
            ContainsIgnoreCase(trimmed, "zoom workplace"))
        {
            return "Zoom";
        }

        if (ContainsIgnoreCase(trimmed, "webex.com") ||
            ContainsIgnoreCase(trimmed, "cisco webex"))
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
    /// </summary>
    public static DetectedCallSignal? MatchActiveCall(
        IReadOnlyList<ActiveCaptureProcess> captureProcesses,
        IReadOnlyList<OpenWindowInfo> openWindows)
    {
        ArgumentNullException.ThrowIfNull(captureProcesses);
        ArgumentNullException.ThrowIfNull(openWindows);

        DetectedCallSignal? browserMatch = null;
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
                    capture.HasAudioSignal);
            }

            if (role != CallAppRole.Browser || browserMatch is not null)
            {
                continue;
            }

            foreach (var window in openWindows)
            {
                if (window.ProcessId != capture.ProcessId &&
                    !string.Equals(NormalizeProcessName(window.ProcessName), normalized, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var webCallApp = ClassifyBrowserWindowTitle(window.Title);
                if (webCallApp is not null)
                {
                    browserMatch = new DetectedCallSignal(
                        webCallApp,
                        normalized,
                        IsBrowser: true,
                        capture.ProcessId,
                        capture.HasAudioSignal);
                    break;
                }
            }
        }

        return browserMatch;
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

    private static bool ContainsIgnoreCase(string haystack, string needle) =>
        haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
