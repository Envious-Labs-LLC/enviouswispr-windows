using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Meetings that are sent to a notes app with nobody clicking. No real app is reached. Ref: #842.</summary>
public sealed class NoteAutoSendTests : IDisposable
{
    private const string Alex = "Alex Rivera";
    private static readonly TimeSpan RealLimit = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("ew-auto-").FullName;
    private readonly MeetingNotionTests.ManualClock _clock = new();
    private readonly MeetingStore _meetings;
    private readonly NoteClientStore _clients;
    private readonly FakeApp _obsidian = new(NoteApp.Obsidian);
    private readonly FakeApp _notion = new(NoteApp.Notion);
    private bool _notesAreSaved = true;
    private Run _run;

    public NoteAutoSendTests()
    {
        _meetings = new(Path.Combine(_root, "Meetings"));
        _clients = new(_root, _clock);
        _run = Start();
    }

    private static NoteClientPlace AlexPlace { get; } = new(NoteApp.Obsidian, "home", "Home", "Clients/Alex", "Clients/Alex");

    public void Dispose()
    {
        _run.Sender.Dispose();
        _meetings.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    // The user's meetings stay on this PC until they turn a switch on.
    [Fact]
    public async Task NothingIsSentWithEverySwitchOff()
    {
        Assert.NotNull(_clients.Save(Alex, null, AlexPlace, automatic: false));
        var id = await Meeting(Alex);

        await Wake();

        Assert.Empty(_obsidian.Notes);
        Assert.Equal(NoteAutoWait.NoRoute, (await State(id)).Wait);
        Assert.False(File.Exists(Path.Combine(_meetings.GetMeetingDirectory(id), "auto-send.json")));
    }

    // The user's page names the one thing that is in the way.
    [Fact]
    public void EachRuleAloneStopsASendAndSaysWhich()
    {
        var now = _clock.GetUtcNow();
        var client = new NoteClient(Guid.NewGuid(), Alex, [Alex], [], AlexPlace, now.AddHours(-2));
        var everyone = new NoteEveryoneElse(NoteApp.Notion, now.AddHours(-2));
        var own = AlexPlace with { Folder = "Meetings" };
        NoteAppFacts App(bool isOn = true, NoteSendReason? blocked = null, DateTimeOffset? since = null) =>
            new(isOn, NoteParts.Default, own, since, _ => blocked);
        NoteClientsRead Setup(NoteClient? saved, NoteEveryoneElse? rule = null) =>
            new(new(saved is null ? [] : [saved], rule), NoteAppsStoreState.Ready);
        var good = new NoteAutoFacts(
            now, now.AddHours(-1), now.AddMinutes(-30), "Pricing review", Setup(client), new(NoteClientMatchKind.OneClient, client),
            PeopleMayBeMissing: false, _ => App(), TranscriptIsFinal: true, NotesAreSaved: true,
            NoteSummaryState.Current, _ => true);
        var route = new NoteAutoRoute(AlexPlace, NoteParts.Default, client.Id);
        var off = client with { AutomaticSince = null };
        var nobody = new NoteClientMatch(NoteClientMatchKind.NoClient);

        Assert.Equal(new(null, route, client), NoteAutoSendDecision.For(good));
        Assert.Equal(
            new(null, new(own, NoteParts.Default, null)),
            NoteAutoSendDecision.For(good with { Match = nobody, Clients = Setup(client, everyone) }));
        // What was settled by an earlier try stays, whatever the client's place is now.
        var begun = route with { Place = AlexPlace with { Folder = "Old" } };
        Assert.Equal(begun, NoteAutoSendDecision.For(good with { Begun = begun }).Route);

        (NoteAutoFacts Facts, NoteAutoWait Wait)[] stopped =
        [
            (good with { Clients = Setup(off) }, NoteAutoWait.NoRoute),
            (good with { Clients = good.Clients with { State = NoteAppsStoreState.Unreadable } }, NoteAutoWait.SetupUnreadable),
            (good with { Match = nobody }, NoteAutoWait.NoRoute),
            (good with { Clients = Setup(off, everyone), Match = new(NoteClientMatchKind.OneClient, off) }, NoteAutoWait.ClientSwitchedOff),
            (good with { Clients = Setup(client, everyone), Match = new(NoteClientMatchKind.SeveralClients) }, NoteAutoWait.SeveralClients),
            (good with { Clients = Setup(client, everyone), Match = new(NoteClientMatchKind.ClientAndOthers, client) }, NoteAutoWait.OthersPresent),
            (good with { PeopleMayBeMissing = true }, NoteAutoWait.PeopleNotKnown),
            (good with { Title = "Interview Alex" }, NoteAutoWait.InterviewTitle),
            (good with { StartedAt = now.AddHours(-2) }, NoteAutoWait.BeforeSwitch),
            (good with { StartedAt = now.AddDays(-7), Match = new(NoteClientMatchKind.OneClient, client with { AutomaticSince = now.AddDays(-30) }) }, NoteAutoWait.TooOld),
            (good with { AppOf = _ => App(isOn: false) }, NoteAutoWait.AppOff),
            (good with { AppOf = _ => App(since: now.AddMinutes(-30)) }, NoteAutoWait.BeforeSwitch),
            (good with { AppOf = _ => null }, NoteAutoWait.AppNotReady),
            (good with { AppOf = _ => App(blocked: NoteSendReason.SignedOut) }, NoteAutoWait.AppNotReady),
            (good with { TranscriptIsFinal = false }, NoteAutoWait.TranscriptNotFinal),
            (good with { NotesAreSaved = false }, NoteAutoWait.NotesNotSaved),
            (good with { Summary = NoteSummaryState.NotWritten }, NoteAutoWait.SummaryNotWritten),
            (good with { Summary = NoteSummaryState.ChoiceWaiting }, NoteAutoWait.SummaryChoiceWaiting),
            (good with { Summary = NoteSummaryState.OutOfDate }, NoteAutoWait.SummaryOutOfDate),
            (good with { HasContent = _ => false }, NoteAutoWait.NothingToSend),
            (good with { Begun = route with { ClientId = null } }, NoteAutoWait.RouteChanged),
            (good with { Earlier = NoteAutoWait.AlreadySent }, NoteAutoWait.AlreadySent),
        ];
        Assert.All(stopped, each => Assert.Equal(each.Wait, NoteAutoSendDecision.For(each.Facts).Wait));
        // The app may be turned on during the meeting: only one that had ended by then is left alone.
        Assert.Null(NoteAutoSendDecision.For(good with { AppOf = _ => App(since: now.AddMinutes(-31)) }).Wait);
        // A note without the summary does not wait for one.
        Assert.Null(NoteAutoSendDecision.For(good with
        {
            Begun = route with { Parts = new(false, true, false) }, Summary = NoteSummaryState.NotWritten,
        }).Wait);
    }

    // The user finds the client's meeting in the client's folder, other meetings in the app's own, and nothing of a
    // client whose switch is off anywhere.
    [Fact]
    public async Task EachMeetingGoesToItsOwnPlaceOnly()
    {
        Assert.NotNull(_clients.Save(Alex, null, AlexPlace, automatic: true));
        Assert.NotNull(_clients.Save("Sam Stone", null, AlexPlace with { Folder = "Sam" }, automatic: false));
        Assert.True(_clients.SetEveryoneElse(NoteApp.Notion));
        await Idle();
        var before = await Meeting(Alex, started: _clock.GetUtcNow());
        var (alex, sam, nobody, both) = (await Meeting(Alex), await Meeting("Sam Stone"), await Meeting(), await Meeting(Alex, "Sam Stone"));

        await Wake();
        await Wake();

        Assert.Equal(("Clients/Alex", alex), Assert.Single(_obsidian.Notes).Of);
        Assert.Equal(("Meetings", nobody), Assert.Single(_notion.Notes).Of);
        Assert.Equal(NoteAutoWait.ClientSwitchedOff, (await State(sam)).Wait);
        Assert.Equal(NoteAutoWait.SeveralClients, (await State(both)).Wait);
        Assert.Equal(NoteAutoWait.BeforeSwitch, (await State(before)).Wait);
        Assert.Equal(NoteAutoWait.AlreadySent, (await State(alex)).Wait);
    }

    // The user never gets a summary that says something else than the notes it is sent with.
    [Fact]
    public async Task AMeetingWaitsUntilEverythingInTheNoteIsFinishedAndCurrent()
    {
        _ = await On();
        var id = await Meeting(Alex);
        var finished = (await _meetings.TryGetAsync(id))!;
        async Task<NoteAutoWait?> With(MeetingRecord record)
        {
            await _meetings.SaveRecordAsync(record);
            await Wake(id);
            return (await State(id)).Wait;
        }

        // The app was turned on while the meeting was being recorded.
        _obsidian.OnSince = finished.CreatedAtUtc.AddMinutes(1);
        Assert.Equal(NoteAutoWait.TranscriptNotFinal, await With(finished with { State = MeetingLifecycleState.Recording }));
        _obsidian.OnSince = null;
        Assert.Equal(NoteAutoWait.TranscriptNotFinal, await With(finished with { State = MeetingLifecycleState.Processing }));
        Assert.Equal(NoteAutoWait.TranscriptNotFinal, await With(finished with { SpeakerState = MeetingSpeakerState.Pending }));
        Assert.Equal(NoteAutoWait.SummaryNotWritten, await With(finished with { SummaryPending = true }));
        Assert.Equal(NoteAutoWait.SummaryOutOfDate, await With(finished with { SpeakerRevision = 1 }));
        // The notes were changed while the summary was being written, before anything here had looked.
        Assert.Equal(NoteAutoWait.SummaryOutOfDate, await With(finished with { SummaryNotesRevision = finished.NotesRevision - 1 }));
        _notesAreSaved = false;
        Assert.Equal(NoteAutoWait.NotesNotSaved, await With(finished));
        _notesAreSaved = true;
        _obsidian.Blocked = NoteSendReason.SignedOut;
        Assert.Equal(NoteAutoWait.AppNotReady, await With(finished));
        _obsidian.Blocked = null;
        await _meetings.SaveNotesAsync(id, "said after the summary");
        await Wake();
        Assert.Equal(NoteAutoWait.SummaryOutOfDate, (await State(id)).Wait);
        Assert.Empty(_obsidian.Notes);

        await _meetings.SaveSummaryAsync(id, "a new summary");
        await Wake(id);
        Assert.Single(_obsidian.Notes);
    }

    // The user who was offline gets one note after 1, 5 or 30 minutes, or at the next start, and never a second one.
    [Fact]
    public async Task AFailureThatCanPassIsTriedAgainInTheSamePlaceUntilItWorks()
    {
        var client = await On();
        _obsidian.Failures = new([.. Enumerable.Repeat(NoteSendReason.TimedOut, 5)]);
        var id = await Meeting(Alex);
        await Wake(id);
        Assert.Equal(
            (NoteAutoWait.Failed, NoteSendReason.TimedOut, _clock.GetUtcNow().AddMinutes(1)),
            (await State(id)) is var state ? (state.Wait, state.Reason, state.NextTryAt) : default);
        var tries = 1;
        foreach (var minutes in new[] { 1, 5, 30 })
        {
            _clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
            await Wake(id);
            Assert.Equal(tries, _obsidian.Tries);
            await Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(++tries, _obsidian.Tries);
        }

        Assert.Null((await State(id)).NextTryAt);
        await Advance(TimeSpan.FromHours(1));
        Assert.Equal(4, _obsidian.Tries);
        _run.Sender.Dispose();
        // The client moves; this meeting was already meant for the first folder.
        Assert.True(_clients.MoveTo(client.Id, AlexPlace with { Folder = "New" }));

        _run = Start();
        await Wake();
        Assert.Equal(5, _obsidian.Tries);
        await Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(("Clients/Alex", id), Assert.Single(_obsidian.Notes).Of);
        await Advance(TimeSpan.FromHours(1));
        await Wake();
        Assert.Equal(6, _obsidian.Tries);
    }

    // The user reads why, and only their own click tries again what cannot pass.
    [Fact]
    public async Task AFailureThatCannotPassIsNotTriedAgain()
    {
        _ = await On();
        _obsidian.Failures = new([NoteSendReason.TooLong]);
        var id = await Meeting(Alex);

        await Wake(id);
        await Advance(TimeSpan.FromHours(1));
        await Wake();

        Assert.Equal(1, _obsidian.Tries);
        Assert.Equal((NoteAutoWait.Failed, NoteSendReason.TooLong), (await State(id)) is var state ? (state.Wait, state.Reason) : default);
        Assert.True((await _run.Obsidian.SendAsync(new(id))).Succeeded);
    }

    // The user turns it off, or stops one meeting, and what was waiting never goes out, also after turning it on again.
    [Theory]
    [InlineData("client")]
    [InlineData("app")]
    [InlineData("app off and on at once")]
    [InlineData("meeting")]
    [InlineData("removed client")]
    public async Task TurningItOffCancelsWhatWaits(string what)
    {
        var client = await On();
        Assert.True(_clients.SetEveryoneElse(NoteApp.Obsidian));
        await Idle();
        _obsidian.Failures = new([NoteSendReason.TimedOut]);
        var id = await Meeting(Alex);
        await Wake(id);

        switch (what)
        {
            case "client":
                Assert.True(_clients.SetAutomatic(client.Id, on: false));
                await Idle();
                Assert.True(_clients.SetAutomatic(client.Id, on: true));
                break;
            case "app":
                _obsidian.IsOn = false;
                await Wake();
                _obsidian.IsOn = true;
                break;
            case "app off and on at once":
                _obsidian.OnSince = _clock.GetUtcNow().AddMinutes(1);
                break;
            case "meeting":
                Assert.True(await _run.Sender.StopAsync(id));
                break;
            default:
                Assert.True(_clients.Remove(client.Id));
                break;
        }

        await Advance(TimeSpan.FromHours(1));
        _run.Sender.Dispose();
        _run = Start();
        await Wake();

        Assert.Empty(_obsidian.Notes);
        Assert.NotNull((await State(id)).Wait);
    }

    // The user turns the switch off while the app is still being reached: the note is not written.
    [Fact]
    public async Task TheSwitchIsAskedAgainRightBeforeTheWrite()
    {
        var client = await On();
        var held = _obsidian.Hold();
        var id = await Meeting(Alex);
        var sending = _run.Sender.WakeAsync(id);
        await held.Entered.Task.WaitAsync(RealLimit);

        Assert.True(_clients.SetAutomatic(client.Id, on: false));
        held.Release.SetResult();
        await sending.WaitAsync(RealLimit);

        Assert.Empty(_obsidian.Notes);
        Assert.Equal(NotePageStatus.NotSent, (await _run.Obsidian.GetStateAsync(id)).Status);
    }

    // The user corrects who was there while the app is still being reached: the note goes to that client only.
    [Fact]
    public async Task AMeetingThatChangesOnTheWayIsLookedAtAgain()
    {
        _ = await On();
        _ = _clients.Save("Sam Stone", null, AlexPlace with { Folder = "Clients/Sam", FolderName = "Clients/Sam" }, automatic: true)!;
        await Idle();
        var held = _obsidian.Hold();
        var id = await Meeting(Alex);
        var sending = _run.Sender.WakeAsync(id);
        await held.Entered.Task.WaitAsync(RealLimit);

        await _meetings.SaveRecordAsync((await _meetings.TryGetAsync(id))! with { CallParties = [new("Sam Stone", null)] });
        _ = _run.Sender.WakeAsync(id);
        held.Release.SetResult();
        await sending.WaitAsync(RealLimit);
        await Idle();

        Assert.Equal(("Clients/Sam", id), Assert.Single(_obsidian.Notes).Of);
    }

    // The user clicks Send to another app while this one is still being reached: there is one note, theirs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClickForAnotherAppComesFirst(bool isStillSending)
    {
        _ = await On();
        var held = _obsidian.Hold();
        var id = await Meeting(Alex);
        var sending = _run.Sender.WakeAsync(id);
        await held.Entered.Task.WaitAsync(RealLimit);

        var clicked = _notion.Hold();
        var byHand = _run.Notion.SendAsync(new(id));
        await clicked.Entered.Task.WaitAsync(RealLimit);
        if (!isStillSending)
        {
            clicked.Release.SetResult();
            Assert.True((await byHand.WaitAsync(RealLimit)).Succeeded);
        }

        held.Release.SetResult();
        await sending.WaitAsync(RealLimit);
        if (isStillSending)
        {
            clicked.Release.SetResult();
            Assert.True((await byHand.WaitAsync(RealLimit)).Succeeded);
        }

        Assert.Empty(_obsidian.Notes);
        Assert.Single(_notion.Notes);
    }

    // The user writes the summary again after changing the notes and gets the same words: it is current, and sent.
    [Fact]
    public async Task ASummaryWrittenAgainWithTheSameWordsIsCurrent()
    {
        _ = await On();
        _obsidian.Blocked = NoteSendReason.SignedOut;
        var id = await Meeting(Alex);
        await Wake(id);
        _obsidian.Blocked = null;
        await _meetings.SaveNotesAsync(id, "said after the summary");
        var changed = (await _meetings.TryGetAsync(id))! with { NotesRevision = 7 };
        await _meetings.SaveRecordAsync(changed);
        await Wake();
        Assert.Equal(NoteAutoWait.SummaryOutOfDate, (await State(id)).Wait);

        await _meetings.SaveRecordAsync(changed with { SummaryNotesRevision = 7 });
        await Wake();

        Assert.Single(_obsidian.Notes);
    }

    // The user stops a meeting that is on its way, and the next start of the app still knows it.
    [Fact]
    public async Task AStopWhileItIsBeingSentLasts()
    {
        _ = await On();
        var held = _obsidian.Hold();
        var id = await Meeting(Alex);
        var sending = _run.Sender.WakeAsync(id);
        await held.Entered.Task.WaitAsync(RealLimit);

        var stopping = _run.Sender.StopAsync(id);
        held.Release.SetResult();
        await sending.WaitAsync(RealLimit);
        Assert.True(await stopping.WaitAsync(RealLimit));
        _run.Sender.Dispose();
        _run = Start();
        await Wake();

        Assert.Empty(_obsidian.Notes);
        Assert.Equal(NoteAutoWait.Stopped, (await State(id)).Wait);
    }

    // The app is closed in the middle of a send. The user has one note afterwards, or reads that it is not sure.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ACrashInTheMiddleNeverMakesASecondNote(bool arrived, bool cannotLook)
    {
        _ = await On();
        var held = _obsidian.Hold(afterWrite: arrived);
        var id = await Meeting(Alex);
        _ = _run.Sender.WakeAsync(id);
        await held.Entered.Task.WaitAsync(RealLimit);

        _obsidian.CannotLook = cannotLook;
        _run = Start();
        await Wake();
        await Wake();

        if (cannotLook)
        {
            Assert.Empty(_obsidian.Notes);
            Assert.Equal(NoteAutoWait.Unsure, (await State(id)).Wait);
            return;
        }

        Assert.Equal(("Clients/Alex", id), Assert.Single(_obsidian.Notes).Of);
        Assert.Equal(NoteAutoWait.AlreadySent, (await State(id)).Wait);
    }

    // The answer to a write is lost while the app runs on. The user has one note, or reads that it is not sure.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ALostAnswerIsLookedForOnceBeforeItIsUnsure(bool arrived, bool cannotLook)
    {
        _ = await On();
        (_obsidian.LosesAnswerAfterWriting, _obsidian.CannotLook) = (arrived, cannotLook);
        var id = await Meeting(Alex);

        await Wake(id);
        Assert.Equal(
            (cannotLook ? NoteAutoWait.Unsure : arrived ? NoteAutoWait.AlreadySent : NoteAutoWait.Failed, arrived ? 1 : 0),
            ((await State(id)).Wait, _obsidian.Notes.Count));
        await Advance(TimeSpan.FromMinutes(1));
        await Wake();

        Assert.Equal(("Clients/Alex", id), Assert.Single(_obsidian.Notes).Of);
        Assert.Equal(arrived ? 1 : 2, _obsidian.Tries);
    }

    // The user's page is told each new reason, and is not drawn again for the same one.
    [Fact]
    public async Task EveryNewReasonIsToldOnce()
    {
        _ = await On();
        var id = await Meeting(Alex);
        var told = new List<NoteAutoWait?>();
        _run.Sender.StateChanged += changed => told.Add(_run.Sender.GetStateAsync(changed).GetAwaiter().GetResult().Wait);
        _notesAreSaved = false;
        await Wake(id);
        await Wake(id);
        _notesAreSaved = true;
        await _meetings.SaveRecordAsync((await _meetings.TryGetAsync(id))! with { SummaryPending = true });
        await Wake(id);
        await Wake();

        Assert.Equal([NoteAutoWait.NotesNotSaved, NoteAutoWait.SummaryNotWritten], told);
    }

    // The user's note goes to nobody's folder on a list of people that could not be read.
    [Fact]
    public async Task NamesThatCannotBeReadAreNotAnEmptyCall()
    {
        _ = await On();
        Assert.True(_clients.SetEveryoneElse(NoteApp.Obsidian));
        await Idle();
        var id = await Meeting("Sam Stone");
        Assert.Equal("Sam Stone", (await _run.Sender.FindClientAsync(id)).OfferName);
        await File.WriteAllTextAsync(Path.Combine(_meetings.GetMeetingDirectory(id), MeetingStore.CallSpeakersFileName), "{damaged");

        await Wake();

        Assert.Empty(_obsidian.Notes);
        Assert.Equal(NoteAutoWait.PeopleNotKnown, (await State(id)).Wait);
        Assert.Null((await _run.Sender.FindClientAsync(id)).OfferName);
    }

    // The user takes a note back and it stays away; one they edited is left alone.
    [Fact]
    public async Task ARemovedNoteIsNotSentAgainByItself()
    {
        _ = await On();
        var id = await Meeting(Alex);
        await Wake(id);
        _obsidian.Edited = true;
        Assert.Equal(NoteSendOutcome.Conflict, (await _run.Obsidian.RemoveAsync(id)).Outcome);
        Assert.Single(_obsidian.Notes);
        _obsidian.Edited = false;

        Assert.True((await _run.Obsidian.RemoveAsync(id)).Succeeded);
        await Wake(id);
        _run.Sender.Dispose();
        _run = Start();
        await Wake();

        Assert.Empty(_obsidian.Notes);
        Assert.Equal(NoteAutoWait.Stopped, (await State(id)).Wait);
    }

    // The user sent it somewhere themselves, or the names went with the audio: nothing else happens by itself.
    [Fact]
    public async Task AMeetingSentByHandOrWithUnknownPeopleWaits()
    {
        _ = await On();
        Assert.True(_clients.SetEveryoneElse(NoteApp.Obsidian));
        await Idle();
        var clicked = await Meeting(Alex);
        Assert.True((await _run.Notion.SendAsync(new(clicked))).Succeeded);
        var quiet = await Meeting();
        await _meetings.SaveRecordAsync((await _meetings.TryGetAsync(quiet))! with { AudioKept = false });

        await Wake();

        Assert.Empty(_obsidian.Notes);
        Assert.Equal(NoteAutoWait.AlreadySent, (await State(clicked)).Wait);
        Assert.Equal(NoteAutoWait.PeopleNotKnown, (await State(quiet)).Wait);
        Assert.Equal(Alex, (await _run.Sender.FindClientAsync(clicked)).Client?.Name);
    }

    // Saving wakes the sender; it is done before the test's meeting exists, so the test alone decides the order.
    private async Task<NoteClient> On()
    {
        var client = _clients.Save(Alex, null, AlexPlace, automatic: true)!;
        await Idle();
        return client;
    }

    private Task Wake() => _run.Sender.WakeAsync().WaitAsync(RealLimit);

    private Task Wake(Guid id) => _run.Sender.WakeAsync(id).WaitAsync(RealLimit);

    private Task Idle() => _run.Sender.Idle.WaitAsync(RealLimit);

    private Task<NoteAutoState> State(Guid id) => _run.Sender.GetStateAsync(id);

    private async Task Advance(TimeSpan by)
    {
        _clock.Advance(by);
        await Idle();
    }

    private sealed record Run(NoteSendService Obsidian, NoteSendService Notion, NoteAutoSender Sender);

    // The app as it is after a start: nothing is remembered but what is on disk.
    private Run Start()
    {
        var options = new NoteSendOptions(_meetings, _ => { });
        NoteSendService obsidian = new(options, _obsidian, _clock), notion = new(options, _notion, _clock);
        return new(obsidian, notion, new(
            new(_meetings, [obsidian, notion], _clients, _ => _notesAreSaved, () => ["Me Myself"]), _clock));
    }

    private async Task<Guid> Meeting(params string[] callers) => await Meeting(callers, _clock.GetUtcNow().AddMinutes(1));

    private Task<Guid> Meeting(string caller, DateTimeOffset started) => Meeting([caller], started);

    private async Task<Guid> Meeting(string[] callers, DateTimeOffset started)
    {
        var id = Guid.NewGuid();
        await _meetings.SaveRecordAsync(
            MeetingRecord.CreateNew(id, Guid.NewGuid(), started, FinalAsrEngine.Parakeet, "Pricing review") with
            {
                State = MeetingLifecycleState.Ready,
                TranscriptText = "spoken words",
                CallParties = callers.Select(name => new MeetingCallParty(name, null)).ToArray(),
            });
        await _meetings.SaveNotesAsync(id, id.ToString("N"));
        await _meetings.SaveSummaryAsync(id, "summary");
        return id;
    }

    /// <summary>A write held at the app: before it is allowed, or after the note is there and before it is known.</summary>
    private sealed record Held(bool AfterWrite)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Note(Guid Id, string Folder, Guid Meeting)
    {
        public (string, Guid) Of => (Folder, Meeting);
    }

    /// <summary>A notes app that refuses, is slow, and can be looked into, as the real ones are.</summary>
    private sealed class FakeApp(NoteApp app) : INoteDestination
    {
        private Held? _held;

        public List<Note> Notes { get; } = [];

        public Queue<NoteSendReason> Failures { get; set; } = new();

        public int Tries { get; private set; }

        public bool IsOn { get; set; } = true;

        public NoteSendReason? Blocked { get; set; }

        public DateTimeOffset? OnSince { get; set; }

        /// <summary>The answer to the next write is lost: after the note is there, or before. Null: it is not lost.</summary>
        public bool? LosesAnswerAfterWriting { get; set; }

        public bool CannotLook { get; set; }

        public bool Edited { get; set; }

        public NoteApp App => app;

        public bool LooksWhenShown => false;

        public NoteRecordFile RecordFile { get; } = new($"sent-{app}.json", "fake");

        public Held Hold(bool afterWrite = false) => _held = new(afterWrite);

        public NoteTarget? Target() => new(IsOn, NoteParts.Default, new(app, "home", "Home", "Meetings", "Meetings"), OnSince);

        public NoteSendReason? Unavailable(NoteClientPlace place) => Blocked;

        public string FolderName(SentNote sent) => sent.ShownFolder!;

        public (NotePlace? Place, NoteSendResult? Refused) PlaceNew(NoteSendRequest request)
        {
            var place = request.Place ?? Target()!.Place;
            return IsOn
                ? (new(request.Parts ?? NoteParts.Default, place.FolderName, (note, id) => Task.FromResult(new NoteDraft(
                    place.Home, place.Folder, "hash",
                    mayWrite => WriteAsync(new(id, place.Folder, request.MeetingId), mayWrite),
                    ShownFolder: place.FolderName))), null)
                : (null, NoteResults.Failure(NoteSendReason.NotSetUp));
        }

        public (NotePlace? Place, NoteSendResult? Refused) PlaceUpdate(SentNote sent, bool replaceEdits) =>
            throw new NotSupportedException();

        public Task<NoteLook?> LookForAsync(PendingNote pending, SentNote sent, bool updating) =>
            Task.FromResult(CannotLook ? null
                : new NoteLook(Notes.Any(note => note.Id == pending.NoteId) ? pending.NoteId.ToString() : null));

        public Task<string?> FollowAsync(SentNote sent) => Task.FromResult<string?>(null);

        public Task<NoteWritten> RemoveAsync(SentNote sent, Func<bool> mayWrite)
        {
            if (Edited)
            {
                return Task.FromResult(new NoteWritten(new(NoteSendOutcome.Conflict)));
            }

            Assert.True(mayWrite());
            Assert.Equal(1, Notes.RemoveAll(note => note.Id == sent.NoteId));
            return Task.FromResult(new NoteWritten(new(NoteSendOutcome.Done)));
        }

        private async Task<NoteWritten> WriteAsync(Note note, Func<bool> mayWrite)
        {
            Tries++;
            var held = Interlocked.Exchange(ref _held, null);
            if (held is { AfterWrite: false })
            {
                held.Entered.SetResult();
                await held.Release.Task;
            }

            if (!mayWrite())
            {
                return new(NoteResults.Failure(NoteSendReason.TimedOut));
            }

            if (Failures.TryDequeue(out var reason))
            {
                return new(NoteResults.Failure(reason));
            }

            var lost = LosesAnswerAfterWriting;
            LosesAnswerAfterWriting = null;
            if (lost != false)
            {
                Notes.Add(note);
            }

            if (lost is not null)
            {
                return new(NoteResults.Failure(NoteSendReason.Unsure), Unanswered: true);
            }

            if (held is { AfterWrite: true })
            {
                held.Entered.SetResult();
                await held.Release.Task;
            }

            return new(new(NoteSendOutcome.Done, FilePath: note.Id.ToString()));
        }
    }
}
