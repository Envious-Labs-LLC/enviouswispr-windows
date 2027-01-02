using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Diagnostics;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Sending a meeting note to OneNote, over a stand-in for the program. Ref: #842.</summary>
public sealed class MeetingOneNoteTests : IAsyncLifetime, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ew-842-onenote-").FullName;
    private readonly List<NoteSendEvent> _events = [];
    private readonly MeetingNoteSendTests.HandClock _clock = new();
    private readonly Guid _id = Guid.NewGuid();
    private readonly MeetingStore _store;
    private readonly FakeOneNote _oneNote = new();
    private readonly OneNoteDestination _destination;
    private readonly NoteSendService _service;

    public MeetingOneNoteTests()
    {
        _store = new(Path.Combine(_root, "Meetings"));
        _destination = new(_root, (_oneNote.Start, () => _oneNote.Installed), _clock);
        _service = new(new(_store, _events.Add), _destination, _clock);
    }

    private static XNamespace One => OneNoteNoteText.One;

    public async Task InitializeAsync()
    {
        var made = new DateTimeOffset(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Local));
        await _store.SaveRecordAsync(
            MeetingRecord.CreateNew(_id, Guid.NewGuid(), made, FinalAsrEngine.Parakeet, "Pricing review") with
            {
                State = MeetingLifecycleState.Ready,
            });
        await _store.SaveSummaryAsync(_id, "## Decisions\n- **go**\n  - now <today>\n\n1. first\n\n- [x] done");
        await _store.SaveNotesAsync(_id, "my note");
        var section = (await _destination.ListSectionsAsync()).Sections!.First(each => each.SectionName == "Meetings");
        Assert.True(_destination.SaveOneNote(section, NoteParts.Default));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _oneNote.Release.Set();
        _store.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    // The user gets one page however often they press, and an update rewrites our box and nothing else of theirs.
    [Fact]
    public async Task ASendMakesOnePageAndAnUpdateRewritesOnlyOurBox()
    {
        Assert.True((await Send()).Succeeded);
        Assert.True((await Send()).Succeeded);
        var page = Assert.Single(_oneNote.Pages);
        page.Xml.Root!.Add(new XElement(One + "Outline", new XAttribute("objectID", "theirs"), Line("their words")));
        page.Xml.Root.Element(One + "Title")!.Descendants(One + "T").Single().Value = "Their title";
        _oneNote.Language = "de";
        await _store.SaveNotesAsync(_id, "newer");

        Assert.Equal(NotePageStatus.ChangedSinceSent, (await _service.GetStateAsync(_id)).Status);
        Assert.True((await Update()).Succeeded);

        Assert.Same(page, Assert.Single(_oneNote.Pages));
        Assert.Contains("newer", page.Words, StringComparison.Ordinal);
        Assert.DoesNotContain("my note", page.Words, StringComparison.Ordinal);
        Assert.Contains("their words", page.Words, StringComparison.Ordinal);
        Assert.Contains("now &lt;today&gt;", page.Words, StringComparison.Ordinal);
        Assert.Equal("Their title", page.Title);
        Assert.Equal((NotePageStatus.Sent, "Meetings"), await State());
        Assert.All(_events, counted => Assert.Equal(NoteApp.OneNote, counted.App));
    }

    // An item ticked on the meeting page arrives ticked, and the page says it changed until it does. Ref: #911.
    [Fact]
    public async Task ATickedActionItemArrivesTicked()
    {
        await _store.SaveSummaryAsync(_id, "## Action items\n- call Sam\n- [ ] write");
        await Send();
        var page = Assert.Single(_oneNote.Pages);
        string[] Boxes() => [.. page.Box.Descendants(One + "Tag").Select(tag => (string)tag.Attribute("completed")!)];
        Assert.Equal(["false", "false"], Boxes());

        var ticked = await _store.SetActionItemAsync(_id, await _store.LoadSummaryAsync(_id), 1, true);
        Assert.NotNull(await _store.SetActionItemAsync(_id, ticked!, 2, true));

        Assert.Equal(NotePageStatus.ChangedSinceSent, (await _service.GetStateAsync(_id)).Status);
        Assert.True((await Update()).Succeeded);
        Assert.Equal(["true", "true"], Boxes());
        Assert.Equal((NotePageStatus.Sent, "Meetings"), await State());
    }

    // What the user changed inside our box is never replaced unasked, and never by an answer about older words.
    [Theory]
    [InlineData("words")]
    [InlineData("link")]
    [InlineData("check box")]
    [InlineData("numbering")]
    [InlineData("box gone")]
    public async Task AnEditInsideOurBoxAsksFirst(string edit)
    {
        await Send();
        var page = Assert.Single(_oneNote.Pages);
        var box = page.Box;
        var line = box.Descendants(One + "T").Last();
        switch (edit)
        {
            case "words":
                line.Value = "their words";
                break;
            case "link":
                line.Value = "<a href=\"https://example.com\">" + line.Value + "</a>";
                break;
            case "check box":
                box.Descendants(One + "Tag").Single().SetAttributeValue("completed", "false");
                break;
            case "numbering":
                box.Descendants(One + "Number").Single().SetAttributeValue("numberFormat", "##)");
                break;
            default:
                box.Remove();
                break;
        }

        await _store.SaveNotesAsync(_id, "newer");
        Assert.Equal(NoteSendOutcome.Conflict, (await Update()).Outcome);
        page.Xml.Root!.Add(new XElement(One + "Outline", new XAttribute("objectID", "other"), Line("beside it")));
        if (edit != "box gone")
        {
            box.Descendants(One + "T").First().Value = "changed after the question";
            Assert.Equal(NoteSendOutcome.Conflict, (await Update(replace: true)).Outcome);
        }

        Assert.True((await Update(replace: true)).Succeeded);
        Assert.Contains("newer", page.Words, StringComparison.Ordinal);
        Assert.Contains("beside it", page.Words, StringComparison.Ordinal);
    }

    // After a lost answer the page's words say it arrived, but not that the box is still as we left it.
    [Fact]
    public async Task AnUpdateAfterALostAnswerAsksBeforeItReplaces()
    {
        await Send();
        await _store.SaveNotesAsync(_id, "newer");
        _oneNote.FailAfter = ("UpdatePage", Com(0x800706BA));
        Assert.Equal(NoteSendReason.Unsure, (await Update()).Reason);
        var line = Assert.Single(_oneNote.Pages).Box.Descendants(One + "T").Last();
        line.Value = "<a href=\"https://example.com\">" + line.Value + "</a>";

        Assert.Equal(NoteSendOutcome.Conflict, (await Update()).Outcome);

        Assert.Contains("href", line.Value, StringComparison.Ordinal);
        Assert.True((await Update(replace: true)).Succeeded);
    }

    // A copy of our page carries our mark: it is never written to.
    [Fact]
    public async Task ACopyOfThePageIsNeverWritten()
    {
        await Send();
        var copy = _oneNote.Copy(_oneNote.Pages[0]);
        var before = copy.Xml.ToString();
        _oneNote.Pages[0].Deleted = true;
        await _store.SaveNotesAsync(_id, "newer");

        Assert.Equal(NoteSendReason.NoteMissing, (await Update()).Reason);
        Assert.Equal(NoteSendReason.NoteMissing, (await _service.OpenAsync(_id)).Reason);

        Assert.Equal(before, copy.Xml.ToString());
        Assert.Empty(_oneNote.Shown);
    }

    // A closed notebook is not a deleted note; after a reopen, with every id new, the page is found again.
    [Fact]
    public async Task AClosedNotebookIsNotAMissingNote()
    {
        await Send();
        await _store.SaveNotesAsync(_id, "newer");
        _oneNote.Closed = true;

        var refused = await Update();
        Assert.Equal((NoteSendReason.FolderMissing, "Meetings"), (refused.Reason, refused.Folder));
        Assert.Equal(NoteSendReason.FolderMissing, (await _service.OpenAsync(_id)).Reason);

        _oneNote.Closed = false;
        _oneNote.Reopen();
        Assert.True((await Update()).Succeeded);
        Assert.True((await _service.OpenAsync(_id)).Succeeded);
        Assert.Equal(_oneNote.Pages[0].Id, Assert.Single(_oneNote.Shown));
    }

    [Theory]
    [InlineData("readOnly", NoteSendReason.PlaceReadOnly)]
    [InlineData("locked", NoteSendReason.NoteLocked)]
    public async Task ABarredSectionIsRefusedBeforeAnyWrite(string flag, NoteSendReason reason)
    {
        _oneNote.SectionFlag = flag;

        Assert.Equal(reason, (await Send()).Reason);

        Assert.Empty(_oneNote.Pages);
    }

    // "Try again" is safe only after a call that changed nothing.
    [Fact]
    public async Task ABusyOneNoteAndAMissingOneSaySo()
    {
        _oneNote.Fail = ("NewPage", Com(0x80010001));
        Assert.Equal(NoteSendReason.TimedOut, (await Send()).Reason);
        Assert.Null(Record().Pending);

        _oneNote.Fail = ("Start", Com(0x80040154));
        Assert.Equal(NoteSendReason.AppMissing, (await Send()).Reason);
        _oneNote.Installed = false;
        Assert.Equal(NoteSendReason.AppMissing, (await _destination.ListSectionsAsync()).Problem);

        var properties = WindowsObservabilityService.BuildMeetingNoteSentProperties(_events[^1]);
        Assert.Equal(("onenote", "app_missing"), (properties["note_app"], properties["result"]));
    }

    // A connection lost after the write: nothing is made twice, and showing the meeting starts nothing.
    [Fact]
    public async Task ALostAnswerIsLookedForOnTheNextClickOnly()
    {
        _oneNote.FailAfter = ("UpdatePage", Com(0x800706BA));
        Assert.Equal(NoteSendReason.Unsure, (await Send()).Reason);
        var started = _oneNote.Started;

        Assert.Equal(NoteSendReason.Unsure, (await _service.GetStateAsync(_id)).Reason);
        Assert.Equal(started, _oneNote.Started);

        Assert.True((await Send()).Succeeded);
        Assert.Single(_oneNote.Pages);
        Assert.Equal((NotePageStatus.Sent, "Meetings"), await State());
    }

    // "Send again" is the only button under an unconfirmed first send, so it looks before it makes a second page.
    [Fact]
    public async Task SendAgainAfterALostAnswerFindsThePageInsteadOfMakingAnother()
    {
        _oneNote.FailAfter = ("UpdatePage", Com(0x800706BA));
        Assert.Equal(NoteSendReason.Unsure, (await Send()).Reason);

        Assert.True((await _service.SendAsync(new(_id, Again: true))).Succeeded);

        Assert.Single(_oneNote.Pages);
        Assert.Equal((NotePageStatus.Sent, "Meetings"), await State());
    }

    // The user asked for another page: an update that lost its answer does not stand in for it.
    [Fact]
    public async Task SendAgainAfterALostUpdateStillMakesAnotherPage()
    {
        await Send();
        await _store.SaveNotesAsync(_id, "newer");
        _oneNote.FailAfter = ("UpdatePage", Com(0x800706BA));
        Assert.Equal(NoteSendReason.Unsure, (await Update()).Reason);

        Assert.True((await _service.SendAsync(new(_id, Again: true))).Succeeded);

        Assert.Equal(2, _oneNote.Pages.Count);
    }

    [Fact]
    public async Task APageThatNeverGotItsTextStaysUnconfirmed()
    {
        _oneNote.Fail = ("UpdatePage", Com(0x800706BA));
        Assert.Equal(NoteSendReason.Unsure, (await Send()).Reason);

        Assert.Equal(NoteSendReason.Unsure, (await Send()).Reason);

        Assert.Single(_oneNote.Pages);
    }

    [Fact]
    public async Task AnUpdateThatNeverArrivedIsWrittenAgainAfterALook()
    {
        await Send();
        await _store.SaveNotesAsync(_id, "newer");
        _oneNote.Fail = ("UpdatePage", Com(0x800706BA));
        Assert.Equal(NoteSendReason.Unsure, (await Update()).Reason);

        Assert.True((await Update()).Succeeded);

        Assert.Contains("newer", Assert.Single(_oneNote.Pages).Words, StringComparison.Ordinal);
    }

    // A OneNote that stops answering: before the write, nothing is ever written; in it, "could not confirm". Each
    // time what was started is let go again, on the thread that started it, which never holds up closing the app.
    [Theory]
    [InlineData("Hierarchy", NoteSendReason.TimedOut, 0)]
    [InlineData("UpdatePage", NoteSendReason.Unsure, 1)]
    public async Task AStuckOneNoteIsGivenUpOn(string call, NoteSendReason reason, int pages)
    {
        _oneNote.Block = call;
        var sending = Send();
        try
        {
            Assert.True(_oneNote.Entered.Wait(TimeSpan.FromSeconds(10)));
            _clock.Expire();

            // A real limit: the clock here is moved by hand, so a lost time limit would otherwise hang the run.
            Assert.Equal(reason, (await sending.WaitAsync(TimeSpan.FromSeconds(20))).Reason);
        }
        catch
        {
            _oneNote.Release.Set();
            throw;
        }

        _clock.Rewind();
        _oneNote.Block = null;
        _oneNote.Release.Set();
        // The lane is free again once a later call has been served.
        Assert.NotNull((await _destination.ListSectionsAsync()).Sections);
        Assert.Equal(pages, _oneNote.Pages.Count);
        Assert.Equal(_oneNote.Started, _oneNote.LetGo);
        Assert.True(_oneNote.OnOneBackgroundThread);
    }

    // Nothing the person wrote or named reaches the usage count or any file outside the meeting and the setup.
    [Fact]
    public async Task NoNameAndNoWordReachesTheCountOrALog()
    {
        const string Marker = "zebra-marker";
        var record = (await _store.TryGetAsync(_id))!;
        await _store.SaveRecordAsync(record with { Title = Marker + " title" });
        await _store.SaveNotesAsync(_id, Marker + " note");
        Assert.True(_destination.SaveOneNote(
            new(_oneNote.NotebookPath, Marker + " notebook", _oneNote.SectionPath, Marker + " section"), NoteParts.Default));
        await Send();
        await _store.SaveNotesAsync(_id, Marker + " newer");
        _oneNote.Fail = ("UpdatePage", new InvalidOperationException(Marker + " error"));
        await Update();

        var counted = string.Join(
            "\n", _events.SelectMany(each => WindowsObservabilityService.BuildMeetingNoteSentProperties(each).Values));
        Assert.Equal(2, _events.Count);
        Assert.DoesNotContain(Marker, counted, StringComparison.Ordinal);
        Assert.DoesNotContain(
            Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
                .Where(file => !file.Contains("Meetings", StringComparison.Ordinal) && !file.EndsWith("onenote.json", StringComparison.Ordinal)),
            file => File.ReadAllText(file).Contains(Marker, StringComparison.Ordinal));
    }

    // A manual line break pasted from Word can be a vertical tab. XML cannot hold it, nor most control characters, and
    // a page that cannot be written out must not leave an empty one behind on every try.
    [Fact]
    public async Task CharactersXmlCannotHoldStillMakeOnePageThatUpdatesWithoutAsking()
    {
        var record = (await _store.TryGetAsync(_id))!;
        await _store.SaveRecordAsync(record with { Title = "Pricing\vre\u0001view" });
        await _store.SaveNotesAsync(_id, "first\vsecond th\u0001ird \ud83d\ude00");

        Assert.Equal(NoteSendOutcome.Done, (await Send()).Outcome);
        var page = Assert.Single(_oneNote.Pages);
        Assert.Contains("first second third \ud83d\ude00", page.Words, StringComparison.Ordinal);
        Assert.Equal("Pricing review", page.Title);
        Assert.Equal((NotePageStatus.Sent, "Meetings"), await State());

        await _store.SaveRecordAsync(record with { Title = "New name" });
        await _store.SaveNotesAsync(_id, "newer\v\u0001");
        Assert.True((await Update()).Succeeded);
        Assert.Same(page, Assert.Single(_oneNote.Pages));
        Assert.Contains("newer", page.Words, StringComparison.Ordinal);
        Assert.Equal("New name", page.Title);

        // Half a surrogate pair does not survive a file, so it is given to the page builder itself.
        var note = new MeetingNote("t", DateTimeOffset.UnixEpoch, ["A\ud800"], []);
        var written = OneNoteNoteText.Page("id", _id, "a\udc00b\ud83d\ude00", OneNoteNoteText.Box(note, _id));
        Assert.Contains("<![CDATA[ab\ud83d\ude00]]>", written, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSectionsListedAreTheOnesOutsideTheRecycleBin()
    {
        var sections = (await _destination.ListSectionsAsync()).Sections!;

        Assert.Equal(["Meetings", "Group / Calls"], sections.Select(section => section.SectionName));
        Assert.All(sections, section => Assert.Equal("Work", section.NotebookName));
    }

    // A wrong place in this list calls a different OneNote method. Places read from the type library "Microsoft
    // OneNote 15.0 Type Library" 1.1 (ONENOTE.EXE 16.0.20625.20254): IApplication's own methods start at 7.
    [Fact]
    public void TheOneNoteMethodsSitWhereOneNoteHasThem()
    {
        // Read from the built library: the gap methods are in its metadata, and reflection leaves them out.
        using var file = new PEReader(File.OpenRead(typeof(IOneNoteCom).Assembly.Location));
        var metadata = file.GetMetadataReader();
        var declared = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition)
            .Single(type => metadata.GetString(type.Name) == nameof(IOneNoteCom))
            .GetMethods()
            .Select(handle => metadata.GetString(metadata.GetMethodDefinition(handle).Name));
        var place = 7;
        var places = new List<string>();
        foreach (var name in declared)
        {
            if (name.StartsWith("_VtblGap", StringComparison.Ordinal))
            {
                place += int.Parse(name.Split('_')[^1], System.Globalization.CultureInfo.InvariantCulture);
            }
            else
            {
                places.Add($"{place++} {name}");
            }
        }

        Assert.Equal(
            ["7 GetHierarchy", "9 OpenHierarchy", "10 DeleteHierarchy", "11 CreateNewPage", "14 GetPageContent", "15 UpdatePageContent", "18 NavigateTo", "22 GetHyperlinkToObject"],
            places);
        Assert.Equal(new Guid("452AC71A-B655-4967-A208-A4CC39DD7949"), typeof(IOneNoteCom).GUID);
    }

    [Theory]
    [InlineData(NoteSendReason.FolderMissing, false, "We cannot find the section Meetings. Open its notebook in OneNote.", "Choose section…|Try again")]
    [InlineData(NoteSendReason.FolderMissing, true, "We cannot find the section Meetings. Open its notebook in OneNote.", "Try again")]
    [InlineData(NoteSendReason.PlaceReadOnly, false, "You cannot add notes to this section.", "Choose section…|Try again")]
    [InlineData(NoteSendReason.NoteLocked, false, "This section is locked. Unlock it in OneNote.", "Try again")]
    [InlineData(NoteSendReason.TimedOut, false, "OneNote did not answer. Open OneNote, close any message it shows, then try again.", "Try again")]
    [InlineData(NoteSendReason.AppMissing, false, "The OneNote desktop app is not on this PC.", "")]
    [InlineData(NoteSendReason.NoteMissing, true, "We cannot find this note in OneNote.", "Send again")]
    public void AFailureSaysWhyAndNamesOneNote(NoteSendReason reason, bool isUpdate, string why, string buttons)
    {
        var state = new NotePageState(NotePageStatus.NotSent, IsOn: true, CanSend: true, HasNote: false);

        var line = MeetingNoteAppsText.Line(
            state, new(NoteSendOutcome.Failed, reason, Folder: "Meetings"), isUpdate, sending: false, null, NoteApp.OneNote)!;

        Assert.Equal($"{(isUpdate ? "Not updated in" : "Not sent to")} OneNote. {why}", line.Text);
        Assert.Equal(buttons, string.Join('|', line.Buttons.Select(button => button.Label)));
        // One click sends, so no dots promise a dialog.
        Assert.Equal("Send to OneNote", MeetingNoteAppsText.SendItem(NoteApp.OneNote));
    }

#if DEBUG
    // A screen run must never reach the person's own notebooks: without its test notebook, nothing is asked.
    [Fact]
    public void WithTheTestSwitchEveryCallIsRefusedWhenTheNotebookCannotBeOpened()
    {
        using var app = new TestNotebookOneNoteApp(_oneNote.Start(), Path.Combine(_root, "not-there"));
        var before = _oneNote.Calls.Count;

        Action[] calls =
        [
            () => app.Hierarchy(string.Empty, OneNoteScope.Pages), () => app.Hierarchy("id", OneNoteScope.Pages),
            () => app.Page("id"), () => app.NewPage("id"), () => app.UpdatePage("<x/>"), () => app.Link("id"),
            () => app.Show("id"), () => app.OpenNotebook(_root), () => app.DeletePage("id"),
        ];
        Assert.All(calls, call => Assert.Throws<InvalidOperationException>(call));

        Assert.Equal(before, _oneNote.Calls.Count);
        Assert.Null(OneNoteUatNotebook.Resolve(name => name == OneNoteUatNotebook.Variable ? "folder" : null));
        Assert.Equal("folder", OneNoteUatNotebook.Resolve(_ => "folder"));
    }
#else
    // The test switch is not in the app people run.
    [Fact]
    public void AReleaseBuildHasNoTestSwitch()
    {
        Assert.Null(typeof(OneNoteDestination).Assembly.GetType("EnviousWispr.Pipeline.NoteApps.TestNotebookOneNoteApp"));
        Assert.Null(typeof(OneNoteSetup).Assembly.GetType("EnviousWispr.Core.NoteApps.OneNoteUatNotebook"));
    }
#endif

    // The user can take a page back into OneNote's recycle bin, and a page they wrote anything on stays.
    [Fact]
    public async Task APageIsRemovedOnlyWhileItIsAsWeLeftIt()
    {
        await Send();
        var page = Assert.Single(_oneNote.Pages);
        async Task<NoteSendOutcome> RemovedWith(Action change, Action undo)
        {
            change();
            var result = await _service.RemoveAsync(_id);
            undo();
            return result.Outcome;
        }

        var theirs = new XElement(One + "Outline", new XAttribute("objectID", "theirs"), Line("their words"));
        var drawing = new XElement(One + "InkDrawing");
        var title = page.Xml.Root!.Element(One + "Title")!.Descendants(One + "T").Single();
        var text = page.Box.Descendants(One + "T").Last();
        var (ours, words) = (title.Value, text.Value);
        Assert.Equal(NoteSendOutcome.Conflict, await RemovedWith(() => page.Xml.Root.Add(theirs), theirs.Remove));
        Assert.Equal(NoteSendOutcome.Conflict, await RemovedWith(() => page.Xml.Root.Add(drawing), drawing.Remove));
        Assert.Equal(NoteSendOutcome.Conflict, await RemovedWith(() => title.Value = "Theirs", () => title.Value = ours));
        Assert.Equal(NoteSendOutcome.Conflict, await RemovedWith(() => text.Value = "changed", () => text.Value = words));
        Assert.DoesNotContain("DeletePage", _oneNote.Calls);

        var under = _oneNote.Copy(page);
        under.Level = 2;
        Assert.Equal(NoteSendReason.HasOtherPages, (await _service.RemoveAsync(_id)).Reason);
        under.Deleted = true;

        Assert.True((await _service.RemoveAsync(_id)).Succeeded);
        Assert.True(page.Deleted);
        Assert.Equal((NotePageStatus.NotSent, null), await State());
        Assert.True(Record().Removed);
    }

    // The user's client page goes to the client's section, and the section they set up stays set up.
    [Fact]
    public async Task ASectionForOneNoteLeavesTheSavedOneAlone()
    {
        var saved = _destination.ReadSetup().Setup;
        var calls = (await _destination.ListSectionsAsync()).Sections!.First(each => each.SectionName == "Group / Calls");

        Assert.Equal("Group / Calls", (await _service.SendAsync(new(_id, Place: OneNoteDestination.PlaceOf(calls)))).Folder);

        Assert.Equal(_oneNote.NotebookPath + @"\Group\Calls.one", Assert.Single(_oneNote.Sent));
        Assert.Equal(saved, _destination.ReadSetup().Setup);

        // Another section while it is on is not turning it on; off and on is.
        Assert.True(_destination.SaveOneNote(calls, NoteParts.Default));
        Assert.Equal(saved!.OnSince, _destination.ReadSetup().Setup!.OnSince);
        Assert.True(_destination.TurnOffOneNote());
        Assert.True(_destination.SaveOneNote(calls, NoteParts.Default));
        Assert.True(_destination.ReadSetup().Setup!.OnSince > saved.OnSince);
    }

    private Task<NoteSendResult> Send() => _service.SendAsync(new(_id));

    private Task<NoteSendResult> Update(bool replace = false) => _service.UpdateAsync(_id, replace);

    private async Task<(NotePageStatus, string?)> State()
    {
        var state = await _service.GetStateAsync(_id);
        return (state.Status, state.Folder);
    }

    private SentNote Record()
    {
        var records = new SentNoteStore(((INoteDestination)_destination).RecordFile);
        Assert.True(records.TryRead(_store.GetMeetingDirectory(_id), out var sent));
        return sent;
    }

    private static Exception Com(uint result) => Marshal.GetExceptionForHR(unchecked((int)result))!;

    private static XElement Line(string text) => new(One + "OEChildren", new XElement(One + "OE", new XElement(One + "T", text)));

    // OneNote as the probe saw it: ids change on a reopen, a link keeps its page id, a closed notebook shows nothing.
    private sealed class FakeOneNote
    {
        private readonly List<Thread> _threads = [];
        private int _opening = 1;
        private int _made;

        public string NotebookPath { get; } = @"C:\notebooks\Work";

        public string SectionPath { get; } = @"C:\notebooks\Work\Meetings.one";

        public List<FakePage> Pages { get; } = [];

        public List<string> Calls { get; } = [];

        public List<string> Shown { get; } = [];

        /// <summary>The path of the section each new page was made in.</summary>
        public List<string> Sent { get; } = [];

        public bool Installed { get; set; } = true;

        public bool Closed { get; set; }

        public string? SectionFlag { get; set; }

        public string Language { get; set; } = "en-US";

        /// <summary>Thrown once, instead of the call.</summary>
        public (string Call, Exception Error)? Fail { get; set; }

        /// <summary>Thrown once, after the call did its work.</summary>
        public (string Call, Exception Error)? FailAfter { get; set; }

        public string? Block { get; set; }

        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public int Started { get; private set; }

        public int LetGo { get; private set; }

        public bool OnOneBackgroundThread =>
            _threads.Distinct().Count() == 1 && _threads[0].IsBackground && _threads[0] != Thread.CurrentThread;

        public IOneNoteApp Start()
        {
            Do("Start");
            Started++;
            _threads.Add(Thread.CurrentThread);
            return new App(this);
        }

        public FakePage Copy(FakePage page) => Add(new XDocument(page.Xml));

        public void Reopen() => _opening++;

        private FakePage Add(XDocument xml)
        {
            var page = new FakePage(this, ++_made, xml);
            Pages.Add(page);
            return page;
        }

        private string Id(string of) => $"{{{of}}}{{{_opening}}}";

        private void Do(string call)
        {
            Calls.Add(call);
            if (Block == call)
            {
                Entered.Set();
                Release.Wait(TimeSpan.FromSeconds(30));
            }

            if (Fail is { } fail && fail.Call == call)
            {
                Fail = null;
                throw fail.Error;
            }
        }

        private string Hierarchy(int scope)
        {
            XElement Section(string name, string path, params object?[] content) => new(
                One + "Section", new XAttribute("name", name), new XAttribute("ID", Id(name)), new XAttribute("path", path),
                content);
            var pages = scope == OneNoteScope.Pages ? Pages : [];
            var notebook = new XElement(
                One + "Notebook",
                new XAttribute("name", "Work"), new XAttribute("ID", Id("Work")), new XAttribute("path", NotebookPath),
                Section(
                    "Meetings", SectionPath,
                    SectionFlag is null ? null : new XAttribute(SectionFlag, "true"),
                    pages.Where(page => !page.Deleted).Select(page => page.Listed)),
                new XElement(
                    One + "SectionGroup", new XAttribute("name", "Group"),
                    Section("Calls", NotebookPath + @"\Group\Calls.one")),
                new XElement(
                    One + "SectionGroup", new XAttribute("name", "OneNote_RecycleBin"), new XAttribute("isRecycleBin", "true"),
                    Section("Deleted Pages", NotebookPath + @"\bin.one", pages.Where(page => page.Deleted).Select(page => page.Listed))));
            return new XElement(One + "Notebooks", Closed ? null : notebook).ToString();
        }

        private FakePage Find(string id) => Pages.FirstOrDefault(page => page.Id == id && !page.Deleted && !Closed)
            ?? throw Com(0x80042014);

        private void Update(string xml)
        {
            var sent = XDocument.Parse(xml).Root!;
            var page = Find((string)sent.Attribute("ID")!).Xml.Root!;
            foreach (var part in sent.Elements())
            {
                if (part.Name == One + "Outline")
                {
                    var old = page.Elements(part.Name).FirstOrDefault(each => (string?)each.Attribute("objectID") == (string?)part.Attribute("objectID"));
                    var added = new XElement(part);
                    added.SetAttributeValue("objectID", (string?)part.Attribute("objectID") ?? $"box{++_made}");
                    if (old is null)
                    {
                        page.Add(added);
                    }
                    else
                    {
                        old.ReplaceWith(added);
                    }

                    continue;
                }

                var key = (string?)part.Attribute("index") ?? (string?)part.Attribute("name");
                page.Elements(part.Name)
                    .Where(each => ((string?)each.Attribute("index") ?? (string?)each.Attribute("name")) == key).Remove();
                page.Add(new XElement(part));
            }
        }

        public sealed class FakePage(FakeOneNote owner, int number, XDocument xml)
        {
            public XDocument Xml { get; } = xml;

            public bool Deleted { get; set; }

            public int Level { get; set; } = 1;

            public string Id => owner.Id("page" + number);

            public string Link => $"onenote:///C:%5Cnotebooks#Title&section-id={{S}}&page-id={{P{number}}}&end";

            public XElement Box => Xml.Root!.Elements(One + "Outline")
                .First(outline => outline.Elements(One + "Meta").Any());

            public string Words => string.Join('\n', Xml.Root!.Elements(One + "Outline").Descendants(One + "T").Select(text => text.Value));

            public string Title => Xml.Root!.Element(One + "Title")!.Descendants(One + "T").Single().Value;

            public XElement Listed => new(
                One + "Page", new XAttribute("ID", Id), new XAttribute("pageLevel", Level), Xml.Root!.Elements(One + "Meta"));

            // Read back with the language noted on a line, as OneNote does.
            public string Read(string language)
            {
                var read = new XDocument(Xml);
                read.Root!.SetAttributeValue("ID", Id);
                if (read.Root.Elements(One + "Outline").Descendants(One + "T").FirstOrDefault() is { } first)
                {
                    first.Value = $"<span\nlang={language}>{first.Value}</span>";
                }

                return read.ToString();
            }
        }

        private sealed class App(FakeOneNote owner) : IOneNoteApp
        {
            public string Hierarchy(string startId, int scope)
            {
                owner.Do("Hierarchy");
                return owner.Hierarchy(scope);
            }

            public string Page(string pageId)
            {
                owner.Do("Page");
                return owner.Find(pageId).Read(owner.Language);
            }

            public string NewPage(string sectionId)
            {
                owner.Do("NewPage");
                owner.Sent.Add(sectionId == owner.Id("Calls") ? owner.NotebookPath + @"\Group\Calls.one" : owner.SectionPath);
                return owner.Add(new XDocument(new XElement(One + "Page"))).Id;
            }

            public void UpdatePage(string xml)
            {
                owner.Do("UpdatePage");
                owner.Update(xml);
                if (owner.FailAfter is { Call: "UpdatePage" } fail)
                {
                    owner.FailAfter = null;
                    throw fail.Error;
                }
            }

            public void DeletePage(string pageId)
            {
                owner.Do("DeletePage");
                owner.Find(pageId).Deleted = true;
            }

            public string Link(string pageId)
            {
                owner.Do("Link");
                return owner.Find(pageId).Link;
            }

            public void Show(string pageId)
            {
                owner.Do("Show");
                owner.Shown.Add(owner.Find(pageId).Id);
            }

            public string OpenNotebook(string folder)
            {
                owner.Do("OpenNotebook");
                return owner.Id("Work");
            }

            public void Dispose()
            {
                Assert.Same(owner._threads[^1], Thread.CurrentThread);
                owner.LetGo++;
            }
        }
    }
}
