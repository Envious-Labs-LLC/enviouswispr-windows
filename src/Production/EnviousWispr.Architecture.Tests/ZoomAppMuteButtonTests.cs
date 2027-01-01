using EnviousWispr.Core.Meetings;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

// Part of the mute-following class so these run one at a time with the tests that set the override variable.
/// <summary>
/// The Zoom app's mute state read through the older accessibility interface (#901). The trees have the shape
/// read from Zoom Workplace 7.2.5, with a made-up name. A wrong "muted" stops a person's voice being recorded.
/// </summary>
public sealed partial class Wave7BEnviousMeetMuteAndClarityTests
{
    private const int Button = 43;
    private const int Invisible = 0x8000;
    private const string Muted = "Unmute, currently muted, Alt+A, Unmute my audio (Alt+A).";
    private const string Unmuted = "Mute, currently unmuted, Alt+A, Noise removal is on. Mute my audio (Alt+A)";
    private const string TileMuted = "Video content Sample Person(Host, me), Computer audio muted,Video off";
    private const string TileUnmuted = "Video content Sample Person(Host, me), Computer audio unmuted,Video off";

    [Fact]
    public void TheWordsOfEveryShippedLanguageTellMutedFromUnmuted()
    {
        Assert.Equal(17, ZoomAppMuteButton.Languages.Count);
        foreach (var words in ZoomAppMuteButton.Languages)
        {
            var me = $"Sample Person ({words.Me}), ";
            Assert.Equal(CallSelfMuteState.Muted, ReadOnce(Toolbar(words.ButtonMuted + ", Alt+A"), Tile(me + words.TileMuted)));
            Assert.Equal(CallSelfMuteState.Unmuted, ReadOnce(Toolbar(words.ButtonUnmuted + ", Alt+A"), Tile(me + words.TileUnmuted)));
        }
    }

    [Theory]
    [InlineData(Muted, TileUnmuted)]
    [InlineData(Unmuted, TileMuted)]
    public void AButtonAndATileThatDisagreeGiveNoAnswer(string button, string tile) =>
        Assert.Equal(CallSelfMuteState.Unknown, ReadOnce(Toolbar(button), Tile(tile)));

    [Fact]
    public void TwoToolbarsThatDisagreeGiveNoAnswer() =>
        Assert.Equal(CallSelfMuteState.Unknown, ReadOnce(Toolbar(Muted), Toolbar(Unmuted)));

    [Fact]
    public void OnlyAnElementOnScreenMaySayMuted()
    {
        Assert.Equal(CallSelfMuteState.Unknown, ReadOnce(Toolbar(Muted, Invisible)));
        Assert.Equal(CallSelfMuteState.Unknown, ReadOnce(Toolbar(Muted, 0x10000)));
        Assert.Equal(CallSelfMuteState.Unmuted, ReadOnce(Toolbar(Unmuted, Invisible)));

        // The toolbar hides while the mouse rests: the tile proven beside it still says so.
        var toolbar = Toolbar(Unmuted);
        var tile = Tile(TileUnmuted);
        var reader = new ZoomAppMuteButton(new FakeZoom(toolbar, tile), new StoppedClock());
        Assert.Equal(CallSelfMuteState.Unmuted, reader.Read(CancellationToken.None));
        toolbar.IsShown = false;
        tile.Root.Name = TileMuted;
        Assert.Equal(CallSelfMuteState.Muted, reader.Read(CancellationToken.None));
    }

    [Fact]
    public void ATileNeverProvenBesideTheButtonCannotSayMuted()
    {
        Assert.Equal(CallSelfMuteState.Unknown, ReadOnce(Tile(TileMuted)));

        // Another muted participant who typed "(me)" into their name agrees with a muted button, then is all that
        // is left on screen.
        var toolbar = Toolbar(Muted);
        var other = Tile("Video content Another Person (me), Computer audio muted,Video off");
        var reader = new ZoomAppMuteButton(new FakeZoom(toolbar, other), new StoppedClock());
        Assert.Equal(CallSelfMuteState.Muted, reader.Read(CancellationToken.None));

        toolbar.IsShown = false;

        Assert.Equal(CallSelfMuteState.Unknown, reader.Read(CancellationToken.None));
    }

    [Fact]
    public void ATileThatSaysMutedBesideAnUnmutedButtonMustBeProvenAgain()
    {
        var toolbar = Toolbar(Unmuted);
        var tile = Tile(TileUnmuted);
        var reader = new ZoomAppMuteButton(new FakeZoom(toolbar, tile), new StoppedClock());
        Assert.Equal(CallSelfMuteState.Unmuted, reader.Read(CancellationToken.None));

        tile.Root.Name = TileMuted;
        Assert.Equal(CallSelfMuteState.Unknown, reader.Read(CancellationToken.None));
        toolbar.IsShown = false;

        Assert.Equal(CallSelfMuteState.Unknown, reader.Read(CancellationToken.None));
    }

    [Fact]
    public void AnElementWhoseChildrenCannotBeReadKeepsMutedBack()
    {
        ZoomWindow Broken() => new(new Node("Zoom Video Container", 10) { Unreadable = true });

        Assert.Equal(CallSelfMuteState.Unknown, ReadOnce(Toolbar(Muted), Broken()));
        Assert.Equal(CallSelfMuteState.Unmuted, ReadOnce(Toolbar(Unmuted), Broken()));
    }

    [Fact]
    public void AButtonThatReadsLikeATileIsNotATile() =>
        Assert.Equal(CallSelfMuteState.Unmuted, ReadOnce(Toolbar(Unmuted), Toolbar(TileMuted)));

    [Theory]
    [InlineData("Video content Another Person (me)(Host), Computer audio muted,Video off")]
    [InlineData("Video content Another (me) Person, Computer audio muted,Video off")]
    public void OnlyTheMarkRightBeforeTheStateMakesATileTheUsersOwn(string label) =>
        Assert.Equal(CallSelfMuteState.Unknown, ReadOnce(Toolbar(Muted, Invisible), Tile(label)));

    [Fact]
    public void ASearchThatWasCutOffCannotSayMuted()
    {
        var crowd = Enumerable.Range(0, 2000).Select(_ => new Node(string.Empty, 16)).ToArray();
        ZoomWindow Crowded() => new(new Node("Zoom Video Container", 10, 0, crowd));

        Assert.Equal(CallSelfMuteState.Unknown, ReadOnce(Toolbar(Muted), Crowded()));
        Assert.Equal(CallSelfMuteState.Unmuted, ReadOnce(Toolbar(Unmuted), Crowded()));
    }

    // Seen live on 7.2.5: the walk of Zoom's windows takes longer than its time limit more often than not.
    [Fact]
    public async Task AUiAutomationReadThatRunsOutOfTimeDoesNotHoldTheZoomAnswerBack()
    {
        using var late = new ManualResetEventSlim(initialState: false);
        var reader = new WindowsCallMuteReader(
            new Microphone([new ActiveCaptureProcess(11, "zoom")]),
            captureMuteProbe: null,
            timeProvider: null,
            visibleWindows: () => [new WindowsVisibleWindowSource.EnumeratedWindowInfo(1, 11, "zoom", "Zoom Meeting")],
            inspectWindow: (_, _) =>
            {
                late.Wait();
                return CallSelfMuteState.Unknown;
            },
            readBudget: TimeSpan.FromMilliseconds(20),
            zoomWindows: new FakeZoom(Toolbar(Muted)));

        var reading = await reader.ReadSelfMuteAsync(new DetectedCallSignal("Zoom", "zoom", false, 11));
        late.Set();

        Assert.Equal(CallSelfMuteState.Muted, reading.State);
    }

    [Fact]
    public void AWindowWithoutZoomsWordsNeitherAnswersNorCancels()
    {
        ZoomWindow Home() => new(new Node("Zoom Workplace", 9, 0,
            new Node("Mute", Button), new Node("Unmute", Button), new Node("Mute all (Alt+M)", Button),
            new Node("Another Person, Computer audio unmuted,Video off", 34),
            new Node("Another Person (Guest), Computer audio unmuted", 34)));

        Assert.Equal(CallSelfMuteState.Unknown, ReadOnce(Home()));
        Assert.Equal(CallSelfMuteState.Muted, ReadOnce(Home(), Toolbar(Muted), Home()));
    }

    [Fact]
    public void APlaceThatNowHoldsSomethingElseSaysNothingThatTime()
    {
        foreach (var replaced in new[] { 0, 1 })
        {
            var toolbar = Toolbar(Unmuted);
            var tile = Tile(TileUnmuted);
            var reader = new ZoomAppMuteButton(new FakeZoom(toolbar, tile), new StoppedClock());
            Assert.Equal(CallSelfMuteState.Unmuted, reader.Read(CancellationToken.None));
            toolbar.Root.Items[0].Items[0].Name = Muted;
            tile.Root.Name = TileMuted;
            Assert.Equal(CallSelfMuteState.Muted, reader.Read(CancellationToken.None));

            var changed = replaced == 0 ? toolbar.Root.Items[0].Items[0] : tile.Root;
            changed.Name = "Start my video, Alt+V";

            Assert.Equal(CallSelfMuteState.Unknown, reader.Read(CancellationToken.None));
            // The other element still says so, and the next read may believe it.
            Assert.Equal(CallSelfMuteState.Muted, reader.Read(CancellationToken.None));
        }
    }

    [Fact]
    public void AWindowThatIsNoLongerShownIsNotBelieved()
    {
        var toolbar = Toolbar(Muted);
        var reader = new ZoomAppMuteButton(new FakeZoom(toolbar), new StoppedClock());
        Assert.Equal(CallSelfMuteState.Muted, reader.Read(CancellationToken.None));

        toolbar.IsShown = false;

        Assert.Equal(CallSelfMuteState.Unknown, reader.Read(CancellationToken.None));
    }

    [Fact]
    public void ARepeatSearchThatIsCutOffKeepsTheAnswerAndThePlaces()
    {
        var toolbar = Toolbar(Muted);
        var clock = new StoppedClock();
        var reader = new ZoomAppMuteButton(new FakeZoom(toolbar), clock);
        var cutOff = new CancellationToken(canceled: true);

        // With nothing kept the search is not bound by the short limit.
        Assert.Equal(CallSelfMuteState.Muted, reader.Read(cutOff));
        clock.Now += TimeSpan.FromSeconds(4).Ticks;
        Assert.Equal(CallSelfMuteState.Muted, reader.Read(cutOff));

        toolbar.Root.Items[0].Items[0].Name = Unmuted;
        Assert.Equal(CallSelfMuteState.Unmuted, reader.Read(cutOff));
    }

    [Fact]
    public void AnUnfinishedRepeatThatSeesUnmutedTakesMutedBack()
    {
        var other = Toolbar(Unmuted);
        var broken = new ZoomWindow(new Node("Zoom Video Container", 10) { Unreadable = true });
        other.IsShown = broken.IsShown = false;
        var clock = new StoppedClock();
        var reader = new ZoomAppMuteButton(new FakeZoom(Toolbar(Muted), other, broken), clock);
        Assert.Equal(CallSelfMuteState.Muted, reader.Read(CancellationToken.None));

        other.IsShown = broken.IsShown = true;
        clock.Now += TimeSpan.FromSeconds(4).Ticks;

        Assert.Equal(CallSelfMuteState.Unknown, reader.Read(CancellationToken.None));
        // The next check comes before the next search: the places from before must not bring "muted" back.
        Assert.Equal(CallSelfMuteState.Unknown, reader.Read(CancellationToken.None));

        other.IsShown = broken.IsShown = false;
        clock.Now += TimeSpan.FromSeconds(2).Ticks;
        Assert.Equal(CallSelfMuteState.Muted, reader.Read(CancellationToken.None));
    }

    [Theory]
    [InlineData("zoom", "Zoom", false, CallSelfMuteState.Muted)]
    [InlineData("ms-teams", "Microsoft Teams", false, CallSelfMuteState.Unknown)]
    [InlineData("chrome", "Zoom", true, CallSelfMuteState.Unknown)]
    public async Task OnlyTheZoomAppIsAskedThisWay(string process, string app, bool browser, CallSelfMuteState expected)
    {
        var reader = Reader(process, [CallSelfMuteState.Unknown]);
        var reading = await reader.ReadSelfMuteAsync(new DetectedCallSignal(app, process, browser, 11));
        Assert.Equal(expected, reading.State);
    }

    // With nothing to read the older way (a minimized meeting), UI Automation still speaks as it did.
    [Fact]
    public async Task WithNothingFromZoomsWindowsUiAutomationStillAnswers()
    {
        var reader = new WindowsCallMuteReader(
            new Microphone([new ActiveCaptureProcess(11, "zoom")]),
            captureMuteProbe: null,
            timeProvider: null,
            visibleWindows: () => [new WindowsVisibleWindowSource.EnumeratedWindowInfo(1, 11, "zoom", "Zoom Meeting")],
            inspectWindow: (_, _) => CallSelfMuteState.Muted,
            zoomWindows: new FakeZoom());

        var reading = await reader.ReadSelfMuteAsync(new DetectedCallSignal("Zoom", "zoom", false, 11));

        Assert.Equal(CallSelfMuteState.Muted, reading.State);
    }

    // UI Automation is played by what it says of each window; the older interface always shows a muted toolbar.
    private static WindowsCallMuteReader Reader(string process, CallSelfMuteState[] uiAutomation) =>
        new(
            new Microphone([new ActiveCaptureProcess(11, process)]),
            captureMuteProbe: null,
            timeProvider: null,
            visibleWindows: () => [.. uiAutomation.Select((_, index) =>
                new WindowsVisibleWindowSource.EnumeratedWindowInfo(index + 1, 11, process, "Zoom Meeting"))],
            inspectWindow: (window, _) => uiAutomation[checked((int)window) - 1],
            zoomWindows: new FakeZoom(Toolbar(Muted)));

    private static CallSelfMuteState ReadOnce(params ZoomWindow[] windows) =>
        new ZoomAppMuteButton(new FakeZoom(windows), new StoppedClock()).Read(CancellationToken.None);

    private static ZoomWindow Toolbar(string button, int state = 0) => new(
        new Node("Meeting tools", 9, 0, new Node(string.Empty, 16, 0, new Node(button, Button, state))));

    private static ZoomWindow Tile(string name) => new(new Node(name, 16, 0));

    private sealed class Node(string name, int role, int state = 0, params Node[] children) : IZoomElement
    {
        public string Name { get; set; } = name;

        public int Role => role;

        public int State { get; set; } = state;

        public Node[] Items => children;

        public bool Unreadable { get; init; }

        public IReadOnlyList<IZoomElement>? Children() => Unreadable ? null : children;
    }

    private sealed record ZoomWindow(Node Root)
    {
        public bool IsShown { get; set; } = true;
    }

    private sealed class FakeZoom(params ZoomWindow[] windows) : IZoomWindows
    {
        public IReadOnlyList<IntPtr> Shown() =>
            [.. windows.Select((window, index) => (window, Handle: (IntPtr)(index + 1)))
                .Where(entry => entry.window.IsShown)
                .Select(entry => entry.Handle)];

        public bool IsShown(IntPtr window) => At(window).IsShown;

        public IZoomElement? Root(IntPtr window) => At(window).Root;

        private ZoomWindow At(IntPtr handle) => windows[checked((int)handle) - 1];
    }

    // Time stands still unless a test moves it, so a second read goes back to the places the first one kept.
    private sealed class StoppedClock : TimeProvider
    {
        public long Now { get; set; } = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now;
    }
}
