using System.Xml.Linq;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The recording overlay: where it sits, which shape shows, and the notes it shares with the meeting page.</summary>
public sealed class MeetingRecordingOverlayTests
{
    private const MeetingOverlayShape Pill = MeetingOverlayShape.Pill;
    private const MeetingOverlayShape Notes = MeetingOverlayShape.Notes;
    private const MeetingOverlayShape None = MeetingOverlayShape.None;

    private static readonly MeetingOverlayDisplay Main = new(new DisplayWorkArea(0, 0, 1920, 1040), 1, IsPrimary: true);
    private static readonly MeetingOverlayDisplay LeftOfMain =
        new(new DisplayWorkArea(-2560, -200, 0, 1200), 1.5, IsPrimary: false);

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private readonly Deterministic.ManualClock _clock = new();
    private readonly List<(Guid Id, string Text)> _written = [];
    private readonly Dictionary<Guid, string?> _disk = [];
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();

    // When these fail, the overlay opens off the screen, half behind the taskbar or somewhere the person did not put it.
    [Fact]
    public void UntilItIsMovedItSitsInTheTopRightCornerOfTheMainDisplay()
    {
        MeetingOverlayDisplay[] displays = [LeftOfMain, Main];

        Assert.Equal(new MeetingOverlayBounds(1620, 20, 280, 48, 1), MeetingOverlayPlacement.Fit(null, Pill, displays));
        Assert.Equal(new MeetingOverlayBounds(1520, 20, 380, 340, 1), MeetingOverlayPlacement.Fit(null, Notes, displays));
        Assert.Equal(
            new MeetingOverlayBounds(1920 - 30 - 420, 30, 420, 72, 1.5),
            MeetingOverlayPlacement.Fit(null, Pill, [Main with { Scale = 1.5 }]));
        Assert.Null(MeetingOverlayPlacement.Fit(null, Pill, []));
    }

    [Theory]
    [InlineData(900, 300, 620, 300)] // inside: exactly where it was put
    [InlineData(100, 300, 0, 300)] // left edge
    [InlineData(2000, 300, 1640, 300)] // right edge
    [InlineData(900, -30, 620, 0)] // top edge
    [InlineData(900, 1030, 620, 992)] // bottom edge
    [InlineData(-5000, 5000, 0, 992)] // a display that is gone: the nearest corner
    public void ItIsAlwaysFullyInsideTheWorkArea(int right, int top, int left, int fittedTop)
    {
        var bounds = MeetingOverlayPlacement.Fit(new MeetingOverlayPlace(right, top), Pill, [Main])!.Value;

        Assert.Equal((left, fittedTop), (bounds.Left, bounds.Top));
    }

    [Fact]
    public void ItStaysOnItsOwnDisplayAtThatDisplaysScale()
    {
        MeetingOverlayDisplay[] both = [Main, LeftOfMain];
        var place = new MeetingOverlayPlace(-40, -100);

        var there = MeetingOverlayPlacement.Fit(place, Notes, both)!.Value;
        Assert.Equal(new MeetingOverlayBounds(-40 - 570, -100, 570, 510, 1.5), there);
        Assert.Equal(place, there.Place);

        // Mostly on the left display with its edge over the border: it goes back, not across.
        Assert.Equal(-420, MeetingOverlayPlacement.Fit(new MeetingOverlayPlace(50, 10), Pill, both)!.Value.Left);

        // That display is unplugged, then back: the remembered place is used again.
        Assert.Equal(new MeetingOverlayBounds(0, 0, 380, 340, 1), MeetingOverlayPlacement.Fit(place, Notes, [Main]));
        Assert.Equal(there, MeetingOverlayPlacement.Fit(place, Notes, both));
    }

    [Fact]
    public void OpeningTheNotesCardBesideTheBorderStaysOnThePillsDisplay()
    {
        MeetingOverlayDisplay[] leftFirst = [LeftOfMain, Main];
        var place = new MeetingOverlayPlace(280, 300); // the pill against the left edge of the main display

        Assert.Equal(new MeetingOverlayBounds(0, 300, 280, 48, 1), MeetingOverlayPlacement.Fit(place, Pill, leftFirst));
        Assert.Equal(new MeetingOverlayBounds(0, 300, 380, 340, 1), MeetingOverlayPlacement.Fit(place, Notes, leftFirst));
    }

    // When this fails, pressing Notes throws the overlay onto the other of two displays that stand above each other.
    [Fact]
    public void OpeningTheNotesCardAtTheBottomStaysOnThePillsDisplayAndADropCountsTheCardItself()
    {
        var below = new MeetingOverlayDisplay(new DisplayWorkArea(0, 1080, 1920, 2120), 1, IsPrimary: false);
        var place = new MeetingOverlayPlace(1920, 992); // the pill at the bottom of the upper display

        Assert.Equal(new MeetingOverlayBounds(1540, 700, 380, 340, 1), MeetingOverlayPlacement.Fit(place, Notes, [Main, below]));
        Assert.Equal(new MeetingOverlayBounds(1540, 1080, 380, 340, 1), MeetingOverlayPlacement.Drop(place, Notes, [Main, below]));

        // At 250 percent the lower display holds the middle of the pill too: every shape stays with the corner.
        var large = below with { Scale = 2.5 };
        var between = new MeetingOverlayPlace(1920, 1030);
        var upper = Main with { WorkArea = new DisplayWorkArea(0, 0, 1920, 1080) };
        Assert.Equal(1, MeetingOverlayPlacement.Fit(between, Pill, [large, upper])!.Value.Scale);
        Assert.Equal(1, MeetingOverlayPlacement.Fit(between, Notes, [large, upper])!.Value.Scale);
        Assert.Equal(between, MeetingOverlayPlacement.Drop(between, Pill, [large, upper])!.Value.Place);
    }

    [Fact]
    public void BothShapesShareTheTopRightCornerAndKeepTheButtonsVisibleOnASmallDisplay()
    {
        var place = new MeetingOverlayPlace(1500, 200);
        Assert.Equal(place, MeetingOverlayPlacement.Fit(place, Pill, [Main])!.Value.Place);
        Assert.Equal(place, MeetingOverlayPlacement.Fit(place, Notes, [Main])!.Value.Place);

        var tiny = new MeetingOverlayDisplay(new DisplayWorkArea(0, 0, 300, 200), 1, IsPrimary: true);
        Assert.Equal(new MeetingOverlayPlace(300, 0), MeetingOverlayPlacement.Fit(place, Notes, [tiny])!.Value.Place);
    }

    // When these fail, a hidden overlay comes back during the call, or Max Stealth shows a window.
    [Theory]
    [InlineData(MeetingOverlayMode.MaxStealth, None)]
    [InlineData(MeetingOverlayMode.FloatingPill, Pill)]
    [InlineData(MeetingOverlayMode.NotesOverlay, Notes)]
    [InlineData((MeetingOverlayMode)99, None)]
    public void EachModeShowsItsShapeOnlyWhileRecording(MeetingOverlayMode mode, MeetingOverlayShape shape)
    {
        var idle = new MeetingOverlayState().WithMode(mode);

        Assert.Equal(None, idle.Shape);
        Assert.Equal(None, idle.Expand().WithRecording(null).Shape);
        Assert.Equal(shape, idle.WithRecording(_a).Shape);
        Assert.Equal(None, idle.WithRecording(_a).WithRecording(null).Shape);
    }

    [Theory]
    [InlineData(MeetingOverlayMode.FloatingPill, Pill)]
    [InlineData(MeetingOverlayMode.NotesOverlay, Notes)]
    public void AChoiceLastsForThisMeetingInThisMode(MeetingOverlayMode mode, MeetingOverlayShape start)
    {
        var recording = new MeetingOverlayState().WithMode(mode).WithRecording(_a);
        Assert.Equal(Notes, recording.Expand().Shape);
        Assert.Equal(Pill, recording.Expand().Collapse().Shape);

        foreach (var chosen in new[] { recording.Expand(), recording.Collapse(), recording.Hide() })
        {
            Assert.Equal(chosen.Shape, chosen.WithMode(mode).WithRecording(_a).Shape); // nothing changed
            Assert.Equal(start, chosen.WithRecording(_b).Shape);
            Assert.Equal(start, chosen.WithRecording(null).WithRecording(_a).Shape);
            Assert.Equal(start, chosen.WithMode(MeetingOverlayMode.MaxStealth).WithMode(mode).Shape);
        }

        Assert.Equal(None, recording.Hide().Expand().Shape); // a late click on a hidden window
        Assert.Equal(None, recording.WithMode(MeetingOverlayMode.MaxStealth).Expand().Shape);
    }

    // When these fail, notes typed during a call are lost or replaced by older ones.
    [Fact]
    public async Task ItSavesHalfASecondAfterTheLastChange()
    {
        var saved = new Deterministic.Milestone();
        var draft = Draft(onSaved: saved.Increment);
        using var card = await draft.OpenAsync(_a);

        card.Type("one");
        Assert.Equal(MeetingNotesStatus.Editing, card.Status);
        _clock.Advance(TimeSpan.FromMilliseconds(300));
        card.Type("one two");
        _clock.Advance(TimeSpan.FromMilliseconds(499));
        Assert.Equal(TimeSpan.FromMilliseconds(1), _clock.NextDue);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await saved.WhenAtLeast(1).WaitAsync(WaitLimit);

        await Settled(draft.FlushAsync(_a)); // nothing is left to write a second time
        Assert.Equal((_a, "one two"), Assert.Single(_written));
        Assert.Equal(MeetingNotesStatus.Saved, card.Status);
    }

    [Fact]
    public async Task TwoBoxesShowTheSameNotesAndKeepEachOthersWords()
    {
        _disk[_a] = "start";
        var draft = Draft();
        using var page = await draft.OpenAsync(_a);
        using var card = await draft.OpenAsync(_a);
        var pageBox = page.Take(null);
        var cardBox = card.Take(null);
        page.TextChanged += () => pageBox = page.Take(pageBox);
        card.TextChanged += () => cardBox = card.Take(cardBox);

        card.Type(cardBox = "start\rcard"); // the line end a text box writes
        Assert.Equal("start\ncard", pageBox);
        page.Type(pageBox); // the page box reports the text it was given, late
        Assert.Equal("start\rcard", cardBox);

        // Typed on the page, and the card changes before the page box has reported it.
        pageBox = "start\ncard, page";
        card.Type(cardBox = "start\rcard!");
        Assert.Equal("start\ncard!\n, page", pageBox);
        Assert.Equal(pageBox, cardBox);

        Assert.Equal(MeetingPageSave.Saved, await draft.FlushAsync(_a));
        Assert.Equal((_a, pageBox), Assert.Single(_written));
    }

    [Fact]
    public async Task ARefusedSaveKeepsTheTextSaysSoAndIsTriedAgain()
    {
        var works = false;
        var draft = Draft(save: (_, text) => works ? Task.FromResult(true) : throw new IOException(text));
        var card = await draft.OpenAsync(_a);
        card.Type("kept");

        Assert.Equal(MeetingPageSave.Refused, await draft.FlushAsync(_a));
        Assert.Equal(MeetingNotesStatus.Refused, card.Status);
        Assert.False(await draft.FlushAllAsync());
        card.Dispose(); // the call ends with the disk still full
        Assert.Equal(_a, draft.UnsavedMeetingId); // what Quit asks about, also with no box open

        using var page = await draft.OpenAsync(_a);
        Assert.Equal(("kept", MeetingNotesStatus.Refused), (page.Take(null), page.Status));
        works = true;
        await page.TryAgainAsync();
        Assert.Equal(MeetingNotesStatus.Saved, page.Status);
        Assert.True(await draft.FlushAllAsync());
        Assert.Null(draft.UnsavedMeetingId);
    }

    [Fact]
    public async Task StopWaitsForTheSaveOnItsWayAndWritesWhatCameAfterIt()
    {
        var first = new TaskCompletionSource<bool>();
        var draft = Draft(save: (_, _) => _written.Count == 1 ? first.Task : Task.FromResult(true));
        using var card = await draft.OpenAsync(_a);
        card.Type("one");
        var onItsWay = draft.FlushAsync(_a);
        card.Type(string.Empty); // typed back to what the disk has, with the write still out
        Assert.Equal(_a, draft.UnsavedMeetingId);
        card.Type("one two");
        var stop = draft.FlushAsync(_a);

        Assert.False(stop.IsCompleted);
        Assert.Equal(_a, draft.UnsavedMeetingId); // Quit asks about a save that hangs, too
        Assert.Single(_written);
        first.SetResult(true);
        Assert.Equal(MeetingPageSave.Saved, await Settled(onItsWay));
        Assert.Equal(MeetingPageSave.Saved, await Settled(stop));
        Assert.Equal([(_a, "one"), (_a, "one two")], _written);
    }

    [Fact]
    public async Task AnotherMeetingOpenedWhileASaveRunsGetsNothingOfTheFirst()
    {
        _disk[_b] = "bravo";
        var slow = new TaskCompletionSource<bool>();
        var draft = Draft(save: (id, _) => id == _a ? slow.Task : Task.FromResult(true));
        var first = await draft.OpenAsync(_a);
        first.Type("alpha");
        first.Dispose();
        using var second = await draft.OpenAsync(_b);
        first.Type("late"); // the old box reports once more

        Assert.Equal(("bravo", MeetingNotesStatus.Ready), (second.Take(null), second.Status));
        second.Type("bravo and more");
        Assert.Equal(MeetingPageSave.Saved, await draft.FlushAsync(_b));
        using var back = await draft.OpenAsync(_a);
        Assert.Equal("alpha", back.Take(null)); // not read from a disk that does not have it yet
        slow.SetResult(true);
        await Settled(draft.FlushAsync(_a));
        Assert.Equal([(_a, "alpha"), (_b, "bravo and more")], _written);
    }

    [Fact]
    public async Task NotesThatCannotBeReadAreNeverReplacedAndADeletedMeetingIsNotWrittenBack()
    {
        _disk[_a] = null;
        var draft = Draft();
        using var card = await draft.OpenAsync(_a);
        card.Type("typed over them");
        Assert.Equal(MeetingNotesStatus.Unreadable, card.Status);
        Assert.Equal(MeetingPageSave.Nothing, await draft.FlushAsync(_a));

        _disk[_a] = "readable again";
        await card.TryAgainAsync();
        Assert.Equal(("readable again", MeetingNotesStatus.Ready), (card.Take(null), card.Status));

        card.Type("more");
        draft.Forget(_a);
        card.Dispose();
        Assert.True(await draft.FlushAllAsync());
        Assert.Empty(_written);
    }

    // When this fails, a person who cannot see the picture on a button does not hear or read what it does.
    [Fact]
    public void EveryPictureButtonHasTheSameNameAndTooltip()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "EnviousWispr.Windows.slnx")))
        {
            root = root.Parent;
        }

        var markup = XDocument.Load(Path.Combine(
            root!.FullName, "src", "Production", "EnviousWispr.App", "Overlay", "MeetingRecordingOverlayWindow.xaml"));
        var buttons = markup.Descendants()
            .Where(element => element.Name.LocalName == "Button" && element.Attribute("Content") is null)
            .ToArray();

        Assert.All(buttons, button => Assert.Equal(
            (string?)button.Attribute("AutomationProperties.Name"),
            (string?)button.Attribute("ToolTipService.ToolTip")));
        Assert.Equal(
            [
                ("MeetingOverlayNotesButton", "{l:T Text='Notes'}"),
                ("MeetingOverlayPillStopButton", "{l:T Text='Stop recording'}"),
                ("MeetingOverlayPillHideButton", "{l:T Text='Hide overlay'}"),
                ("MeetingOverlayCollapseButton", "{l:T Text='Collapse to pill'}"),
                ("MeetingOverlayHistoryButton", "{l:T Text='Open in History'}"),
                ("MeetingOverlayCardStopButton", "{l:T Text='Stop recording'}"),
                ("MeetingOverlayCardHideButton", "{l:T Text='Hide overlay'}"),
            ],
            buttons.Select(button => (
                (string?)button.Attribute(x + "Name"), (string?)button.Attribute("AutomationProperties.Name"))));
    }

    private static Task<MeetingPageSave> Settled(Task<MeetingPageSave> save) => save.WaitAsync(WaitLimit);

    private MeetingNotesDraft Draft(Func<Guid, string, Task<bool>>? save = null, Action? onSaved = null) => new(
        id => Task.FromResult(_disk.GetValueOrDefault(id, string.Empty)),
        async (id, text) =>
        {
            _written.Add((id, text));
            var saved = save is null || await save(id, text);
            onSaved?.Invoke();
            return saved;
        },
        _clock);
}
