using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave9BWebCallingSitesTests
{
    public static TheoryData<string, string> All29CallingSiteHosts => new()
    {
        { "voice.google.com", "Google Voice" },
        { "app.hubspot.com", "HubSpot" },
        { "app-eu1.hubspot.com", "HubSpot" },
        { "app-na2.hubspot.com", "HubSpot" },
        { "app-ap1.hubspot.com", "HubSpot" },
        { "app-na3.hubspot.com", "HubSpot" },
        { "web.outreach.io", "Outreach" },
        { "sidebar.outreach.io", "Outreach" },
        { "app.trellus.ai", "Trellus" },
        { "app.nooks.in", "Nooks" },
        { "app2.nooks.in", "Nooks" },
        { "app.gohighlevel.com", "HighLevel" },
        { "my.quo.com", "Quo" },
        { "app.apollo.io", "Apollo" },
        { "app.salesloft.com", "Salesloft" },
        { "video.simplepractice.com", "SimplePractice" },
        { "app.amplemarket.com", "Amplemarket" },
        { "app.lemlist.com", "lemlist" },
        { "telemost.yandex.ru", "Yandex Telemost" },
        { "doxy.me", "doxy.me" },
        { "app.justcall.io", "JustCall" },
        { "salesdialer.justcall.io", "JustCall" },
        { "dialpad.com", "Dialpad" },
        { "workspace.aircall.io", "Aircall" },
        { "app.intercom.com", "Intercom" },
        { "app.ringover.com", "Ringover" },
        { "orum.com", "Orum" },
        { "app.close.com", "Close" },
        { "pexip.me", "Pexip" },
    };

    [Fact]
    public void CatalogTableContainsExact29HostsAcross22Services()
    {
        Assert.Equal(29, CallAppCatalog.CallingSiteHostsByDomain.Count);
        Assert.Equal(
            22,
            CallAppCatalog.CallingSiteHostsByDomain.Values.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [MemberData(nameof(All29CallingSiteHosts))]
    public void EveryExactCallingSiteHostClassifiesAsAlwaysAsksWithHostAsRoomKey(string host, string expectedService)
    {
        var match = CallAppCatalog.ClassifyCallingSiteUrl($"https://{host}/calls/room-1");
        Assert.NotNull(match);
        Assert.Equal(expectedService, match!.AppName);
        Assert.True(match.IsAlwaysAsks);
        Assert.Equal(host, match.RoomKey);

        // HTTP and non-HTTPS schemes must be rejected.
        Assert.Null(CallAppCatalog.ClassifyCallingSiteUrl($"http://{host}/calls"));
        Assert.Null(CallAppCatalog.ClassifyCallingSiteUrl($"ftp://{host}/calls"));
    }

    [Fact]
    public void MarketingSubdomainsGenericTitlesAndNonCallUrlsAreRejectedCleanly()
    {
        string[] rejectedUrls =
        [
            "https://www.hubspot.com/pricing",
            "https://blog.hubspot.com/sales",
            "https://evil-voice.google.com/phish",
            "https://support.dialpad.com/hc",
            "https://docs.google.com/document/d/123",
            "https://meet.google.com/landing",
            "https://zoom.us/pricing",
            "https://webex.com/downloads.html",
            "chrome://settings/",
            "about:blank",
        ];

        foreach (var url in rejectedUrls)
        {
            Assert.Null(CallAppCatalog.ClassifyCallingSiteUrl(url));
            Assert.Null(CallAppCatalog.ClassifyBrowserWindow(new OpenWindowInfo(100, "chrome", "HubSpot Calling", url)));
        }

        string[] rejectedTitles =
        [
            "HubSpot Pricing - Google Chrome",
            "Download HubSpot App - Microsoft Edge",
            "Close this tab - Google Chrome",
            "Apollo 11 History - Wikipedia",
            "Quo vadis - Google Chrome",
            "Orum Blog - Product Updates",
            "Sign in | Google Voice",
        ];

        foreach (var title in rejectedTitles)
        {
            Assert.Null(CallAppCatalog.ClassifyBrowserWindow(new OpenWindowInfo(100, "chrome", title)));
        }
    }

    [Fact]
    public void BrowserUrlExtractionNormalizationAndMultiProcessMatchHandleChromiumOmniboxAndTitleSafely()
    {
        // Chromium visually strips "https://", while insecure/internal schemes keep their prefix.
        Assert.Equal("https://voice.google.com/u/0/calls", WindowsVisibleWindowSource.TryNormalizeAddressBarText("voice.google.com/u/0/calls"));
        Assert.Equal("https://app-eu1.hubspot.com/calls/12", WindowsVisibleWindowSource.TryNormalizeAddressBarText("  https://app-eu1.hubspot.com/calls/12  "));
        Assert.Equal("http://voice.google.com/test", WindowsVisibleWindowSource.TryNormalizeAddressBarText("http://voice.google.com/test"));
        Assert.Equal("about:blank", WindowsVisibleWindowSource.TryNormalizeAddressBarText("about:blank"));
        Assert.Null(WindowsVisibleWindowSource.TryNormalizeAddressBarText("search query with spaces"));

        // Multi-process Chrome: audio service utility PID 501 differs from visible browser window PID 502.
        var signal = CallAppCatalog.MatchActiveCall(
            [new ActiveCaptureProcess(501, "chrome.exe", HasAudioSignal: true)],
            [new OpenWindowInfo(502, "chrome", "Workspace - Google Chrome", WindowsVisibleWindowSource.TryNormalizeAddressBarText("voice.google.com/u/0"))]);
        Assert.NotNull(signal);
        Assert.Equal("Google Voice", signal!.AppName);
        Assert.True(signal.IsBrowser);
        Assert.True(signal.IsAlwaysAsks);
        Assert.Equal("voice.google.com", signal.CallingRoomKey);

        // Unambiguous host in window title works even when UIA URL is unavailable.
        var titleFallback = CallAppCatalog.MatchActiveCall(
            [new ActiveCaptureProcess(601, "msedge")],
            [new OpenWindowInfo(601, "msedge", "Calls - voice.google.com - Work - Microsoft Edge")]);
        Assert.NotNull(titleFallback);
        Assert.Equal("Google Voice", titleFallback!.AppName);
        Assert.True(titleFallback.IsAlwaysAsks);
        Assert.Equal("voice.google.com", titleFallback.CallingRoomKey);
    }

    [Fact]
    public void AlwaysAsksPolicyAsksInAutoStartStaysSilentDuringRecordingsWithdrawsOnMoveAndEnforcesCooldown()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var googleVoice = new DetectedCallSignal(
            "Google Voice",
            "chrome",
            IsBrowser: true,
            ProcessId: 801,
            HasAudioSignal: true,
            IsExactProcessMatch: true,
            HasCrossWindowAmbiguity: false,
            IsAlwaysAsks: true,
            CallingRoomKey: "voice.google.com");
        var hubspot = googleVoice with
        {
            AppName = "HubSpot",
            CallingRoomKey = "app.hubspot.com",
        };
        var policy = new CallDetectionPolicy();

        // Off mode ignores AlwaysAsks.
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(t0, MeetingCallDetectionMode.Off, googleVoice, isMeetingRecording: false, isDictationActive: false).Action);

        // AutoStart mode NEVER auto-starts AlwaysAsks: must emit ShowAskPrompt instead.
        var askInAutoStart = policy.Evaluate(t0.AddSeconds(1), MeetingCallDetectionMode.AutoStart, googleVoice, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, askInAutoStart.Action);
        Assert.Equal("Google Voice", askInAutoStart.AppName);

        // Moving to another calling site in the same browser withdraws the obsolete Ask card immediately.
        var withdrawOnMove = policy.Evaluate(t0.AddSeconds(2), MeetingCallDetectionMode.AutoStart, hubspot, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.DismissAskPrompt, withdrawOnMove.Action);

        // Next poll surfaces the new HubSpot Ask card cleanly.
        var askHubspot = policy.Evaluate(t0.AddSeconds(3), MeetingCallDetectionMode.AutoStart, hubspot, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, askHubspot.Action);
        Assert.Equal("HubSpot", askHubspot.AppName);

        // Declining HubSpot suppresses during the call AND enforces 2-minute repeat cooldown across hangup + quick redial.
        policy.NotifyAskDismissed(hubspot, t0.AddSeconds(4));
        policy.Evaluate(t0.AddSeconds(5), MeetingCallDetectionMode.AutoStart, null, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(t0.AddSeconds(20), MeetingCallDetectionMode.AutoStart, hubspot, isMeetingRecording: false, isDictationActive: false).Action);

        // After 2-minute cooldown elapses, HubSpot asks again cleanly.
        var afterCooldown = policy.Evaluate(
            t0.AddSeconds(4) + CallDetectionPolicy.AlwaysAsksRepeatCooldown,
            MeetingCallDetectionMode.AutoStart,
            hubspot,
            isMeetingRecording: false,
            isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, afterCooldown.Action);

        // While another meeting (Zoom) is actively recording or in its end countdown, AlwaysAsks is ignored:
        // no switch prompt and no reset/dismiss of the active end countdown.
        var activeZoom = new DetectedCallSignal("Zoom", "zoom", IsBrowser: false, ProcessId: 901);
        var recordingPolicy = new CallDetectionPolicy();
        Assert.Equal(
            CallDetectionActionKind.StartAutoRecording,
            recordingPolicy.Evaluate(t0, MeetingCallDetectionMode.AutoStart, activeZoom, isMeetingRecording: false, isDictationActive: false).Action);
        recordingPolicy.Evaluate(t0.AddSeconds(20), MeetingCallDetectionMode.AutoStart, null, isMeetingRecording: true, isDictationActive: false);
        var countdown = recordingPolicy.Evaluate(t0.AddSeconds(22), MeetingCallDetectionMode.AutoStart, null, isMeetingRecording: true, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, countdown.Action);
        recordingPolicy.NotifyEndCountdownShown(t0.AddSeconds(22));

        var hubspotMidCountdown = recordingPolicy.Evaluate(t0.AddSeconds(23), MeetingCallDetectionMode.AutoStart, hubspot, isMeetingRecording: true, isDictationActive: false);
        Assert.NotEqual(CallDetectionActionKind.ShowAskPrompt, hubspotMidCountdown.Action);
        Assert.NotEqual(CallDetectionActionKind.DismissEndCountdown, hubspotMidCountdown.Action);
        Assert.True(recordingPolicy.IsEndCountdownActive);

        // Explicitly starting recording FROM a Google Voice Ask card follows that Google Voice mic to end countdown.
        var voiceFollowPolicy = new CallDetectionPolicy();
        Assert.Equal(
            CallDetectionActionKind.ShowAskPrompt,
            voiceFollowPolicy.Evaluate(t0, MeetingCallDetectionMode.Ask, googleVoice, isMeetingRecording: false, isDictationActive: false).Action);
        voiceFollowPolicy.NotifyRecordingStartedFromAsk("Google Voice", t0);
        Assert.Equal(
            CallDetectionActionKind.None,
            voiceFollowPolicy.Evaluate(t0.AddSeconds(20), MeetingCallDetectionMode.Ask, googleVoice, isMeetingRecording: true, isDictationActive: false).Action);
        voiceFollowPolicy.Evaluate(t0.AddSeconds(21), MeetingCallDetectionMode.Ask, null, isMeetingRecording: true, isDictationActive: false);
        var voiceEnd = voiceFollowPolicy.Evaluate(t0.AddSeconds(23), MeetingCallDetectionMode.Ask, null, isMeetingRecording: true, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, voiceEnd.Action);
        Assert.Equal("Google Voice", voiceEnd.AppName);
    }

    [Fact]
    public async Task WindowsCallDetectorPassesCaptureProcessesToWindowSourceAndPromptsAlwaysAsksInAutoStart()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 13, 0, 0, TimeSpan.Zero);
        var captureSource = new FakeCaptureSource(
        [
            new ActiveCaptureProcess(710, "chrome", HasAudioSignal: true),
        ]);
        var windowSource = new FakeUrlAwareWindowSource(
        [
            new OpenWindowInfo(710, "chrome", "Dialer Tab - Google Chrome", "https://app.apollo.io/calls"),
        ]);
        var decisions = new List<CallDetectionDecision>();
        using var detector = new WindowsCallDetector(
            captureSource,
            windowSource,
            () => MeetingCallDetectionMode.AutoStart,
            () => false,
            () => false,
            new FixedTimeProvider(t0));
        detector.DecisionRaised += d => decisions.Add(d);

        await detector.EvaluateOnceAsync();

        Assert.Equal(1, windowSource.AwareCallCount);
        var decision = Assert.Single(decisions);
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, decision.Action);
        Assert.Equal("Apollo", decision.AppName);
    }

    [Fact]
    public void ActiveTrackedBrowserCallBeatsUnrelatedAlwaysAsksWindowAndZoomLaunchLinksNeverAutoStart()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 14, 0, 0, TimeSpan.Zero);
        var meetTracked = new DetectedCallSignal("Google Meet", "chrome", IsBrowser: true, ProcessId: 1200);
        var matchedWithVoiceFirst = CallAppCatalog.MatchActiveCall(
            [new ActiveCaptureProcess(1200, "chrome", HasAudioSignal: true)],
            [
                new OpenWindowInfo(1200, "chrome", "Calls - Google Voice", "https://voice.google.com/u/0/calls"),
                new OpenWindowInfo(1200, "chrome", "Quarterly Planning", "https://docs.google.com/document/d/abc"),
            ],
            meetTracked);
        Assert.NotNull(matchedWithVoiceFirst);
        Assert.Equal("Google Meet", matchedWithVoiceFirst!.AppName);
        Assert.False(matchedWithVoiceFirst.IsAlwaysAsks);

        // Policy keeps following Google Meet without firing false countdown when Google Voice sits first in same PID.
        var meetPolicy = new CallDetectionPolicy();
        Assert.Equal(
            CallDetectionActionKind.StartAutoRecording,
            meetPolicy.Evaluate(t0, MeetingCallDetectionMode.AutoStart, meetTracked, isMeetingRecording: false, isDictationActive: false).Action);
        Assert.Equal(
            CallDetectionActionKind.None,
            meetPolicy.Evaluate(t0.AddSeconds(20), MeetingCallDetectionMode.AutoStart, matchedWithVoiceFirst, isMeetingRecording: true, isDictationActive: false).Action);
        Assert.False(meetPolicy.IsEndCountdownActive);

        // Bare Zoom /j/<id> or /s/<id> launch pages are non-definite and downgrade AutoStart to Ask.
        var zoomJoinSignal = CallAppCatalog.MatchActiveCall(
            [new ActiveCaptureProcess(1201, "chrome", HasAudioSignal: true)],
            [new OpenWindowInfo(1201, "chrome", "Launch Meeting - Zoom - Google Chrome", "https://zoom.us/j/123456789")]);
        Assert.NotNull(zoomJoinSignal);
        Assert.Equal("Zoom", zoomJoinSignal!.AppName);
        Assert.True(zoomJoinSignal.HasCrossWindowAmbiguity);

        var zoomLaunchPolicy = new CallDetectionPolicy();
        var zoomJoinDecision = zoomLaunchPolicy.Evaluate(
            t0,
            MeetingCallDetectionMode.AutoStart,
            zoomJoinSignal,
            isMeetingRecording: false,
            isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, zoomJoinDecision.Action);

        // Joined Zoom web client (/wc/join/<id>) remains definite for AutoStart when unambiguous.
        var zoomWcSignal = CallAppCatalog.MatchActiveCall(
            [new ActiveCaptureProcess(1202, "chrome", HasAudioSignal: true)],
            [new OpenWindowInfo(1202, "chrome", "Zoom - Google Chrome", "https://zoom.us/wc/join/123456789")]);
        Assert.NotNull(zoomWcSignal);
        Assert.False(zoomWcSignal!.HasCrossWindowAmbiguity);
    }

    [Fact]
    public void AlwaysAsksCooldownIsTrackedPerCallingSiteWithoutOverwritingEarlierSites()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 14, 15, 0, TimeSpan.Zero);
        var policy = new CallDetectionPolicy();
        var hubspot = new DetectedCallSignal(
            "HubSpot",
            "chrome",
            IsBrowser: true,
            ProcessId: 1300,
            IsAlwaysAsks: true,
            CallingRoomKey: "app.hubspot.com");
        var googleVoice = hubspot with
        {
            AppName = "Google Voice",
            CallingRoomKey = "voice.google.com",
        };

        // Offer and decline HubSpot at t=0.
        Assert.Equal(
            CallDetectionActionKind.ShowAskPrompt,
            policy.Evaluate(t0, MeetingCallDetectionMode.AutoStart, hubspot, isMeetingRecording: false, isDictationActive: false).Action);
        policy.NotifyAskDismissed(hubspot, t0);

        // Hang up and immediately open Google Voice at t=10s -> Google Voice offers cleanly.
        policy.Evaluate(t0.AddSeconds(5), MeetingCallDetectionMode.AutoStart, null, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(
            CallDetectionActionKind.ShowAskPrompt,
            policy.Evaluate(t0.AddSeconds(10), MeetingCallDetectionMode.AutoStart, googleVoice, isMeetingRecording: false, isDictationActive: false).Action);
        policy.NotifyAskDismissed(googleVoice, t0.AddSeconds(12));

        // Return to HubSpot at t=30s (< 2m): HubSpot must STILL honor its own 2-minute cooldown.
        policy.Evaluate(t0.AddSeconds(20), MeetingCallDetectionMode.AutoStart, null, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(t0.AddSeconds(30), MeetingCallDetectionMode.AutoStart, hubspot, isMeetingRecording: false, isDictationActive: false).Action);

        // Once 2 minutes pass from HubSpot decline, HubSpot prompts again.
        Assert.Equal(
            CallDetectionActionKind.ShowAskPrompt,
            policy.Evaluate(
                t0 + CallDetectionPolicy.AlwaysAsksRepeatCooldown,
                MeetingCallDetectionMode.AutoStart,
                hubspot,
                isMeetingRecording: false,
                isDictationActive: false).Action);
    }

    [Fact]
    public void BrowserWindowSourceProbesAlwaysAsksTitleUrls()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Title matching AlwaysAsks pattern (e.g. "doxy.me Telemedicine") still probes URL so search/non-call pages get vetoed.
        // The lookups get a limit that cannot run out: on a busy PC the app's own limit can expire before a lookup
        // starts, which is right for the app and would say nothing here. Ref: #561.
        const int UnlimitedMs = 600_000;
        var probedForAlwaysAsksTitle = 0;
        var searchVetoSource = new WindowsVisibleWindowSource(
            enumerateWindows: () =>
            [
                new(IntPtr.Zero, 1400, "chrome", "doxy.me - Google Search"),
                new(IntPtr.Zero, 1400, "chrome", "doxy.me Telemedicine - Google Chrome"),
                // The title the blocked-lookup test below uses. That it is looked up at all is shown here,
                // where no limit can run out; there, a busy PC may give up before the lookup begins.
                new(IntPtr.Zero, 1400, "chrome", "Calls - voice.google.com - Google Chrome"),
            ],
            extractUrl: (_, _, _) =>
            {
                Interlocked.Increment(ref probedForAlwaysAsksTitle);
                return "https://www.google.com/search?q=doxy.me";
            },
            totalUrlProbeBudgetMs: UnlimitedMs,
            perWindowUrlProbeBudgetMs: UnlimitedMs);
        var searchWindows = searchVetoSource.GetVisibleWindows([new ActiveCaptureProcess(1400, "chrome")], CancellationToken.None);
        Assert.Equal(3, probedForAlwaysAsksTitle);
        Assert.Equal(3, searchWindows.Count);
        Assert.All(searchWindows, window => Assert.Null(CallAppCatalog.ClassifyBrowserWindow(window)));
    }

    [Fact]
    public void BrowserWindowSourceGivesUpOnABlockedAddressLookupAndKeepsTheTitle()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // WHAT THE APP PROMISES: it does not wait for a browser that does not answer, the window comes back with
        // no address, and its title is still recognised. Whether the lookup ever began is not promised: on a
        // busy PC its thread can arrive after the app has given up. Ref: #561.
        using var releaseLookup = new ManualResetEventSlim(false);
        var lookupReturned = false;
        var source = new WindowsVisibleWindowSource(
            enumerateWindows: () => [new(IntPtr.Zero, 1401, "chrome", "Calls - voice.google.com - Google Chrome")],
            extractUrl: (_, _, _) =>
            {
                // The limit here only stops a source that does wait from hanging the run: it then gets an
                // address, and the assertions below fail.
                releaseLookup.Wait(TimeSpan.FromSeconds(5), CancellationToken.None);
                Volatile.Write(ref lookupReturned, true);
                return "https://voice.google.com/u/0";
            },
            totalUrlProbeBudgetMs: 80,
            perWindowUrlProbeBudgetMs: 25);

        try
        {
            var window = Assert.Single(source.GetVisibleWindows([new ActiveCaptureProcess(1401, "chrome")], CancellationToken.None));
            Assert.False(Volatile.Read(ref lookupReturned));
            Assert.Null(window.Url);
            Assert.Equal("Google Voice", CallAppCatalog.ClassifyBrowserWindow(window)?.AppName);
        }
        finally
        {
            releaseLookup.Set();
        }
    }

    private sealed class FakeCaptureSource(IReadOnlyList<ActiveCaptureProcess> captures) : ICaptureSessionSource
    {
        public Task<IReadOnlyList<ActiveCaptureProcess>> GetActiveCaptureProcessesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(captures);
    }

    private sealed class FakeUrlAwareWindowSource(IReadOnlyList<OpenWindowInfo> windows) : IOpenWindowSource
    {
        public int AwareCallCount { get; private set; }

        public IReadOnlyList<OpenWindowInfo> GetVisibleWindows() => windows;

        public IReadOnlyList<OpenWindowInfo> GetVisibleWindows(
            IReadOnlyCollection<ActiveCaptureProcess> captureProcesses,
            CancellationToken cancellationToken)
        {
            AwareCallCount++;
            return windows;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
