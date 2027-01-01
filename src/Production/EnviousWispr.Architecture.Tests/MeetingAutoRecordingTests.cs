using System.Reflection;
using System.Windows.Forms;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Lifecycle;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

/// <summary>When EnviousMeet starts, stops and says so by itself. Ref: #698.</summary>
public sealed class MeetingAutoRecordingTests
{
    private const string Meet = "Meet - abc-defg-hij";
    private const string Docs = "Sprint notes - Google Docs";
    private static readonly DateTimeOffset T0 = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ACallStoppedByHandStaysStoppedUntilTheMicrophoneIsFree()
    {
        var rig = new Rig();
        Assert.Equal(CallDetectionActionKind.StartAutoRecording, await rig.PollAsync("chrome", Meet));
        rig.Recording = true;
        await rig.PollAsync("chrome", Meet);
        rig.Recording = false;
        rig.Detector.NotifyRecordingStopped();

        Assert.Equal(CallDetectionActionKind.None, await rig.PollAsync("chrome", Docs));
        Assert.Equal(CallDetectionActionKind.None, await rig.PollAsync("chrome", Meet));
        // Another call site is still offered while the stopped call holds the microphone.
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, await rig.PollAsync("chrome", "Calls - Google Voice"));
        Assert.Equal(CallDetectionActionKind.DismissAskPrompt, await rig.PollAsync("chrome", Meet));
        Assert.Equal(CallDetectionActionKind.None, await rig.PollAsync("chrome", Docs));
        await rig.PollAsync(null, Meet);
        Assert.Equal(CallDetectionActionKind.StartAutoRecording, await rig.PollAsync("chrome", Meet));
    }

    [Fact]
    public void AStoppedCallStillOnTheMicrophoneDoesNotKeepAnotherRecordingOpen()
    {
        var stopped = new DetectedCallSignal("Google Meet", "chrome", true, 7);
        var zoom = new DetectedCallSignal("Zoom", "zoom", false, 11);
        var policy = new CallDetectionPolicy();
        policy.Evaluate(T0, MeetingCallDetectionMode.AutoStart, stopped, false, true);
        policy.NotifyAskDismissed(stopped);
        CallDetectionDecision At(int seconds, DetectedCallSignal call) =>
            policy.Evaluate(T0.AddSeconds(seconds), MeetingCallDetectionMode.AutoStart, call, seconds > 1, false);
        Assert.Equal(CallDetectionActionKind.StartAutoRecording, At(1, zoom).Action);

        // Zoom lets go; only the declined call is left on the microphone.
        At(20, stopped);

        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, At(22, stopped).Action);
    }

    [Theory]
    [InlineData("zoom", "Zoom Workplace", "Zoom Meeting")]
    [InlineData("slack", "general (Channel) - Team - Slack", "Huddle")]
    [InlineData("discord", "general - Discord", null)]
    public async Task AMicrophoneAloneAsksAndACallWindowStarts(string program, string idle, string? call)
    {
        var rig = new Rig();
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, await rig.PollAsync(program, idle));
        rig.Detector.NotifyAskPromptShown();
        if (call is null)
        {
            return;
        }

        Assert.Equal(CallDetectionActionKind.StartAutoRecording, await rig.PollAsync(program, call));

        // After "Not now" the window appearing does not start it.
        var declined = new Rig();
        await declined.PollAsync(program, idle);
        declined.Detector.NotifyAskDismissed();
        Assert.Equal(CallDetectionActionKind.None, await declined.PollAsync(program, call));
    }

    [Fact]
    public void ACallSeenInABrowserOutranksAnAppThatOnlyHoldsTheMicrophone()
    {
        var call = CallAppCatalog.MatchActiveCall(
            [new(11, "discord", HasAudioSignal: true), new(7, "chrome", HasAudioSignal: true)],
            [new(7, "chrome", "Meet - abc-defg-hij", "https://meet.google.com/abc-defg-hij")]);

        Assert.Equal(("Google Meet", false), (call?.AppName, call?.IsMicrophoneOnly));
    }

    /// <summary>The other side is heard until <paramref name="heard"/> seconds after the microphone closes.</summary>
    [Theory]
    [InlineData(0, 5)]
    [InlineData(4, 9)]
    [InlineData(6, 11)]
    [InlineData(20, 25)]
    [InlineData(24, 25)]
    [InlineData(26, 25)]
    public void TheCountWaitsWhileTheOtherSideIsHeardButNeverPastTheCap(int heard, int countsAt)
    {
        var policy = new CallDetectionPolicy();
        policy.NotifyRecordingStartedManually(MeetingCallDetectionMode.Ask, new("Zoom", "zoom", false, 11), T0);
        var release = T0.AddSeconds(20);
        int? shown = null;
        int? stopped = null;
        for (var second = 0; second <= 40 && stopped is null; second++)
        {
            var now = release.AddSeconds(second);
            // Once the count shows, sound plays on for good: it must not hold the recording open.
            var sound = release.AddSeconds(shown is null ? Math.Min(second, heard) : second);
            var action = policy.Evaluate(now, MeetingCallDetectionMode.Ask, null, true, false, true, sound).Action;
            if (action == CallDetectionActionKind.ShowEndCountdown)
            {
                shown ??= second;
                policy.NotifyEndCountdownShown(now);
            }

            stopped = action == CallDetectionActionKind.AutoStopRecording ? second : null;
        }

        Assert.Equal(countsAt, shown);
        Assert.NotNull(stopped);
        Assert.InRange(stopped.Value, countsAt + 10, 35);
    }

    [Fact]
    public void TheQuietCardAsksAndWaitsThirtySeconds()
    {
        var zoom = new DetectedCallSignal("Zoom", "zoom", false, 11);
        var policy = new CallDetectionPolicy();
        policy.NotifyRecordingStartedManually(MeetingCallDetectionMode.Ask, zoom, T0);
        CallDetectionDecision At(int seconds) => policy.Evaluate(
            T0.AddSeconds(seconds), MeetingCallDetectionMode.Ask, zoom, true, false, hasRecentCaptureAudio: false);
        At(20);
        var shown = At(660);
        policy.NotifyEndCountdownShown(T0.AddSeconds(660));
        var card = DictationStatus.MeetingCallEndCountdown(shown.AppName, shown.RemainingSeconds, shown.IsQuietCheck);

        Assert.Equal(("Still in a meeting?", "Recording stops in 30 seconds."), (card.Text, card.Subtitle));
        Assert.Equal(CallDetectionActionKind.UpdateEndCountdown, At(689).Action);
        Assert.Equal(CallDetectionActionKind.AutoStopRecording, At(690).Action);
    }

    [Theory]
    [InlineData("Zoom", "Taking notes on this Zoom call")]
    [InlineData("Slack", "Taking notes on this Slack huddle")]
    [InlineData("Microsoft Teams", "Taking notes on this Teams call")]
    public void TheNoteSaysWhatStartedAndLeavesByItself(string app, string title)
    {
        var note = DictationStatus.MeetingCallNote(app);
        var pill = OverlayPillCatalog.Resolve(note);

        Assert.Equal((title, true, 15d), (pill.Title, pill.AutoDwells, pill.DefaultDwellSeconds));
        Assert.Equal(
            [PillActionKind.StopDetectedMeetingNow, PillActionKind.DismissOverlayCard],
            OverlayCardMenu.Make(note)!.Choices.Select(choice => choice.Action));
    }

    [Fact]
    public void TheTraySaysWhileAMeetingIsRecorded()
    {
        var previous = SynchronizationContext.Current;
        var context = new PostedWork();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            using var tray = new WindowsTrayIcon();
            var notify = (NotifyIcon)typeof(WindowsTrayIcon)
                .GetField("_notifyIcon", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tray)!;
            tray.SetStatus("ready");
            var resting = notify.Icon;

            tray.SetMeetingRecordingState(true, TimeSpan.FromSeconds(3));
            context.Run();
            Assert.Equal("EnviousWispr: recording a meeting", notify.Text);
            Assert.NotSame(resting, notify.Icon);

            // The app sets the words before the state, going in and coming out.
            tray.SetStatus("Listening");
            tray.SetState(TrayIconState.Recording);
            Assert.Equal("EnviousWispr: Listening", notify.Text);
            tray.SetStatus("ready");
            tray.SetState(TrayIconState.Idle);
            Assert.Equal("EnviousWispr: recording a meeting", notify.Text);

            tray.SetMeetingRecordingState(false, TimeSpan.Zero);
            context.Run();
            Assert.Same(resting, notify.Icon);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Theory] // #754: the screen before joining holds the microphone too.
    [InlineData("ms-teams", "Microsoft Teams")]
    [InlineData("msedge", "Meeting | Microsoft Teams")]
    public async Task TeamsStartsByItselfOnlyOnceItsLeaveButtonShows(string program, string title)
    {
        var rig = new Rig();
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, await rig.PollAsync(program, title));
        rig.Button = Task.FromResult(true);
        Assert.Equal(CallDetectionActionKind.StartAutoRecording, await rig.PollAsync(program, title));
        Assert.Equal(CallDetectionActionKind.None, await rig.PollAsync(program, title));

        // Record pressed in that same moment, and a button that hides mid-call: the recording goes on.
        rig.Recording = true;
        rig.Detector.NotifyRecordingStartedManually();
        rig.Button = Task.FromResult(false);
        for (var poll = 0; poll < 6; poll++)
        {
            Assert.Equal(CallDetectionActionKind.None, await rig.PollAsync(program, title));
        }

        Assert.Equal(2, rig.ButtonReads);
        await rig.PollAsync(null, title);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, await rig.PollAsync(null, title));
    }

    [Fact] // #914: Teams calls from a child program, and the two programs are one call.
    public async Task TheTeamsCallingProgramIsTeamsAndOneCallWithTheApp()
    {
        var rig = new Rig(MeetingCallDetectionMode.Ask);
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, await rig.PollAsync("ms-teams_modulehost", "Calendar"));
        Assert.False(CallAppCatalog.HasSecondCall(
            [new(11, "ms-teams"), new(12, "ms-teams_modulehost")], []));

        rig.Detector.NotifyAskDismissed();
        string[] programs = ["ms-teams", "ms-teams_modulehost", "ms-teams"];
        foreach (var program in programs)
        {
            Assert.Equal(CallDetectionActionKind.None, await rig.PollAsync(program, "Calendar"));
            Assert.Equal("Microsoft Teams", rig.Detector.LatestSignal?.AppName);
        }
    }

    [Fact]
    public async Task NotNowOnTheTeamsCardHoldsWhenTheButtonShows()
    {
        var rig = new Rig();
        await rig.PollAsync("ms-teams", "Microsoft Teams");
        rig.Detector.NotifyAskDismissed();
        rig.Button = Task.FromResult(true);

        // Ten minutes of polls: a declined call cannot start, so its window is not read again.
        for (var poll = 0; poll < 200; poll++)
        {
            Assert.Equal(CallDetectionActionKind.None, await rig.PollAsync("ms-teams", "Microsoft Teams"));
        }

        Assert.Equal(1, rig.ButtonReads);
    }

    [Fact]
    public async Task AButtonNotFoundIsAskedForLessOftenUntilTheNextCall()
    {
        var rig = new Rig();

        // Ten minutes of polls: every 3 seconds for the first two, then every 15.
        for (var poll = 0; poll < 200; poll++)
        {
            await rig.PollAsync("ms-teams", "Microsoft Teams");
        }

        Assert.Equal(72, rig.ButtonReads);
        await rig.PollAsync(null, "Microsoft Teams");
        await rig.PollAsync("ms-teams", "Microsoft Teams");
        await rig.PollAsync("ms-teams", "Microsoft Teams");
        Assert.Equal(74, rig.ButtonReads);
    }

    [Fact]
    public async Task AButtonReadThatNeverAnswersHoldsNothingUp()
    {
        var rig = new Rig { Button = new TaskCompletionSource<bool>().Task, Recording = true };
        rig.Detector.NotifyRecordingStartedManually();
        for (var poll = 0; poll < 6; poll++)
        {
            Assert.Equal(CallDetectionActionKind.None, await rig.PollAsync("ms-teams", "Microsoft Teams"));
        }

        Assert.Equal(1, rig.ButtonReads);
        await rig.PollAsync(null, "Microsoft Teams");
        Assert.Equal(CallDetectionActionKind.None, await rig.PollAsync(null, "Microsoft Teams"));

        rig.Recording = false;
        rig.Detector.NotifyRecordingStopped();
        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, await rig.PollAsync("ms-teams", "Microsoft Teams"));
    }

    [Fact]
    public async Task ASeenButtonCountsOnlyUntilAnotherCallOrOff()
    {
        var rig = new Rig();
        await rig.PollAsync("ms-teams", "Microsoft Teams");
        rig.Button = Task.FromResult(true);
        await rig.PollAsync("ms-teams", "Microsoft Teams");
        await rig.PollAsync("discord", "general - Discord");
        await rig.PollAsync("ms-teams", "Microsoft Teams");
        Assert.Equal(3, rig.ButtonReads);

        rig.Mode = MeetingCallDetectionMode.Off;
        await rig.PollAsync("ms-teams", "Microsoft Teams");
        rig.Mode = MeetingCallDetectionMode.AutoStart;
        await rig.PollAsync("ms-teams", "Microsoft Teams");
        Assert.Equal(4, rig.ButtonReads);
    }

    [Theory]
    [InlineData(MeetingCallDetectionMode.Ask)]
    [InlineData(MeetingCallDetectionMode.Off)]
    public async Task OnlyAutomaticStartReadsAButtonWhileNothingRecords(MeetingCallDetectionMode mode)
    {
        var rig = new Rig(mode);
        await rig.PollAsync("ms-teams", "Microsoft Teams");

        Assert.Equal(0, rig.ButtonReads);
    }

    /// <summary>Each entry is a program on the microphone and the title of its window.</summary>
    [Theory]
    [InlineData(true, false, "zoom=Zoom Meeting")]
    [InlineData(true, true, "ms-teams=Microsoft Teams")]
    [InlineData(true, true, "chrome=Meet - abc-defg-hij")]
    [InlineData(false, false, "ms-teams=Microsoft Teams")]
    [InlineData(false, false, "chrome=Meet - abc-defg-hij")]
    [InlineData(false, true, "zoom=Zoom Workplace")]
    [InlineData(false, true, "discord=general - Discord")]
    [InlineData(false, true, "chrome=Calls - Google Voice")]
    [InlineData(false, true, "zoom=Zoom Meeting", "chrome=Meet - abc-defg-hij")]
    [InlineData(false, true, "chrome=Meet - abc-defg-hij", "chrome=Meeting | Microsoft Teams")]
    public async Task AHandStartTakesUpOnlyASoleJoinedCall(bool takenUp, bool button, params string[] live)
    {
        var rig = new Rig { Recording = true, Button = Task.FromResult(button) };
        rig.Detector.NotifyRecordingStartedManually();
        for (var poll = 0; poll < 6; poll++)
        {
            await rig.PollAllAsync(live);
        }

        await rig.PollAllAsync();
        Assert.Equal(
            takenUp ? CallDetectionActionKind.ShowEndCountdown : CallDetectionActionKind.None,
            await rig.PollAllAsync());
    }

    [Fact]
    public async Task ABrowserCallTakenUpOutlastsATabSwitch()
    {
        var rig = new Rig { Recording = true, Button = Task.FromResult(true) };
        rig.Detector.NotifyRecordingStartedManually();
        await rig.PollAsync("chrome", Meet);
        for (var poll = 0; poll < 6; poll++)
        {
            Assert.Equal(CallDetectionActionKind.None, await rig.PollAsync("chrome", Docs));
        }
    }

    [Fact]
    public void ACallLongAfterAHandStartIsNotTakenUp()
    {
        var call = new CallTimeline(null);

        Assert.Equal(CallDetectionActionKind.None, call.At(2400, call.Zoom));
        Assert.Equal(CallDetectionActionKind.None, call.At(2460, null));
        Assert.Equal(CallDetectionActionKind.None, call.At(2462, null));
    }

    [Fact]
    public void KeepRecordingFollowsTheCallAgainOnceItIsBackOnTheMicrophone()
    {
        var call = new CallTimeline("zoom");
        Assert.Equal(CallDetectionActionKind.None, call.At(20, null));
        Assert.Equal(CallDetectionActionKind.None, call.At(21, call.Zoom));
        call.At(30, null);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, call.At(32, null));
        call.Policy.NotifyKeepRecording();
        call.Policy.NotifyKeepRecording();

        // The microphone stays free, then another app takes and frees it: neither counts.
        Assert.Equal(CallDetectionActionKind.None, call.At(200, null));
        call.At(210, new("Slack", "slack", false, 12));
        call.At(220, null);
        Assert.Equal(CallDetectionActionKind.None, call.At(222, null));

        call.At(230, call.Zoom);
        call.At(240, null);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, call.At(242, null));
        call.Policy.NotifyEndCountdownShown(T0.AddSeconds(242));
        Assert.Equal(CallDetectionActionKind.DismissEndCountdown, call.At(248, call.Zoom));
    }

    [Fact]
    public void KeepRecordingIsNotRearmedByAnotherRoomOfTheSameService()
    {
        var call = new CallTimeline(null);
        var room = new DetectedCallSignal("Google Meet", "chrome", true, 7, CallingRoomKey: "abc");
        call.At(1, room);
        call.At(20, null);
        call.At(22, null);
        call.Policy.NotifyKeepRecording();

        call.At(30, room with { CallingRoomKey = "xyz" });
        call.At(40, null);
        Assert.Equal(CallDetectionActionKind.None, call.At(42, null));
    }

    [Fact]
    public void KeepRecordingHoldsWithNoCallOnRecord()
    {
        var call = new CallTimeline(null);
        call.Policy.NotifyRecordingStartedFromAsk("Zoom", T0);
        call.At(20, null);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, call.At(22, null));
        call.Policy.NotifyKeepRecording();

        call.At(30, null);
        Assert.Equal(CallDetectionActionKind.None, call.At(40, null));
    }

    [Fact]
    public void KeepOnTheQuietCardFollowsTheCallAtOnce()
    {
        var call = new CallTimeline("zoom");
        call.At(20, call.Zoom, sound: false);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, call.At(620, call.Zoom, sound: false));
        call.Policy.NotifyKeepRecording();
        call.Policy.NotifyKeepRecording();

        call.At(640, null);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, call.At(642, null));
    }

    [Fact]
    public void TheQuietCardLeavesOnAnySoundWhileTheMicrophoneIsFree()
    {
        var call = new CallTimeline("zoom");
        call.At(20, null);
        call.At(22, null);
        call.Policy.NotifyKeepRecording();
        call.At(30, null, sound: false);
        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, call.At(640, null, sound: false));

        Assert.Equal(CallDetectionActionKind.DismissEndCountdown, call.At(645, null));
    }

    /// <summary>A recording started by hand, with Zoom live at the press or with no call.</summary>
    private sealed class CallTimeline
    {
        public CallTimeline(string? live) =>
            Policy.NotifyRecordingStartedManually(MeetingCallDetectionMode.Ask, live is null ? null : Zoom, T0);

        public CallDetectionPolicy Policy { get; } = new();

        public DetectedCallSignal Zoom { get; } = new("Zoom", "zoom", false, 11);

        public CallDetectionActionKind At(int seconds, DetectedCallSignal? call, bool sound = true) =>
            Policy.Evaluate(T0.AddSeconds(seconds), MeetingCallDetectionMode.Ask, call, true, false, sound).Action;
    }

    [Fact]
    public async Task APressWhileStoppingDoesNothing()
    {
        var directory = Directory.CreateTempSubdirectory("ew-698-").FullName;
        try
        {
            using var store = new MeetingStore(Path.Combine(directory, "Meetings"));
            using var history = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();
            var recorder = new HeldRecorder();
            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                recorder, store, history, arbiter, () => null, () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null), () => [], _ => null, () => false,
                () => arbiter.CurrentBackgroundToken, () => 30));
            await coordinator.StartMeetingAsync();
            Assert.Equal(MeetingPress.Stop, coordinator.NextPress);

            var stopping = coordinator.StopMeetingAsync();
            Assert.Equal((false, MeetingPress.Nothing), (coordinator.IsRecording, coordinator.NextPress));
            recorder.Release.SetResult();
            await stopping;

            Assert.Equal(MeetingPress.Start, coordinator.NextPress);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>The real detector in Auto mode over a fake microphone list and window list.</summary>
    private sealed class Rig : ICaptureSessionSource, IOpenWindowSource
    {
        private IReadOnlyList<ActiveCaptureProcess> _captures = [];
        private IReadOnlyList<OpenWindowInfo> _windows = [];
        private CallDetectionActionKind _last;

        private readonly Deterministic.ManualClock _clock = new();

        public Rig(MeetingCallDetectionMode mode = MeetingCallDetectionMode.AutoStart)
        {
            Mode = mode;
            Detector = new WindowsCallDetector(
                this, this, () => Mode, () => Recording, () => false, _clock,
                showsLeaveButton: (_, _) =>
                {
                    ButtonReads++;
                    return Button;
                });
            Detector.DecisionRaised += decision => _last = decision.Action;
        }

        public WindowsCallDetector Detector { get; }

        public MeetingCallDetectionMode Mode { get; set; }

        public bool Recording { get; set; }

        /// <summary>What a read of the call window's leave button answers.</summary>
        public Task<bool> Button { get; set; } = Task.FromResult(false);

        public int ButtonReads { get; private set; }

        public Task<CallDetectionActionKind> PollAsync(string? program, string title) => PollAsync(
            program is null ? [] : [new ActiveCaptureProcess(11, program)],
            [new OpenWindowInfo(10, program ?? "chrome", title)]);

        public Task<CallDetectionActionKind> PollAllAsync(params string[] live)
        {
            var calls = live.Select(entry => entry.Split('=', 2)).ToList();
            return PollAsync(
                [.. calls.Select(call => call[0]).Distinct().Select((program, index) => new ActiveCaptureProcess(11 + index, program))],
                [.. calls.Select(call => new OpenWindowInfo(10, call[0], call[1]))]);
        }

        /// <summary>One poll, as far after the last one as the button is read again.</summary>
        private async Task<CallDetectionActionKind> PollAsync(
            IReadOnlyList<ActiveCaptureProcess> captures,
            IReadOnlyList<OpenWindowInfo> windows)
        {
            (_captures, _windows) = (captures, windows);
            _clock.Advance(WindowsCallDetector.ButtonReadInterval);
            _last = CallDetectionActionKind.None;
            await Detector.EvaluateOnceAsync();
            return _last;
        }

        public Task<IReadOnlyList<ActiveCaptureProcess>> GetActiveCaptureProcessesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_captures);

        public IReadOnlyList<OpenWindowInfo> GetVisibleWindows() => _windows;
    }

    private sealed class HeldRecorder : IMeetingRecorder
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IMeetingRecordingSession> StartAsync(MeetingStartOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<IMeetingRecordingSession>(new Session(options.MeetingId, Release.Task));

        public Task<bool> TryMixAudioToWavAsync(
            string meetingDirectory,
            IReadOnlyList<MeetingSegmentInfo> micSegments,
            IReadOnlyList<MeetingSegmentInfo> systemSegments,
            string outputWavPath,
            CancellationToken cancellationToken = default) => Task.FromResult(false);

        private sealed class Session(Guid id, Task release) : IMeetingRecordingSession
        {
            public Guid MeetingId => id;

            public DateTimeOffset StartedAtUtc => DateTimeOffset.UtcNow;

            public MeetingTrackStatus MicStatus => MeetingTrackStatus.Captured;

            public MeetingTrackStatus SystemStatus => MeetingTrackStatus.Captured;

            public bool UsedMicOnlyFallback => false;

            public async Task<MeetingRecordingStopResult> StopAsync(CancellationToken cancellationToken = default)
            {
                await release;
                return new MeetingRecordingStopResult(MicStatus, SystemStatus, [], [], 0, false);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
