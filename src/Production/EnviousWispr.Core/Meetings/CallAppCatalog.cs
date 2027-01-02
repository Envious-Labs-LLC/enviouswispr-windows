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
    string Title,
    string? Url = null,
    bool ShowsSlackHuddle = false); // The page shows the button that leaves a Slack huddle.

public sealed record DetectedCallSignal(
    string AppName,
    string ProcessName,
    bool IsBrowser,
    int ProcessId,
    bool HasAudioSignal = true,
    bool IsExactProcessMatch = true,
    bool HasCrossWindowAmbiguity = false,
    bool IsAlwaysAsks = false,
    string? CallingRoomKey = null,
    bool IsMicrophoneOnly = false, // No proof of a joined call: offered, never started or taken up.
    bool SharesMicrophone = false) // A second program or call is live beside this one.
{
    /// <summary>The Teams app. It has more than one program, and a change between them is the same call.</summary>
    public bool IsTeamsApp => !IsBrowser && AppName == "Microsoft Teams";

    /// <summary>A program the person added. It is known by <see cref="CallingRoomKey"/> alone, and is only ever offered.</summary>
    public bool IsAddedApp { get; init; }
}

public sealed record BrowserCallMatch(
    string AppName,
    bool IsAlwaysAsks = false,
    string? RoomKey = null,
    bool IsDefiniteInCallView = false);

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
        // Teams calls from a child program since early 2026; its windows still belong to ms-teams.
        ["ms-teams_modulehost"] = "Microsoft Teams",
        ["slack"] = "Slack",
        ["ciscocollabhost"] = "Webex",
        ["webex"] = "Webex",
        ["atmgr"] = "Webex",
        ["discord"] = "Discord",
        ["discordptb"] = "Discord",
        ["discordcanary"] = "Discord",
    };

    public const string BrowserSwitch = "browser";

    /// <summary>The switches on the Call Apps tab, in order: one for each app, and one for every browser.</summary>
    public static IReadOnlyList<(string Id, string AppName)> Switches { get; } =
    [
        ("zoom", "Zoom"),
        ("teams", "Microsoft Teams"),
        ("slack", "Slack"),
        ("webex", "Webex"),
        ("discord", "Discord"),
        (BrowserSwitch, string.Empty),
    ];

    /// <summary>The switch a program on the microphone belongs to, or null when it has none.</summary>
    public static string? SwitchFor(string? processName) => ClassifyProcess(processName, out var app) switch
    {
        CallAppRole.Browser => BrowserSwitch,
        CallAppRole.CallApp => Switches.First(entry => entry.AppName == app).Id,
        _ => null,
    };

    private static readonly Dictionary<string, string> CallingSiteHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["voice.google.com"] = "Google Voice",
        ["app.hubspot.com"] = "HubSpot",
        ["app-eu1.hubspot.com"] = "HubSpot",
        ["app-na2.hubspot.com"] = "HubSpot",
        ["app-ap1.hubspot.com"] = "HubSpot",
        ["app-na3.hubspot.com"] = "HubSpot",
        ["web.outreach.io"] = "Outreach",
        ["sidebar.outreach.io"] = "Outreach",
        ["app.trellus.ai"] = "Trellus",
        ["app.nooks.in"] = "Nooks",
        ["app2.nooks.in"] = "Nooks",
        ["app.gohighlevel.com"] = "HighLevel",
        ["my.quo.com"] = "Quo",
        ["app.apollo.io"] = "Apollo",
        ["app.salesloft.com"] = "Salesloft",
        ["video.simplepractice.com"] = "SimplePractice",
        ["app.amplemarket.com"] = "Amplemarket",
        ["app.lemlist.com"] = "lemlist",
        ["telemost.yandex.ru"] = "Yandex Telemost",
        ["doxy.me"] = "doxy.me",
        ["app.justcall.io"] = "JustCall",
        ["salesdialer.justcall.io"] = "JustCall",
        ["dialpad.com"] = "Dialpad",
        ["workspace.aircall.io"] = "Aircall",
        ["app.intercom.com"] = "Intercom",
        ["app.ringover.com"] = "Ringover",
        ["orum.com"] = "Orum",
        ["app.close.com"] = "Close",
        ["pexip.me"] = "Pexip",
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

    // Zoom's meeting and webinar window titles in the languages its app ships, from the Mac app.
    private static readonly HashSet<string> ZoomMeetingWindowTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Zoom Meeting", "Reunión de Zoom", "Réunion Zoom", "Riunione Zoom", "Zoom ミーティング", "Zoom 회의",
        "Zoom-vergadering", "Spotkanie Zoom", "Reunião Zoom", "Конференция Zoom", "Zoom-möte", "Zoom Toplantısı",
        "Cuộc họp Zoom", "Zoom会议", "Zoom會議", "Zoom Webinar", "Zoom-Webinar", "Seminario web de Zoom",
        "Webinaire Zoom", "Webinar Zoom", "Zoom ウェビナー", "Zoom 웨비나", "Webinar w Zoomie", "Вебинар Zoom",
        "Zoom Web Semineri", "Hội thảo trực tuyến Zoom", "Zoom网络研讨会", "Zoom網路研討會",
    };

    // Zoom and Slack hold the microphone for tests and voice clips too, so their call window is the proof.
    // Discord shows none that is known. Teams and Webex are taken at the microphone's word.
    private static bool LacksCallWindow(string appName, IReadOnlyList<OpenWindowInfo> openWindows) =>
        appName switch
        {
            "Zoom" => !HasWindow(appName, openWindows, ZoomMeetingWindowTitles.Contains),
            "Slack" => !HasWindow(appName, openWindows, IsSlackHuddleTitle),
            "Discord" => true,
            _ => false,
        };

    private static bool HasWindow(string appName, IReadOnlyList<OpenWindowInfo> openWindows, Func<string, bool> isCallTitle) =>
        openWindows.Any(window =>
            ClassifyProcess(window.ProcessName, out var owner) == CallAppRole.CallApp &&
            owner == appName &&
            isCallTitle(window.Title.Trim()));

    private static bool IsSlackHuddleTitle(string title) =>
        title.Equals("Huddle", StringComparison.OrdinalIgnoreCase) ||
        (title.StartsWith("Huddle ", StringComparison.OrdinalIgnoreCase) &&
         !title.Contains(" (", StringComparison.Ordinal));

    public static IReadOnlyDictionary<string, string> CallingSiteHostsByDomain => CallingSiteHosts;

    /// <summary>A name that stands for a service the app knows.</summary>
    public static bool IsBuiltInName(string name) =>
        NativeCallProcessNames.Values.Concat(CallingSiteHosts.Values).Append("Google Meet").Append("Google Voice")
            .Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>The name the app itself gives a meeting it started from a detected call.</summary>
    public static string DetectedCallTitle(string appName) => $"{appName} call";

    /// <summary>True when the title is exactly such a name, so nobody has to have chosen it.</summary>
    public static bool IsDetectedCallTitle(string? title) =>
        NativeCallProcessNames.Values.Concat(CallingSiteHosts.Values).Append("Google Meet")
            .Any(app => string.Equals(title, DetectedCallTitle(app), StringComparison.Ordinal));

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

    public static string? ClassifyBrowserWindowTitle(string? title) =>
        ClassifyBrowserWindowTitleCore(title)?.AppName;

    /// <summary>
    /// A browser window Slack may have a huddle in: its title ends in "- Slack", before whatever the browser adds.
    /// The title alone proves nothing, as every Slack page has it.
    /// </summary>
    public static bool MayBeSlackHuddleWindow(string? title)
    {
        var trimmed = title?.Trim() ?? string.Empty;
        return trimmed.EndsWith(" - Slack", StringComparison.Ordinal) ||
               trimmed.Contains(" - Slack - ", StringComparison.Ordinal) ||
               trimmed.Contains(" - Slack " + (char)0x2014, StringComparison.Ordinal); // Firefox puts a long dash next.
    }

    public static BrowserCallMatch? ClassifyCallingSiteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        return CallingSiteHosts.TryGetValue(host, out var serviceName)
            ? new BrowserCallMatch(serviceName, IsAlwaysAsks: true, RoomKey: host, IsDefiniteInCallView: false)
            : null;
    }

    public static BrowserCallMatch? ClassifyBrowserWindow(OpenWindowInfo window)
    {
        ArgumentNullException.ThrowIfNull(window);
        // Slack on the web puts a huddle in a blank pop-up named after the channel, with no word of a huddle.
        if (window.ShowsSlackHuddle)
        {
            return new BrowserCallMatch("Slack", IsDefiniteInCallView: true);
        }

        if (!string.IsNullOrWhiteSpace(window.Url))
        {
            if (ClassifyCallingSiteUrl(window.Url) is { } callingSiteMatch)
            {
                return callingSiteMatch;
            }

            if (TryClassifyConferencingUrl(window.Url, window.Title, out var conferenceMatch))
            {
                return conferenceMatch;
            }

            // When a browser exposes a concrete URL that is neither a calling site nor a conference page,
            // do not fall back to generic window titles (e.g. www.hubspot.com/pricing).
            if (Uri.TryCreate(window.Url.Trim(), UriKind.Absolute, out _))
            {
                return null;
            }
        }

        return ClassifyBrowserWindowTitleCore(window.Title);
    }

    private static BrowserCallMatch? ClassifyBrowserWindowTitleCore(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var trimmed = title.Trim();
        if (IsActiveGoogleMeetTitle(trimmed))
        {
            return new BrowserCallMatch("Google Meet", IsDefiniteInCallView: IsDefiniteInCallWindowTitle(trimmed));
        }

        if (IsActiveTeamsTitle(trimmed))
        {
            return new BrowserCallMatch("Microsoft Teams", IsDefiniteInCallView: IsDefiniteInCallWindowTitle(trimmed));
        }

        if (ContainsIgnoreCase(trimmed, "zoom.us/wc") ||
            ContainsIgnoreCase(trimmed, "zoom.us/j") ||
            ContainsIgnoreCase(trimmed, "zoom meeting") ||
            ContainsIgnoreCase(trimmed, "zoom workplace"))
        {
            return new BrowserCallMatch("Zoom", IsDefiniteInCallView: IsDefiniteInCallWindowTitle(trimmed));
        }

        if (ContainsIgnoreCase(trimmed, "webex.com") ||
            ContainsIgnoreCase(trimmed, "cisco webex meeting") ||
            ContainsIgnoreCase(trimmed, "webex meeting"))
        {
            return new BrowserCallMatch("Webex", IsDefiniteInCallView: IsDefiniteInCallWindowTitle(trimmed));
        }

        if (ContainsIgnoreCase(trimmed, "slack") && ContainsIgnoreCase(trimmed, "huddle"))
        {
            return new BrowserCallMatch("Slack", IsDefiniteInCallView: IsDefiniteInCallWindowTitle(trimmed));
        }

        return TryClassifyCallingSiteTitle(trimmed);
    }

    private static bool TryClassifyConferencingUrl(string url, string? title, out BrowserCallMatch? match)
    {
        match = null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath;
        var lowerPath = path.ToLowerInvariant();
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (host == "meet.google.com")
        {
            var code = segments.Length == 1
                ? segments[0]
                : segments.Length == 2 && string.Equals(segments[0], "meet", StringComparison.OrdinalIgnoreCase)
                    ? segments[1]
                    : null;
            if (code is not null && IsGoogleMeetCode(code))
            {
                match = new BrowserCallMatch("Google Meet", RoomKey: code.ToLowerInvariant(), IsDefiniteInCallView: true);
                return true;
            }

            return false;
        }

        if (HostMatchesDomain(host, "zoom.us") || HostMatchesDomain(host, "zoomgov.com"))
        {
            if (segments.Length >= 2 &&
                (string.Equals(segments[0], "j", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(segments[0], "s", StringComparison.OrdinalIgnoreCase)) &&
                segments[1].All(char.IsAsciiDigit))
            {
                // Pre-join /j/<id> and /s/<id> launch pages are not proof an audio call has joined yet (#5458):
                // stay inconclusive unless an explicit in-call web view title is already shown.
                var definiteFromTitle = !string.IsNullOrWhiteSpace(title) &&
                    (ContainsIgnoreCase(title, "zoom.us/wc") ||
                     ContainsIgnoreCase(title, "zoom meeting") ||
                     ContainsIgnoreCase(title, "zoom workplace"));
                match = new BrowserCallMatch("Zoom", RoomKey: segments[1], IsDefiniteInCallView: definiteFromTitle);
                return true;
            }

            if (segments.Length >= 3 && string.Equals(segments[0], "wc", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(segments[1], "join", StringComparison.OrdinalIgnoreCase) && segments[2].All(char.IsAsciiDigit))
                {
                    match = new BrowserCallMatch("Zoom", RoomKey: segments[2], IsDefiniteInCallView: true);
                    return true;
                }

                if (segments[1].All(char.IsAsciiDigit) &&
                    (string.Equals(segments[2], "join", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(segments[2], "start", StringComparison.OrdinalIgnoreCase)))
                {
                    match = new BrowserCallMatch("Zoom", RoomKey: segments[1], IsDefiniteInCallView: true);
                    return true;
                }
            }

            return false;
        }

        if (host is "teams.live.com" or "teams.microsoft.com" or "teams.cloud.microsoft" or "gov.teams.microsoft.us" or "dod.teams.microsoft.us")
        {
            if (lowerPath.StartsWith("/l/meetup-join/", StringComparison.Ordinal) ||
                (lowerPath.StartsWith("/meet/", StringComparison.Ordinal) && segments.Length >= 2) ||
                (host == "teams.live.com" &&
                 string.Equals(lowerPath, "/light-meetings/launch", StringComparison.Ordinal) &&
                 ContainsIgnoreCase(uri.Query, "p=")))
            {
                match = new BrowserCallMatch("Microsoft Teams", RoomKey: host + lowerPath, IsDefiniteInCallView: true);
                return true;
            }

            return false;
        }

        if (HostMatchesDomain(host, "webex.com"))
        {
            var isMeeting = (lowerPath.StartsWith("/meet/", StringComparison.Ordinal) && segments.Length >= 2) ||
                            lowerPath.EndsWith("/j.php", StringComparison.Ordinal) ||
                            lowerPath.Contains("/wbxmjs/joinservice/", StringComparison.Ordinal) ||
                            lowerPath.Contains("/webappng/sites/", StringComparison.Ordinal);
            if (isMeeting)
            {
                match = new BrowserCallMatch("Webex", RoomKey: host + lowerPath, IsDefiniteInCallView: true);
                return true;
            }

            return false;
        }

        if (HostMatchesDomain(host, "slack.com") && lowerPath.Contains("/huddle/", StringComparison.Ordinal))
        {
            match = new BrowserCallMatch("Slack", RoomKey: lowerPath, IsDefiniteInCallView: true);
            return true;
        }

        return false;
    }

    private static BrowserCallMatch? TryClassifyCallingSiteTitle(string trimmed)
    {
        if (IsLikelyMarketingOrNonCallTitle(trimmed))
        {
            return null;
        }

        foreach (var entry in CallingSiteHosts)
        {
            if (ContainsHostToken(trimmed, entry.Key))
            {
                return new BrowserCallMatch(
                    entry.Value,
                    IsAlwaysAsks: true,
                    RoomKey: entry.Key,
                    IsDefiniteInCallView: false);
            }
        }

        if (ContainsIgnoreCase(trimmed, " - Google Voice") ||
            ContainsIgnoreCase(trimmed, " | Google Voice") ||
            string.Equals(trimmed, "Google Voice", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Google Voice -", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Google Voice |", StringComparison.OrdinalIgnoreCase))
        {
            return new BrowserCallMatch("Google Voice", IsAlwaysAsks: true, RoomKey: "voice.google.com");
        }

        if (ContainsIgnoreCase(trimmed, "Yandex Telemost"))
        {
            return new BrowserCallMatch("Yandex Telemost", IsAlwaysAsks: true, RoomKey: "telemost.yandex.ru");
        }

        if (ContainsIgnoreCase(trimmed, "doxy.me"))
        {
            return new BrowserCallMatch("doxy.me", IsAlwaysAsks: true, RoomKey: "doxy.me");
        }

        if (ContainsIgnoreCase(trimmed, "Aircall Workspace"))
        {
            return new BrowserCallMatch("Aircall", IsAlwaysAsks: true, RoomKey: "workspace.aircall.io");
        }

        if (ContainsIgnoreCase(trimmed, "HubSpot Calling") ||
            ContainsIgnoreCase(trimmed, "Calling | HubSpot"))
        {
            return new BrowserCallMatch("HubSpot", IsAlwaysAsks: true, RoomKey: "app.hubspot.com");
        }

        return null;
    }

    private static bool IsLikelyMarketingOrNonCallTitle(string trimmed) =>
        ContainsIgnoreCase(trimmed, "pricing") ||
        ContainsIgnoreCase(trimmed, "sign in") ||
        ContainsIgnoreCase(trimmed, "sign-in") ||
        ContainsIgnoreCase(trimmed, "sign up") ||
        ContainsIgnoreCase(trimmed, "log in") ||
        ContainsIgnoreCase(trimmed, "log-in") ||
        ContainsIgnoreCase(trimmed, "login") ||
        ContainsIgnoreCase(trimmed, "create account") ||
        ContainsIgnoreCase(trimmed, "documentation") ||
        ContainsIgnoreCase(trimmed, "help center") ||
        ContainsIgnoreCase(trimmed, "about ") ||
        ContainsIgnoreCase(trimmed, "blog") ||
        ContainsIgnoreCase(trimmed, "download ") ||
        ContainsIgnoreCase(trimmed, " - Google Search") ||
        ContainsIgnoreCase(trimmed, " - Search") ||
        ContainsIgnoreCase(trimmed, " - Bing") ||
        ContainsIgnoreCase(trimmed, " - DuckDuckGo");

    private static bool ContainsHostToken(string title, string host)
    {
        var searchFrom = 0;
        while (searchFrom < title.Length)
        {
            var idx = title.IndexOf(host, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            var startOk = idx == 0 || !IsHostChar(title[idx - 1]);
            var endIdx = idx + host.Length;
            var endOk = endIdx == title.Length || !IsHostChar(title[endIdx]);
            if (startOk && endOk)
            {
                return true;
            }

            searchFrom = idx + 1;
        }

        return false;
    }

    private static bool IsHostChar(char ch) =>
        char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-';

    private static bool HostMatchesDomain(string host, string domain) =>
        string.Equals(host, domain, StringComparison.Ordinal) ||
        host.EndsWith("." + domain, StringComparison.Ordinal);

    private static bool IsGoogleMeetCode(string segment)
    {
        if (segment.Length != 12 || segment[3] != '-' || segment[8] != '-')
        {
            return false;
        }

        for (var i = 0; i < segment.Length; i++)
        {
            if (i is 3 or 8)
            {
                continue;
            }

            if (segment[i] is < 'a' or > 'z')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Selects the highest-confidence active call from WASAPI capture sessions and visible browser windows.
    /// Native call apps win over browser tabs when both are open, matching macOS call-detection priority.
    /// Preserves an ongoing tracked browser call across transient tab switches while that browser still holds the mic.
    /// </summary>
    public static DetectedCallSignal? MatchActiveCall(
        IReadOnlyList<ActiveCaptureProcess> captureProcesses,
        IReadOnlyList<OpenWindowInfo> openWindows,
        DetectedCallSignal? activeTrackedBrowserCall = null,
        DetectedCallSignal? declinedBrowserCall = null)
    {
        ArgumentNullException.ThrowIfNull(captureProcesses);
        ArgumentNullException.ThrowIfNull(openWindows);

        // A call the person stopped or declined stays the answer while its browser holds the microphone, so a
        // look at another tab is not its end. Another call in view still comes first.
        if (activeTrackedBrowserCall is null && declinedBrowserCall is { IsBrowser: true } declined)
        {
            var inView = MatchActiveCall(captureProcesses, openWindows);
            if (inView is null)
            {
                return MatchActiveCall(captureProcesses, openWindows, declined);
            }

            var anotherCall = !inView.IsBrowser ||
                !string.Equals(inView.ProcessName, declined.ProcessName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(inView.AppName, declined.AppName, StringComparison.Ordinal) ||
                (inView.CallingRoomKey is { } room && declined.CallingRoomKey is { } declinedRoom &&
                 !string.Equals(room, declinedRoom, StringComparison.OrdinalIgnoreCase));
            return anotherCall
                ? inView
                : declined with { ProcessId = inView.ProcessId, HasAudioSignal = inView.HasAudioSignal };
        }

        DetectedCallSignal? unproven = null;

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
                var app = new DetectedCallSignal(
                    friendlyName,
                    normalized,
                    IsBrowser: false,
                    capture.ProcessId,
                    capture.HasAudioSignal,
                    IsExactProcessMatch: true,
                    HasCrossWindowAmbiguity: false,
                    IsMicrophoneOnly: LacksCallWindow(friendlyName, openWindows));
                if (!app.IsMicrophoneOnly)
                {
                    return app;
                }

                unproven ??= app;
                continue;
            }

            if (role == CallAppRole.Browser)
            {
                browserCaptures.Add((capture, normalized));
            }
        }

        // A call seen in a browser outranks an app that only holds the microphone.
        if (unproven is not null)
        {
            return MatchActiveCall(
                [.. browserCaptures.Select(entry => entry.Capture)], openWindows, activeTrackedBrowserCall) ?? unproven;
        }

        if (browserCaptures.Count == 0)
        {
            return null;
        }

        // First pass: prefer exact-PID match between capture session and call window.
        // Do not let an unrelated AlwaysAsks calling site in the same process preempt an active tracked browser call.
        DetectedCallSignal? exactPidAlwaysAsksCandidate = null;
        foreach (var (capture, normalized) in browserCaptures)
        {
            var sameBrowserWindows = openWindows.Where(w =>
                string.Equals(NormalizeProcessName(w.ProcessName), normalized, StringComparison.OrdinalIgnoreCase)).ToList();
            var samePidWindows = openWindows.Where(w => w.ProcessId == capture.ProcessId).ToList();
            foreach (var window in samePidWindows)
            {
                var webCall = ClassifyBrowserWindow(window);
                if (webCall is null)
                {
                    continue;
                }

                var ambiguous = samePidWindows.Count > 1 ||
                                sameBrowserWindows.Count > 1 ||
                                (!webCall.IsAlwaysAsks && !webCall.IsDefiniteInCallView);
                var signal = new DetectedCallSignal(
                    webCall.AppName,
                    normalized,
                    IsBrowser: true,
                    capture.ProcessId,
                    capture.HasAudioSignal,
                    IsExactProcessMatch: true,
                    HasCrossWindowAmbiguity: ambiguous,
                    IsAlwaysAsks: webCall.IsAlwaysAsks,
                    CallingRoomKey: webCall.RoomKey);

                var matchesTracked = activeTrackedBrowserCall is { IsBrowser: true } tracked &&
                    MatchesTrackedBrowserCall(tracked, signal);
                if (!webCall.IsAlwaysAsks || matchesTracked)
                {
                    return signal;
                }

                exactPidAlwaysAsksCandidate ??= signal;
            }
        }

        // Second pass: if tracking an active browser call, preserve it across tab switches or unrelated AlwaysAsks tabs
        // as long as that browser capture PID (or sole matching browser capture) still holds the microphone.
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

        if (exactPidAlwaysAsksCandidate is not null)
        {
            return exactPidAlwaysAsksCandidate;
        }

        // Third pass: multi-process browsers (Chrome/Edge audio service utility child PID != browser window PID).
        foreach (var (capture, normalized) in browserCaptures)
        {
            var sameBrowserCaptures = browserCaptures.Count(c =>
                string.Equals(c.Normalized, normalized, StringComparison.OrdinalIgnoreCase));
            var sameBrowserWindows = openWindows.Where(w =>
                string.Equals(NormalizeProcessName(w.ProcessName), normalized, StringComparison.OrdinalIgnoreCase)).ToList();
            var matchingCalls = new List<BrowserCallMatch>();
            foreach (var window in sameBrowserWindows)
            {
                var webCall = ClassifyBrowserWindow(window);
                if (webCall is not null)
                {
                    matchingCalls.Add(webCall);
                }
            }

            if (matchingCalls.Count == 0)
            {
                continue;
            }

            // Ambiguous if multiple browser capture PIDs exist, multiple browser windows are open,
            // different call apps match simultaneously, or the title isn't an explicit live call view.
            var first = matchingCalls[0];
            var allAlwaysAsks = matchingCalls.All(m => m.IsAlwaysAsks);
            var distinctApps = matchingCalls.Select(m => m.AppName).Distinct(StringComparer.Ordinal).Count();
            var ambiguous = sameBrowserCaptures > 1 ||
                            sameBrowserWindows.Count > 1 ||
                            distinctApps > 1 ||
                            (!first.IsAlwaysAsks && !matchingCalls.Any(m => m.IsDefiniteInCallView));
            return new DetectedCallSignal(
                first.AppName,
                normalized,
                IsBrowser: true,
                capture.ProcessId,
                capture.HasAudioSignal,
                IsExactProcessMatch: false,
                HasCrossWindowAmbiguity: ambiguous,
                IsAlwaysAsks: allAlwaysAsks || distinctApps > 1 && matchingCalls.Any(m => m.IsAlwaysAsks),
                CallingRoomKey: distinctApps == 1 ? first.RoomKey : null);
        }

        return null;
    }

    /// <summary>Whether more than one call app or browser holds the microphone, or one browser shows two calls.</summary>
    public static bool HasSecondCall(
        IReadOnlyList<ActiveCaptureProcess> captureProcesses,
        IReadOnlyList<OpenWindowInfo> openWindows)
    {
        var programs = captureProcesses
            .Select(capture => (name: NormalizeProcessName(capture.ProcessName), role: ClassifyProcess(capture.ProcessName, out var app), app))
            .Where(program => program.role != CallAppRole.Ignore)
            .Select(program => program.app ?? program.name.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return programs.Count > 1 || openWindows
            .Where(window => programs.Count == 1 &&
                string.Equals(NormalizeProcessName(window.ProcessName), programs[0], StringComparison.OrdinalIgnoreCase))
            .Select(ClassifyBrowserWindow)
            .OfType<BrowserCallMatch>()
            .Select(call => (call.AppName, call.RoomKey))
            .Distinct()
            .Skip(1)
            .Any();
    }

    private static bool MatchesTrackedBrowserCall(DetectedCallSignal tracked, DetectedCallSignal candidate) =>
        string.Equals(tracked.AppName, candidate.AppName, StringComparison.Ordinal) &&
        (string.IsNullOrWhiteSpace(tracked.CallingRoomKey) ||
         string.Equals(tracked.CallingRoomKey, candidate.CallingRoomKey, StringComparison.OrdinalIgnoreCase));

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
