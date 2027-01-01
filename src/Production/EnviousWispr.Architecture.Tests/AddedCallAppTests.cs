using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Call apps a person adds to EnviousMeet. Ref: #913.</summary>
public sealed class AddedCallAppTests
{
    private const string Windows = @"C:\Windows";
    private static readonly DateTimeOffset Start = new(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);

    private static RunningProgram Program(int id, string path, int parent = 0, int startedAfter = 0, string? appId = null) =>
        new(id, path, Start.AddSeconds(startedAfter), parent, appId, Path.GetFileNameWithoutExtension(path) + " app");

    [Fact]
    public void AnUpdateInANewVersionFolderIsStillTheAppAndTheSameFileElsewhereIsNot()
    {
        var app = AddedCallApp.From(Program(1, @"C:\Apps\Acme\app-1.4.2\phone.exe"));

        Assert.True(app.Matches(Program(2, @"C:\Apps\Acme\app-1.10.0\PHONE.exe")));
        Assert.False(app.Matches(Program(3, @"C:\Apps\Other\app-1.4.2\phone.exe")));
        Assert.False(app.Matches(Program(4, @"C:\Apps\Acme\app-1.4.2\other.exe")));
    }

    [Fact]
    public void TwoAppsOfOneStorePackageStayApartAndABuiltInNameIsNotTaken()
    {
        var one = AddedCallApp.From(Program(1, @"C:\Program Files\WindowsApps\Acme_1.0\a.exe", appId: "Acme_x!One"));

        Assert.True(one.Matches(Program(2, @"C:\Program Files\WindowsApps\Acme_2.0\a.exe", appId: "Acme_x!One")));
        Assert.False(one.Matches(Program(3, @"C:\Program Files\WindowsApps\Acme_1.0\a.exe", appId: "Acme_x!Two")));
        var named = AddedCallApp.From(Program(4, @"C:\Apps\mine.exe") with { Description = "Microsoft Teams" });
        Assert.Equal("mine", named.Name);
    }

    [Theory]
    [InlineData(@"C:\Apps\Acme\resources\helper.exe", 0, "phone")] // Inside the app's folder.
    [InlineData(@"C:\Program Files (x86)\EdgeWebView\msedgewebview2.exe", 0, "phone")] // Its web view.
    [InlineData(@"C:\Elsewhere\launched.exe", 0, "launched")] // Only launched by it.
    [InlineData(@"C:\Apps\Acme\resources\helper.exe", -5, "helper")] // The "parent" started later: a reused number.
    public void AHelperCountsAsItsAppAndALaunchedProgramDoesNot(string holder, int startedAfter, string expected)
    {
        var programs = new Programs(Program(1, @"C:\Apps\Acme\phone.exe"));
        var chain = AddedCallApp.SelfAndOwners(Program(2, holder, parent: 1, startedAfter), programs, Windows);

        Assert.Equal(expected, Path.GetFileNameWithoutExtension(chain[^1].Path));
    }

    [Theory]
    [InlineData(@"C:\Apps\EnviousWispr\EnviousWispr.App.exe", AddCallAppRefusal.OwnApp)]
    [InlineData(@"C:\Apps\Chrome\chrome.exe", AddCallAppRefusal.Browser)]
    [InlineData(@"C:\Apps\Odd\oddbrowser.exe", AddCallAppRefusal.Browser)]
    [InlineData(@"C:\Apps\Zoom\zoom.exe", AddCallAppRefusal.AlreadyThere)]
    [InlineData(@"C:\Apps\Acme\phone.exe", AddCallAppRefusal.AlreadyThere)]
    [InlineData(@"C:\Windows\System32\thing.exe", AddCallAppRefusal.SharedPart)]
    [InlineData(@"C:\Apps\Java\javaw.exe", AddCallAppRefusal.SharedPart)]
    [InlineData(null, AddCallAppRefusal.Unreadable)]
    [InlineData(@"C:\Apps\Talk\talk.exe", null)]
    public void WhatCannotBeAddedSaysWhy(string? path, AddCallAppRefusal? expected)
    {
        var added = AddedCallApp.From(Program(1, @"C:\Apps\Acme\phone.exe"));
        var browsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "oddbrowser.exe" };

        Assert.Equal(expected, AddedCallApp.Refusal(path is null ? null : Program(2, path), [added], browsers, Windows));
    }

    [Fact]
    public void AProgramTooDeepToBeSavedCannotBeAdded()
    {
        var deep = Program(1, $@"C:\{new string('a', AddedCallApp.MaximumIdentityLength)}\phone.exe");

        Assert.Equal(AddCallAppRefusal.Unreadable, AddedCallApp.Refusal(deep, [], new HashSet<string>(), Windows));
    }

    [Fact]
    public void TheListHasMicrophoneUsersFirstAndNothingNobodyWouldLookFor()
    {
        var programs = new Programs(
            Program(10, @"C:\Apps\Talk\talk.exe"),
            Program(11, @"C:\Apps\Chrome\chrome.exe"),
            Program(12, @"C:\Windows\explorer.exe"),
            Program(13, @"C:\Apps\Acme\phone.exe"));

        var list = AddedCallApp.Candidates(
            [new(13, "phone"), new(99, "locked")],
            [10, 11, 12, 13, 98],
            programs,
            [],
            new HashSet<string>(),
            Windows);

        Assert.Equal(
            ["locked True Unreadable", "phone app True ", "chrome app False Browser", "talk app False "],
            list.Select(entry => $"{entry.App.Name} {entry.UsesMicrophone} {entry.Refusal}"));
    }

    [Theory]
    [InlineData(MeetingCallDetectionMode.Ask)]
    [InlineData(MeetingCallDetectionMode.AutoStart)]
    public async Task AnAddedAppIsOnlyOfferedAndItsHelperCountsForIt(MeetingCallDetectionMode mode)
    {
        var rig = new Rig(mode);

        var decision = await rig.PollAsync(Rig.Helper);

        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, decision.Action);
        Assert.Equal("phone app", decision.AppName);
        Assert.True(decision.IsAddedApp);
        Assert.Null(await rig.Detector.ProbeActiveCallAsync()); // Call mute and names never read it.
    }

    [Fact]
    public async Task ADismissedAppDoesNotBlockAnotherAddedApp()
    {
        var rig = new Rig(MeetingCallDetectionMode.Ask);
        rig.Added.Add(AddedCallApp.From(Program(30, @"C:\Apps\Other\talk.exe")));
        var talk = new ActiveCaptureProcess(30, "talk");
        Assert.Equal("phone app", (await rig.PollAsync(Rig.Phone, talk)).AppName);
        rig.Detector.NotifyAskDismissed();

        var decision = await rig.PollAsync(Rig.Phone, talk);

        Assert.Equal(CallDetectionActionKind.ShowAskPrompt, decision.Action);
        Assert.Equal("talk app", decision.AppName);
    }

    [Fact]
    public async Task ARemovedAppsCardGoes()
    {
        var rig = new Rig(MeetingCallDetectionMode.Ask);
        await rig.PollAsync(Rig.Phone);

        rig.Added.Clear();

        Assert.Equal(CallDetectionActionKind.DismissAskPrompt, (await rig.PollAsync(Rig.Phone)).Action);
    }

    [Fact]
    public async Task AKnownCallWinsAndAHandStartNeverTakesUpAnAddedApp()
    {
        var rig = new Rig(MeetingCallDetectionMode.AutoStart);
        await rig.PollAsync(Rig.Phone);

        rig.Detector.NotifyRecordingStartedManually();
        rig.Recording = true;
        await rig.PollAsync(Rig.Phone);
        await rig.PollAsync(Rig.Phone);
        // Letting go would bring the end countdown if the hand recording had taken the app up.
        Assert.Equal(CallDetectionActionKind.None, (await rig.PollAsync()).Action);

        await rig.PollAsync(Rig.Phone, new ActiveCaptureProcess(50, "zoom"));
        Assert.Equal("Zoom", rig.Detector.LatestSignal?.AppName);
    }

    [Fact]
    public async Task ARecordingStartedFromTheCardStaysWithTheAppAndSurvivesItsRemoval()
    {
        var rig = new Rig(MeetingCallDetectionMode.Ask);
        await rig.PollAsync(Rig.Phone);
        rig.Detector.NotifyRecordingStartedFromAsk("phone app");
        rig.Recording = true;

        // A new process id for its helper, and a known call beside it: still this app's recording.
        await rig.PollAsync(Rig.Helper, new ActiveCaptureProcess(50, "zoom"));
        Assert.Equal("phone app", rig.Detector.LatestSignal?.AppName);

        // It lets go: the countdown comes after the release has lasted.
        var ending = CallDetectionActionKind.None;
        for (var i = 0; i < 10 && ending == CallDetectionActionKind.None; i++)
        {
            ending = (await rig.PollAsync()).Action;
        }

        Assert.Equal(CallDetectionActionKind.ShowEndCountdown, ending);
        rig.Added.Clear();

        Assert.Equal(CallDetectionActionKind.DismissEndCountdown, (await rig.PollAsync()).Action);
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(CallDetectionActionKind.None, (await rig.PollAsync()).Action);
        }
    }

    [Fact]
    public async Task AProgramWindowsWillNotDescribeIsAskedAgainOnlyWhenItTakesTheMicrophoneAgain()
    {
        var rig = new Rig(MeetingCallDetectionMode.Ask);
        var locked = new ActiveCaptureProcess(70, "locked");

        await rig.PollAsync(locked);
        await rig.PollAsync(locked);
        Assert.Equal(1, rig.Programs.Reads.Count(id => id == 70));

        await rig.PollAsync();
        await rig.PollAsync(locked);
        Assert.Equal(2, rig.Programs.Reads.Count(id => id == 70));
    }

    [Fact]
    public void TheListStaysOnThisPcThroughExportAndImport()
    {
        var app = AddedCallApp.From(Program(1, @"C:\Apps\Acme\phone.exe"));
        var settings = AppSettings.Default with
        {
            Preferences = AppSettings.Default.Preferences with { Meetings = new(AddedCallApps: [app]) },
        };

        var profile = settings.ToPortableProfile();

        Assert.Null(profile.Preferences.EffectiveMeetings.AddedCallApps);
        Assert.Equal([app], settings.Apply(profile).Preferences.EffectiveMeetings.EffectiveAddedCallApps);
        Assert.Null(AppSettingsValidator.Validate(settings, AppErrorStage.SettingsSave));
    }

    private sealed class Programs(params RunningProgram[] running) : IRunningProgramSource
    {
        public List<int> Reads { get; } = [];

        public RunningProgram? Read(int processId)
        {
            Reads.Add(processId);
            return running.FirstOrDefault(program => program.ProcessId == processId);
        }
    }

    private sealed class Rig : ICaptureSessionSource, IOpenWindowSource
    {
        public static readonly ActiveCaptureProcess Phone = new(20, "phone");
        public static readonly ActiveCaptureProcess Helper = new(21, "msedgewebview2");

        private readonly Deterministic.ManualClock _clock = new();
        private IReadOnlyList<ActiveCaptureProcess> _captures = [];
        private CallDetectionDecision _last = CallDetectionDecision.None;

        public Rig(MeetingCallDetectionMode mode)
        {
            Added.Add(AddedCallApp.From(Program(20, @"C:\Apps\Acme\phone.exe")));
            Detector = new WindowsCallDetector(
                this, this, () => mode, () => Recording, () => false, _clock,
                addedApps: () => [.. Added], programs: Programs, windowsFolder: Windows);
            Detector.DecisionRaised += decision => _last = decision;
        }

        public List<AddedCallApp> Added { get; } = [];

        public Programs Programs { get; } = new(
            Program(20, @"C:\Apps\Acme\phone.exe"),
            Program(21, @"C:\EdgeWebView\msedgewebview2.exe", parent: 20),
            Program(30, @"C:\Apps\Other\talk.exe"));

        public WindowsCallDetector Detector { get; }

        public bool Recording { get; set; }

        public async Task<CallDetectionDecision> PollAsync(params ActiveCaptureProcess[] holders)
        {
            _captures = holders;
            _clock.Advance(WindowsCallDetector.ButtonReadInterval);
            _last = CallDetectionDecision.None;
            await Detector.EvaluateOnceAsync();
            return _last;
        }

        public Task<IReadOnlyList<ActiveCaptureProcess>> GetActiveCaptureProcessesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_captures);

        public IReadOnlyList<OpenWindowInfo> GetVisibleWindows() => [];
    }
}
