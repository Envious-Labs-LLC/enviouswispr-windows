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
        using var context = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            using var tray = new WindowsTrayIcon();
            var notify = (NotifyIcon)typeof(WindowsTrayIcon)
                .GetField("_notifyIcon", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tray)!;
            tray.SetStatus("ready");
            var resting = notify.Icon;

            tray.SetMeetingRecordingState(true, TimeSpan.FromSeconds(3));
            Application.DoEvents();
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
            Application.DoEvents();
            Assert.Same(resting, notify.Icon);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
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

        public Rig()
        {
            Detector = new WindowsCallDetector(this, this, () => MeetingCallDetectionMode.AutoStart, () => Recording, () => false);
            Detector.DecisionRaised += decision => _last = decision.Action;
        }

        public WindowsCallDetector Detector { get; }

        public bool Recording { get; set; }

        public async Task<CallDetectionActionKind> PollAsync(string? program, string title)
        {
            _captures = program is null ? [] : [new ActiveCaptureProcess(11, program)];
            _windows = [new OpenWindowInfo(10, program ?? "chrome", title)];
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
