using System.Text.Json;
using System.Xml.Linq;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Preview;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave6BEnviousMeetPhase2Tests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public async Task SettingsSchemaV38WithExistingMeetingsMigratesCleanlyToV39()
    {
        Assert.True(AppSettings.CurrentSchemaVersion >= 39);
        Assert.True(PortableProfile.CurrentSchemaVersion >= 32);
        Assert.Equal(MeetingCallDetectionMode.Ask, MeetingPreferences.Default.CallDetectionMode);
        Assert.True(MeetingPreferences.Default.LiveWordsEnabled);

        await WithTempDirAsync(async dir =>
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            var v38Obj = JsonSerializer.SerializeToNode(
                AppSettings.Default with { SchemaVersion = 38 },
                JsonSettingsStore.SerializerOptions)!.AsObject();
            var prefsNode = v38Obj["preferences"]!.AsObject();
            prefsNode["meetings"] = new System.Text.Json.Nodes.JsonObject
            {
                ["summaryProvider"] = (int)PolishProvider.OpenAI,
                ["pauseDictationDuringMeetings"] = true,
                ["showOnboardingIntro"] = false,
            };

            await File.WriteAllTextAsync(settingsPath, v38Obj.ToJsonString());

            var store = new JsonSettingsStore(settingsPath);
            var migrated = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migrated.Status);
            Assert.Equal(38, migrated.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migrated.Settings.SchemaVersion);

            var meetings = migrated.Settings.Preferences.EffectiveMeetings;
            Assert.Equal(PolishProvider.OpenAI, meetings.SummaryProvider);
            Assert.True(meetings.PauseDictationDuringMeetings);
            Assert.False(meetings.ShowOnboardingIntro);
            Assert.Equal(MeetingCallDetectionMode.Ask, meetings.CallDetectionMode);
            Assert.True(meetings.LiveWordsEnabled);

            var withPhase2 = migrated.Settings with
            {
                Preferences = migrated.Settings.Preferences with
                {
                    Meetings = meetings with
                    {
                        CallDetectionMode = MeetingCallDetectionMode.Ask,
                        LiveWordsEnabled = false,
                    },
                },
            };
            Assert.Null(AppSettingsValidator.Validate(withPhase2, AppErrorStage.SettingsSave));
            await store.SaveAsync(withPhase2);

            var reloaded = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Loaded, reloaded.Status);
            Assert.Equal(MeetingCallDetectionMode.Ask, reloaded.Settings.Preferences.EffectiveMeetings.CallDetectionMode);
            Assert.False(reloaded.Settings.Preferences.EffectiveMeetings.LiveWordsEnabled);

            var invalid = withPhase2 with
            {
                Preferences = withPhase2.Preferences with
                {
                    Meetings = withPhase2.Preferences.EffectiveMeetings with
                    {
                        CallDetectionMode = (MeetingCallDetectionMode)99,
                    },
                },
            };
            Assert.NotNull(AppSettingsValidator.Validate(invalid, AppErrorStage.SettingsSave));

            var profilePath = Path.Combine(dir, "profile-v31.json");
            var v31Profile = withPhase2.ToPortableProfile() with { SchemaVersion = 31 };
            await File.WriteAllTextAsync(profilePath, JsonSerializer.Serialize(v31Profile, JsonSettingsStore.SerializerOptions));
            var imported = await new JsonPortableProfileService().ImportAsync(profilePath);
            Assert.Equal(PortableProfileImportStatus.Imported, imported.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, imported.Profile?.SchemaVersion);
            Assert.Equal(MeetingCallDetectionMode.Ask, imported.Profile?.Preferences.EffectiveMeetings.CallDetectionMode);
            Assert.False(imported.Profile?.Preferences.EffectiveMeetings.LiveWordsEnabled ?? true);
        });
    }

    [Fact]
    public void CallAppCatalogRecognizesNativeConferencingAppsAndBrowserCallTabs()
    {
        var nativeZoom = CallAppCatalog.MatchActiveCall(
            [new ActiveCaptureProcess(101, "Zoom.exe")],
            []);
        Assert.NotNull(nativeZoom);
        Assert.Equal("Zoom", nativeZoom!.AppName);
        Assert.False(nativeZoom.IsBrowser);

        var teams = CallAppCatalog.MatchActiveCall(
            [new ActiveCaptureProcess(102, "ms-teams.exe")],
            []);
        Assert.Equal("Microsoft Teams", teams?.AppName);

        var webMeet = CallAppCatalog.MatchActiveCall(
            [new ActiveCaptureProcess(201, "chrome.exe")],
            [
                new OpenWindowInfo(201, "chrome", "EnviousLabs Roadmap - Google Docs"),
                new OpenWindowInfo(201, "chrome", "Design Sync - meet.google.com - Google Chrome"),
            ]);
        Assert.NotNull(webMeet);
        Assert.Equal("Google Meet", webMeet!.AppName);
        Assert.True(webMeet.IsBrowser);

        var webSlackHuddle = CallAppCatalog.MatchActiveCall(
            [new ActiveCaptureProcess(202, "msedge")],
            [new OpenWindowInfo(202, "msedge", "Engineering Huddle | Slack - Work")]);
        Assert.Equal("Slack", webSlackHuddle?.AppName);

        // Native conferencing process takes precedence over a browser call window.
        var prioritized = CallAppCatalog.MatchActiveCall(
            [
                new ActiveCaptureProcess(201, "chrome"),
                new ActiveCaptureProcess(301, "CiscoCollabHost"),
            ],
            [new OpenWindowInfo(201, "chrome", "Meet - abc-defg-hij")]);
        Assert.Equal("Webex", prioritized?.AppName);
        Assert.False(prioritized?.IsBrowser ?? true);

        // Bare landing pages, Teams chat tabs, non-call recorders, and ordinary browser tabs stay ignored.
        Assert.Null(CallAppCatalog.MatchActiveCall(
            [
                new ActiveCaptureProcess(401, "obs64"),
                new ActiveCaptureProcess(402, "audacity"),
                new ActiveCaptureProcess(201, "chrome"),
            ],
            [
                new OpenWindowInfo(201, "chrome", "YouTube - Music Mix"),
                new OpenWindowInfo(201, "chrome", "Google Meet - Google Chrome"),
                new OpenWindowInfo(201, "chrome", "Chat | John Doe | Microsoft Teams - Google Chrome"),
            ]));

        // Multi-tab Teams chat/web browser capture marks cross-window ambiguity so AutoStart downgrades to Ask.
        var teamsChatMixed = CallAppCatalog.MatchActiveCall(
            [new ActiveCaptureProcess(205, "msedge")],
            [
                new OpenWindowInfo(205, "msedge", "Meeting chat | Microsoft Teams"),
                new OpenWindowInfo(205, "msedge", "Quarterly Doc"),
            ]);
        Assert.NotNull(teamsChatMixed);
        Assert.True(teamsChatMixed!.HasCrossWindowAmbiguity);
    }

    [Fact]
    public void CallDetectionPolicyEnforcesAskDictationYieldDebounceMinAgeAndCountdown()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
        var zoomCall = new DetectedCallSignal("Zoom", "zoom", IsBrowser: false, ProcessId: 111);
        var policy = new CallDetectionPolicy();

        // Off mode ignores everything.
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(t0, MeetingCallDetectionMode.Off, zoomCall, isMeetingRecording: false, isDictationActive: false).Action);

        // Active dictation prevents showing Ask prompt until dictation finishes.
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(t0, MeetingCallDetectionMode.Ask, zoomCall, isMeetingRecording: false, isDictationActive: true).Action);

        // Dictation ended -> Ask prompt shown once.
        var ask = policy.Evaluate(t0.AddSeconds(2), MeetingCallDetectionMode.Ask, zoomCall, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, ask.Action);
        Assert.Equal("Zoom", ask.AppName);
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(t0.AddSeconds(3), MeetingCallDetectionMode.Ask, zoomCall, isMeetingRecording: false, isDictationActive: false).Action);

        // DismissingAsk suppresses the same ongoing call until mic releases.
        policy.NotifyAskDismissed(zoomCall);
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(t0.AddSeconds(4), MeetingCallDetectionMode.Ask, zoomCall, isMeetingRecording: false, isDictationActive: false).Action);

        // Call releases, then a new call starts -> asks again.
        policy.Evaluate(t0.AddSeconds(6), MeetingCallDetectionMode.Ask, null, isMeetingRecording: false, isDictationActive: false);
        var nextZoom = zoomCall with { ProcessId = 222 };
        var askNext = policy.Evaluate(t0.AddSeconds(8), MeetingCallDetectionMode.Ask, nextZoom, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, askNext.Action);

        // Accepting Ask attaches detector with min age 15s and 1.5s debounce.
        var recStart = t0.AddSeconds(9);
        policy.NotifyRecordingStartedFromAsk("Zoom", recStart);

        // Release inside 15s min age -> no end countdown yet.
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(recStart.AddSeconds(5), MeetingCallDetectionMode.Ask, null, isMeetingRecording: true, isDictationActive: false).Action);

        // After 15s, brief release < 1.5s must not fire yet.
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(recStart.AddSeconds(16), MeetingCallDetectionMode.Ask, null, isMeetingRecording: true, isDictationActive: false).Action);
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(recStart.AddSeconds(17.0), MeetingCallDetectionMode.Ask, null, isMeetingRecording: true, isDictationActive: false).Action);

        // Reaching >= 1.5s debounce after min age triggers 10s end countdown.
        var showEnd = policy.Evaluate(recStart.AddSeconds(17.6), MeetingCallDetectionMode.Ask, null, isMeetingRecording: true, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, showEnd.Action);
        Assert.Equal(10, showEnd.RemainingSeconds);

        // Unseen countdown cannot advance or auto-stop until the UI confirms it displayed.
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(recStart.AddSeconds(29.0), MeetingCallDetectionMode.Ask, null, isMeetingRecording: true, isDictationActive: false).Action);

        policy.NotifyEndCountdownShown(recStart.AddSeconds(17.6));

        // If mic reconnects during a mic-release countdown, cancel countdown immediately even while silent.
        var reconnectCancel = policy.Evaluate(recStart.AddSeconds(19.0), MeetingCallDetectionMode.Ask, nextZoom, isMeetingRecording: true, isDictationActive: false, hasRecentCaptureAudio: false);
        Assert.Equal(CallDetectionActionKind.DismissEndCountdown, reconnectCancel.Action);

        // Release mic again >= 1.5s -> restarts countdown cleanly.
        policy.Evaluate(recStart.AddSeconds(20.0), MeetingCallDetectionMode.Ask, null, isMeetingRecording: true, isDictationActive: false);
        var showEndAgain = policy.Evaluate(recStart.AddSeconds(21.6), MeetingCallDetectionMode.Ask, null, isMeetingRecording: true, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, showEndAgain.Action);
        policy.NotifyEndCountdownShown(recStart.AddSeconds(21.6));

        var tick = policy.Evaluate(recStart.AddSeconds(24.6), MeetingCallDetectionMode.Ask, null, isMeetingRecording: true, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.UpdateEndCountdown, tick.Action);
        Assert.Equal(7, tick.RemainingSeconds);

        // At 10s countdown expiry, triggers AutoStopRecording.
        var autoStop = policy.Evaluate(recStart.AddSeconds(31.6), MeetingCallDetectionMode.Ask, null, isMeetingRecording: true, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.AutoStopRecording, autoStop.Action);
    }

    [Fact]
    public void CallDetectionHandlesManualStopSuppressionBrowserTabSwitchesAndDeferredCards()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 10, 30, 0, TimeSpan.Zero);
        var meetTab = new DetectedCallSignal("Google Meet", "chrome", IsBrowser: true, ProcessId: 601);
        var policy = new CallDetectionPolicy();

        // Start in AutoStart mode -> starts recording, then user manually stops while call keeps mic.
        var auto = policy.Evaluate(t0, MeetingCallDetectionMode.AutoStart, meetTab, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.StartAutoRecording, auto.Action);
        policy.NotifyRecordingStopped();

        // Next polls while same call still holds mic must NOT auto-restart or prompt.
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(t0.AddSeconds(1), MeetingCallDetectionMode.AutoStart, meetTab, isMeetingRecording: false, isDictationActive: false).Action);

        // Once the call actually ends and a new call starts, AutoStart resumes.
        policy.Evaluate(t0.AddSeconds(3), MeetingCallDetectionMode.AutoStart, null, isMeetingRecording: false, isDictationActive: false);
        var nextMeet = meetTab with { ProcessId = 602 };
        var restart = policy.Evaluate(t0.AddSeconds(4), MeetingCallDetectionMode.AutoStart, nextMeet, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.StartAutoRecording, restart.Action);

        // Startup > 1s poll before recorder finishes starting does not wipe _detectorOwnedRecording.
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(t0.AddSeconds(5), MeetingCallDetectionMode.AutoStart, nextMeet, isMeetingRecording: false, isDictationActive: false).Action);
        Assert.True(policy.IsDetectorFollowingCall);

        // Tracked browser tab switch (Meet -> Google Docs) stays alive while chrome capture PID holds mic.
        var preserved = CallAppCatalog.MatchActiveCall(
            [new ActiveCaptureProcess(602, "chrome")],
            [new OpenWindowInfo(602, "chrome", "Sprint Notes - Google Docs")],
            policy.ActiveTrackedBrowserCall);
        Assert.NotNull(preserved);
        Assert.Equal("Google Meet", preserved!.AppName);

        // Cross-PID ambiguous browser capture downgrades AutoStart to Ask prompt; deferred Ask retries later.
        var ambiguousPolicy = new CallDetectionPolicy();
        var ambiguousSignal = CallAppCatalog.MatchActiveCall(
            [
                new ActiveCaptureProcess(701, "chrome"),
                new ActiveCaptureProcess(702, "chrome"),
            ],
            [
                new OpenWindowInfo(703, "chrome", "Meet - xyz-abcd-efg"),
                new OpenWindowInfo(704, "chrome", "YouTube"),
            ]);
        Assert.NotNull(ambiguousSignal);
        var downgraded = ambiguousPolicy.Evaluate(t0, MeetingCallDetectionMode.AutoStart, ambiguousSignal, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, downgraded.Action);
        ambiguousPolicy.NotifyAskPromptDeferred();
        var retried = ambiguousPolicy.Evaluate(t0.AddSeconds(1), MeetingCallDetectionMode.AutoStart, ambiguousSignal, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, retried.Action);

        // Switching to Off during a followed call immediately clears following and stops active polling.
        var switchOffPolicy = new CallDetectionPolicy();
        Assert.Equal(
            CallDetectionActionKind.ShowAskPrompt,
            switchOffPolicy.Evaluate(t0, MeetingCallDetectionMode.Ask, meetTab, isMeetingRecording: false, isDictationActive: false).Action);
        Assert.Equal(
            CallDetectionActionKind.DismissAskPrompt,
            switchOffPolicy.Evaluate(t0.AddSeconds(1), MeetingCallDetectionMode.Off, meetTab, isMeetingRecording: true, isDictationActive: false).Action);
        Assert.False(switchOffPolicy.IsDetectorFollowingCall);
        Assert.False(switchOffPolicy.RequiresActivePolling(MeetingCallDetectionMode.Off, isMeetingRecording: true));

        // Dictation starting while Ask card is visible allows Ask to re-surface once dictation ends.
        var askPolicy = new CallDetectionPolicy();
        Assert.Equal(
            CallDetectionActionKind.ShowAskPrompt,
            askPolicy.Evaluate(t0, MeetingCallDetectionMode.Ask, meetTab, isMeetingRecording: false, isDictationActive: false).Action);
        Assert.Equal(
            CallDetectionActionKind.None,
            askPolicy.Evaluate(t0.AddSeconds(1), MeetingCallDetectionMode.Ask, meetTab, isMeetingRecording: false, isDictationActive: true).Action);
        Assert.Equal(
            CallDetectionActionKind.ShowAskPrompt,
            askPolicy.Evaluate(t0.AddSeconds(2), MeetingCallDetectionMode.Ask, meetTab, isMeetingRecording: false, isDictationActive: false).Action);
    }

    [Fact]
    public void CallDetectionPolicyHandlesAutoStartKeepRecordingQuietBackstopAndManualFollow()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 11, 0, 0, TimeSpan.Zero);
        var meetCall = new DetectedCallSignal("Google Meet", "chrome", IsBrowser: true, ProcessId: 500);
        var policy = new CallDetectionPolicy();

        // AutoStart starts immediately when dictation is inactive.
        var autoStart = policy.Evaluate(t0, MeetingCallDetectionMode.AutoStart, meetCall, isMeetingRecording: false, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.StartAutoRecording, autoStart.Action);
        Assert.Equal("Google Meet", autoStart.AppName);

        // KeepRecording cancels end countdown and stops auto-stopping that session.
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(t0.AddSeconds(20), MeetingCallDetectionMode.AutoStart, null, isMeetingRecording: true, isDictationActive: false).Action);
        var countdown = policy.Evaluate(t0.AddSeconds(22), MeetingCallDetectionMode.AutoStart, null, isMeetingRecording: true, isDictationActive: false);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, countdown.Action);

        policy.NotifyKeepRecording();
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(t0.AddSeconds(35), MeetingCallDetectionMode.AutoStart, null, isMeetingRecording: true, isDictationActive: false).Action);
        policy.NotifyRecordingStopped();

        // Manual start while a call is running attaches single-call follow; quiet backstop triggers after 10 min silence.
        var manualStart = t0.AddMinutes(5);
        policy.NotifyRecordingStartedManually(MeetingCallDetectionMode.Ask, meetCall, manualStart);
        Assert.True(policy.IsDetectorFollowingCall);

        // Active capture remains open with quiet audio (< threshold).
        Assert.Equal(
            CallDetectionActionKind.None,
            policy.Evaluate(manualStart.AddMinutes(1), MeetingCallDetectionMode.Ask, meetCall, isMeetingRecording: true, isDictationActive: false, hasRecentCaptureAudio: false).Action);
        var quietCountdown = policy.Evaluate(
            manualStart.AddMinutes(11),
            MeetingCallDetectionMode.Ask,
            meetCall,
            isMeetingRecording: true,
            isDictationActive: false,
            hasRecentCaptureAudio: false);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, quietCountdown.Action);

        // If call audio resumes during countdown, dismiss countdown cleanly.
        var cancelled = policy.Evaluate(
            manualStart.AddMinutes(11).AddSeconds(2),
            MeetingCallDetectionMode.Ask,
            meetCall,
            isMeetingRecording: true,
            isDictationActive: false,
            hasRecentCaptureAudio: true);
        Assert.Equal(CallDetectionActionKind.DismissEndCountdown, cancelled.Action);
    }

    [Fact]
    public async Task WindowsCallDetectorDrivesAskPromptAndManualFollowAcrossCapturePoll()
    {
        var clock = new MutableTestClock(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        var capture = new FakeCaptureSessionSource
        {
            Processes = [new ActiveCaptureProcess(777, "Teams.exe")],
        };
        var windows = new FakeOpenWindowSource();
        var mode = MeetingCallDetectionMode.Ask;
        var isRecording = false;
        var decisions = new List<CallDetectionDecision>();

        using var detector = new WindowsCallDetector(
            capture,
            windows,
            () => mode,
            () => isRecording,
            () => false,
            clock);
        detector.DecisionRaised += decisions.Add;

        await detector.EvaluateOnceAsync();
        Assert.Single(decisions);
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, decisions[0].Action);
        Assert.Equal("Microsoft Teams", decisions[0].AppName);

        // Simulate user starting manually instead -> detector tracks single call through end debounce.
        isRecording = true;
        detector.NotifyRecordingStartedManually();
        clock.Advance(TimeSpan.FromSeconds(16));
        capture.Processes = [];

        await detector.EvaluateOnceAsync();
        clock.Advance(TimeSpan.FromSeconds(2));
        await detector.EvaluateOnceAsync();

        Assert.Contains(decisions, d => d.Action == CallDetectionActionKind.ShowEndCountdown);
    }

    [Fact]
    public async Task MeetingLiveWordsControllerStreamsDualTracksYieldsToDictationAndRespectsToggle()
    {
        var clock = new MutableTestClock(new DateTimeOffset(2026, 12, 19, 13, 0, 0, TimeSpan.Zero));
        var enabled = true;
        var dictationActive = false;
        using var preemptionCts = new CancellationTokenSource();
        var preemptionToken = preemptionCts.Token;
        var createdEngines = new List<FakeLivePreviewEngine>();

        await using var controller = new MeetingLiveWordsController(
            createEngine: () =>
            {
                var engine = new FakeLivePreviewEngine(req =>
                    req.Length > 0 ? $"Chunk {createdEngines.Count}" : string.Empty);
                createdEngines.Add(engine);
                return engine;
            },
            isEnabled: () => enabled,
            isDictationActive: () => dictationActive,
            getBackgroundPreemptionToken: () => preemptionToken,
            timeProvider: clock);

        var meetingId = Guid.NewGuid();
        controller.BeginSession(meetingId);

        // Feed voiced 16 kHz PCM samples (> 1.5s) on Microphone and System tracks.
        var speechChunk = CreateSineSamples(MeetingAudioFormat.SampleRate * 2, amplitude: 0.1f);
        controller.PushSamples(MeetingTrackKind.Microphone, speechChunk, elapsedMs: 2_000);
        await WaitUntilAsync(() => controller.CurrentTranscript.Contains("You:", StringComparison.Ordinal));

        Assert.Contains("You:", controller.CurrentTranscript, StringComparison.Ordinal);

        // Silence frames should not create spurious output or errors.
        var silence = new float[MeetingAudioFormat.SampleRate];
        controller.PushSamples(MeetingTrackKind.System, silence, elapsedMs: 3_000);

        // Voiced call audio creates Call audio lines.
        controller.PushSamples(MeetingTrackKind.System, speechChunk, elapsedMs: 5_000);
        await WaitUntilAsync(() => controller.CurrentTranscript.Contains("Call audio:", StringComparison.Ordinal));
        Assert.Contains("Call audio:", controller.CurrentTranscript, StringComparison.Ordinal);

        // Force-commit (>6s buffer) preserves trailing tail samples without wiping subsequent chunks.
        var longSpeech = CreateSineSamples((MeetingAudioFormat.SampleRate * 7) + (MeetingAudioFormat.SampleRate * 3 / 2), amplitude: 0.1f);
        controller.PushSamples(MeetingTrackKind.Microphone, longSpeech, elapsedMs: 13_500);
        await WaitUntilAsync(() => controller.CurrentTranscript.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length >= 3);

        // Preemption + active dictation must abort/stop active live words engine cleanly.
        dictationActive = true;
        preemptionCts.Cancel();
        await WaitUntilAsync(() => createdEngines.All(e => e.StopCount > 0 || e.AbortCount > 0));
        Assert.All(createdEngines, e => Assert.True(e.StartCount >= 1));

        await controller.StopSessionAsync();
        Assert.All(createdEngines, e => Assert.True(e.Disposed));

        // Regression: blank 6s window must consume only its 6s prefix, never double-consuming buffered tail.
        var callCount = 0;
        await using var tailController = new MeetingLiveWordsController(
            createEngine: () => new FakeLivePreviewEngine(_ =>
                Interlocked.Increment(ref callCount) == 1 ? string.Empty : "Tail survived"),
            isEnabled: () => true,
            isDictationActive: () => false,
            getBackgroundPreemptionToken: () => CancellationToken.None,
            timeProvider: clock);
        tailController.BeginSession(Guid.NewGuid());
        var eightSecondsSpeech = CreateSineSamples((MeetingAudioFormat.SampleRate * 7) + (MeetingAudioFormat.SampleRate * 4 / 5), amplitude: 0.1f);
        tailController.PushSamples(MeetingTrackKind.Microphone, eightSecondsSpeech, elapsedMs: 7_800);
        await WaitUntilAsync(() => tailController.CurrentTranscript.Contains("Tail survived", StringComparison.Ordinal));
        Assert.Contains("Tail survived", tailController.CurrentTranscript, StringComparison.Ordinal);
        await tailController.StopSessionAsync();
    }

    [Fact]
    public void OverlayCardMenuPillCatalogMarkupAndModularityFollowWave6BContracts()
    {
        var askMenu = OverlayCardMenu.Make(DictationStatus.MeetingCallAsk("Zoom"));
        Assert.NotNull(askMenu);
        Assert.Equal("Record this Zoom call?", askMenu!.Title);
        Assert.Equal(
            [
                new OverlayCardMenuChoice("Record", PillActionKind.StartDetectedMeeting),
                new OverlayCardMenuChoice("Not now", PillActionKind.DismissMeetingCallPrompt),
            ],
            askMenu.Choices);

        var endMenu = OverlayCardMenu.Make(DictationStatus.MeetingCallEndCountdown("Google Meet", 7));
        Assert.NotNull(endMenu);
        Assert.Equal("Call ended. Stopping in 7s", endMenu!.Title);
        Assert.DoesNotContain('\u2014', endMenu.Title);
        Assert.DoesNotContain('\u2013', endMenu.Title);
        Assert.Equal(
            [
                new OverlayCardMenuChoice("Stop and save", PillActionKind.StopDetectedMeetingNow),
                new OverlayCardMenuChoice("Keep recording", PillActionKind.KeepDetectedMeetingRecording),
            ],
            endMenu.Choices);

        var askStatus = DictationStatus.MeetingCallAsk("Slack");
        Assert.Equal(OverlayPillSurfaceKind.MeetingCallAsk, OverlayPillCatalog.ResolveSurface(askStatus.State));
        Assert.Equal("PillCardEdgeStyle", OverlayPillCatalog.ResolveFrameEdgeStyle(askStatus.State, RecordingPillDesign.Classic));
        Assert.Equal(TrayIconState.Idle, TrayIconStates.For(askStatus.State));

        var endStatus = DictationStatus.MeetingCallEndCountdown("Slack", 5);
        Assert.Equal(OverlayPillSurfaceKind.MeetingCallEndCountdown, OverlayPillCatalog.ResolveSurface(endStatus.State));
        Assert.Equal("PillCardEdgeStyle", OverlayPillCatalog.ResolveFrameEdgeStyle(endStatus.State, RecordingPillDesign.Classic));
        Assert.Equal(TrayIconState.Idle, TrayIconStates.For(endStatus.State));

        var root = FindRepositoryRoot();
        var appRoot = Path.Combine(root, "src", "Production", "EnviousWispr.App");

        var meetingsXaml = XDocument.Load(Path.Combine(appRoot, "Pages", "MeetingsPageView.xaml"));
        var transcriptionXaml = XDocument.Load(Path.Combine(appRoot, "Pages", "MeetingTranscriptionView.xaml"));
        var namedElements = meetingsXaml.Descendants().Concat(transcriptionXaml.Descendants())
            .Select(el => (string?)el.Attribute(XamlNamespace + "Name"))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("MeetingsLiveWordsPanel", namedElements);
        Assert.Contains("MeetingsLiveWordsText", namedElements);
        Assert.Contains("LiveWordsDuringMeetingsToggle", namedElements);
        Assert.Contains("CallDetectionOffButton", namedElements);
        Assert.Contains("CallDetectionAskButton", namedElements);
        Assert.Contains("CallDetectionAutoStartButton", namedElements);

        var phase2Files = new[]
        {
            Path.Combine(appRoot, "Overlay", "MeetingCallPromptCardView.xaml"),
            Path.Combine(appRoot, "Overlay", "MeetingCallPromptCardView.xaml.cs"),
            Path.Combine(appRoot, "Pages", "MeetingsPageView.xaml"),
            Path.Combine(appRoot, "MainWindow.MeetingCalls.cs"),
            Path.Combine(appRoot, "App.MeetingCalls.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Core", "Presentation", "RemoteDesktopDiscoveryCopy.cs"),
        };
        foreach (var path in phase2Files)
        {
            var content = File.ReadAllText(path);
            Assert.DoesNotContain('\u2014', content);
            Assert.DoesNotContain('\u2013', content);
        }

        var mainWindowMeetingsLines = File.ReadAllLines(Path.Combine(appRoot, "MainWindow.Meetings.cs")).Length;
        var mainWindowCallsLines = File.ReadAllLines(Path.Combine(appRoot, "MainWindow.MeetingCalls.cs")).Length;
        Assert.True(mainWindowMeetingsLines <= 950, $"MainWindow.Meetings.cs exceeded 950 lines: {mainWindowMeetingsLines}");
        Assert.True(mainWindowCallsLines <= 950, $"MainWindow.MeetingCalls.cs exceeded 950 lines: {mainWindowCallsLines}");
    }

    private static float[] CreateSineSamples(int count, float amplitude)
    {
        var buffer = new float[count];
        for (var i = 0; i < count; i++)
        {
            buffer[i] = (float)(Math.Sin(2 * Math.PI * 220.0 * i / MeetingAudioFormat.SampleRate) * amplitude);
        }

        return buffer;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Timed out waiting for async test condition.");
            }

            await Task.Delay(25);
        }
    }

    private static async Task WithTempDirAsync(Func<string, Task> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ew-wave6b-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await action(dir);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class FakeCaptureSessionSource : ICaptureSessionSource
    {
        public IReadOnlyList<ActiveCaptureProcess> Processes { get; set; } = [];

        public Task<IReadOnlyList<ActiveCaptureProcess>> GetActiveCaptureProcessesAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Processes);
    }

    private sealed class FakeOpenWindowSource : IOpenWindowSource
    {
        public IReadOnlyList<OpenWindowInfo> Windows { get; set; } = [];

        public IReadOnlyList<OpenWindowInfo> GetVisibleWindows() => Windows;
    }

    private sealed class FakeLivePreviewEngine(Func<float[], string> recognizer)
        : ILivePreviewEngine, IAbortableLivePreviewEngine, IAsyncDisposable
    {
        public string EngineId => "fake-live-preview";

        public int StartCount { get; private set; }

        public int StopCount { get; private set; }

        public int AbortCount { get; private set; }

        public bool Disposed { get; private set; }

        public Task<RuntimeWorkerResult> StartAsync(CancellationToken cancellationToken = default)
        {
            StartCount++;
            return Task.FromResult(new RuntimeWorkerResult(true, RuntimeWorkerState.Ready));
        }

        public Task<LivePreviewUpdate> PreviewAsync(
            AudioSnapshot snapshot,
            long sequence,
            CancellationToken cancellationToken = default)
        {
            var text = recognizer(snapshot.Samples.ToArray());
            return Task.FromResult(new LivePreviewUpdate(
                snapshot.SessionId.Value,
                sequence,
                Succeeded: true,
                text));
        }

        public Task<RuntimeWorkerResult> StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            return Task.FromResult(new RuntimeWorkerResult(true, RuntimeWorkerState.Stopped));
        }

        public Task<RuntimeWorkerAbortResult> AbortAsync(TimeSpan deadline)
        {
            AbortCount++;
            return Task.FromResult(new RuntimeWorkerAbortResult(RuntimeWorkerAbortOutcome.Exited, WorkerProcessId: null));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MutableTestClock(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public void Advance(TimeSpan delta) => _utcNow += delta;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long TimestampFrequency => 10_000_000L;

        public override long GetTimestamp() => _utcNow.UtcTicks;
    }
}
