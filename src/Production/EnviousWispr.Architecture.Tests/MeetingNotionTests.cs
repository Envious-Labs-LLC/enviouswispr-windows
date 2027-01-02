using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Services.Credentials;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Sending meeting notes to Notion (#842). Notion is never contacted: a fake answers in its place.</summary>
public sealed class MeetingNotionTests : IAsyncLifetime, IDisposable
{
    private const string Parent = "00000000-0000-0000-0000-000000000001";
    private const string Title = "Pricing review";

    private readonly string _root = Directory.CreateTempSubdirectory("ew-842n-").FullName;
    private readonly List<NoteSendEvent> _events = [];
    private readonly FakeNotion _notion = new();
    private readonly Secrets _secrets = new();
    private readonly ManualClock _clock = new();
    private readonly Guid _id = Guid.NewGuid();
    private readonly MeetingStore _store;
    private readonly NotionDestination _destination;
    private readonly NoteSendService _service;

    public MeetingNotionTests()
    {
        _store = new(Path.Combine(_root, "Meetings"));
        _destination = Destination();
        _service = new(new NoteSendOptions(_store, _events.Add), _destination, _clock);
        _notion.Add(Parent, "Meetings", parent: null);
    }

    public async Task InitializeAsync()
    {
        var made = new DateTimeOffset(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Local));
        await _store.SaveRecordAsync(
            MeetingRecord.CreateNew(_id, Guid.NewGuid(), made, FinalAsrEngine.Parakeet, Title) with
            {
                State = MeetingLifecycleState.Ready,
            });
        await _store.SaveSummaryAsync(_id, "## Decisions\n- go");
        await _store.SaveNotesAsync(_id, "my note");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    // The person signs in once in their browser, and only our registration and the refresh token are kept.
    [Fact]
    public async Task ASignInKeepsTheRegistrationAndTheRefreshTokenOnly()
    {
        Uri? page = null;
        // How many token requests had gone out each time the screen was told that the browser answered.
        List<int> answered = [];
        var outcome = await _destination.SignInAsync(
            async address =>
            {
                page = address;
                // A stranger on this PC with the wrong state changes nothing.
                Assert.Equal(HttpStatusCode.NotFound, await Answer(address, "code=theirs", state: "wrong"));
                Assert.Equal(HttpStatusCode.OK, await Answer(address, "code=good"));
            },
            () => answered.Add(_notion.TokenRequests.Count));

        Assert.Equal(NotionSignInOutcome.Done, outcome);
        Assert.Equal([0], answered);
        Assert.Equal("https://mcp.notion.com/authorize", page!.GetLeftPart(UriPartial.Path));
        var asked = Query(page);
        Assert.Equal(("code", "client-1", "S256", "https://mcp.notion.com/mcp"),
            (asked["response_type"], asked["client_id"], asked["code_challenge_method"], asked["resource"]));
        // Mac: "the page and the exchange carry exactly the fields that Notion took".
        var exchange = Assert.Single(_notion.TokenRequests);
        Assert.Equal(("authorization_code", "good", asked["redirect_uri"]),
            (exchange["grant_type"], exchange["code"], exchange["redirect_uri"]));
        Assert.Equal(asked["code_challenge"], EnviousWispr.Core.Networking.Pkce.CreateCodeChallenge(exchange["code_verifier"]));
        Assert.Contains("refresh-1", _secrets.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("access-1", _secrets.Value, StringComparison.Ordinal);
        var account = await _destination.GetAccountAsync();
        Assert.Equal((true, "Acme", "w", _clock.GetUtcNow().AddDays(180)),
            (account.SignedIn, account.WorkspaceName, account.WorkspaceId, account.SignInEndsAt));
    }

    [Theory]
    [InlineData("error=access_denied", false, NotionSignInOutcome.Denied)]
    [InlineData("code=good", true, NotionSignInOutcome.StoreFailed)]
    [InlineData("code=", false, NotionSignInOutcome.NotFinished)]
    [InlineData("code=blocked", false, NotionSignInOutcome.NotAllowed)]
    public async Task ASignInThatDoesNotEndWellKeepsNothing(string answer, bool refuse, NotionSignInOutcome expected)
    {
        _secrets.Refuses = refuse;

        Assert.Equal(expected, await _destination.SignInAsync(address => Answer(address, answer)));

        Assert.Null(_secrets.Value);
        Assert.False((await _destination.GetAccountAsync()).SignedIn);
    }

    // Sign out and "Delete all data" while the browser is still open: the late answer saves nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndingTheSessionEndsAWaitingSignIn(bool erase)
    {
        var opened = new TaskCompletionSource();
        var signingIn = _destination.SignInAsync(_ =>
        {
            opened.SetResult();
            return Task.CompletedTask;
        });
        await opened.Task;

        await (erase ? _destination.EndForErasureAsync() : _destination.SignOutAsync());

        Assert.Equal(NotionSignInOutcome.NotFinished, await signingIn);
        Assert.DoesNotContain("refresh", _secrets.Value ?? string.Empty, StringComparison.Ordinal);
    }

    // "Delete all data" does not wait for us, and removes the stored entry right after the call.
    [Theory]
    [InlineData("authorization_code")]
    [InlineData("refresh_token")]
    public async Task ErasureHasEndedTheSessionWhenItReturns(string waitingFor)
    {
        if (waitingFor == "refresh_token")
        {
            await SignIn();
        }

        var session = Destination();
        var held = _notion.Hold(waitingFor);
        Task under = waitingFor == "refresh_token"
            ? session.ListPagesAsync(null)
            : session.SignInAsync(address => Answer(address, "code=good"));
        await held.Entered;

        var erasing = session.EndForErasureAsync();

        Assert.True(erasing.IsCompletedSuccessfully);
        Assert.Null(_secrets.Value);
        held.Release();
        await under;
        Assert.Null(_secrets.Value);
    }

    // Mac: "a refresh that ends after the user signed out does not sign in again".
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefreshUnderWaySavesNothingAfterTheSessionEnded(bool erase)
    {
        await SignIn();
        // A new run has no access token in memory, so its first request refreshes.
        var session = Destination();
        var held = _notion.Hold("refresh_token");
        var refreshing = session.ListPagesAsync(null);
        await held.Entered;

        await (erase ? session.EndForErasureAsync() : session.SignOutAsync());
        held.Release();

        Assert.Null((await refreshing).Pages);
        Assert.DoesNotContain("refresh-", _secrets.Value ?? string.Empty, StringComparison.Ordinal);
    }

    // Mac: "a new token is saved before it is used", "after a lost reply the same token is sent once more".
    [Fact]
    public async Task ANewTokenIsSavedBeforeItIsUsedAndALostReplyIsAskedAgainOnce()
    {
        await SignedInAndSetUp();
        _clock.Advance(TimeSpan.FromHours(9));
        _notion.LoseRefreshes = 1;
        _notion.OnCall = () => Assert.Contains("refresh-2", _secrets.Value, StringComparison.Ordinal);

        Assert.True((await _service.SendAsync(new(_id))).Succeeded);

        Assert.Equal(["refresh-1", "refresh-1"], _notion.TokenRequests.Skip(1).Select(fields => fields["refresh_token"]));
    }

    // Mac: "invalid_grant is final: the user signs in again".
    [Theory]
    [InlineData("invalid_grant", false)]
    [InlineData("invalid_request", true)]
    public async Task OnlyInvalidGrantEndsTheSignIn(string error, bool stillSignedIn)
    {
        await SignedInAndSetUp();
        _clock.Advance(TimeSpan.FromHours(9));
        _notion.RefreshError = error;

        Assert.Equal(NoteSendReason.SignedOut, (await _service.SendAsync(new(_id))).Reason);

        Assert.Equal(stillSignedIn, (await _destination.GetAccountAsync()).SignedIn);
        Assert.Equal(0, _notion.Count("notion-create-pages"));
    }

    // A sign-in that is gone or cannot be read says nothing about this meeting's note, and nothing is deleted.
    [Theory]
    [InlineData(false, NoteSendReason.SignedOut)]
    [InlineData(true, NoteSendReason.SignInUnreadable)]
    public async Task AMissingOrUnreadableSignInLeavesNoProblemOnTheMeeting(bool unreadable, NoteSendReason reason)
    {
        await SignedInAndSetUp();
        if (unreadable)
        {
            _secrets.Value = "not ours";
        }
        else
        {
            await _destination.SignOutAsync();
        }

        var kept = _secrets.Value;
        Assert.Equal(unreadable, (await Destination().GetAccountAsync()).Unreadable);
        var destination = Destination();
        var service = new NoteSendService(new NoteSendOptions(_store, _events.Add), destination, _clock);
        var before = _notion.Requests;

        Assert.Equal(reason, (await service.SendAsync(new(_id))).Reason);

        var state = await service.GetStateAsync(_id);
        Assert.Equal((NotePageStatus.NotSent, null), (state.Status, state.Reason));
        Assert.Equal(new NotionPageMade(null, reason), await destination.UsePageAsync(new(Parent, "Meetings", null)));
        // The page already chosen can still have what is sent changed, and none of this asks Notion anything.
        Assert.True(destination.SaveNotion(new(Parent, "Meetings", null), NoteParts.Default with { Transcript = false }));
        Assert.False((await destination.GetAccountAsync()).SignedIn);
        Assert.Equal("w", destination.ReadSetup().Setup!.WorkspaceId);
        Assert.Equal(before, _notion.Requests);
        Assert.Equal(kept, _secrets.Value);
    }

    // Sign out clears this PC first, then tells the person when Notion did not confirm.
    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task SignOutClearsHereAndSaysWhetherNotionConfirmed(HttpStatusCode status, bool confirmed)
    {
        await SignIn();
        _notion.RevokeStatus = status;

        Assert.Equal(confirmed, await _destination.SignOutAsync());

        Assert.Equal("refresh_token", _notion.TokenRequests[^1]["token_type_hint"]);
        Assert.DoesNotContain("refresh-1", _secrets.Value, StringComparison.Ordinal);
        // Signing out keeps our registration for next time; "Delete all data" keeps nothing.
        Assert.Contains("client-1", _secrets.Value, StringComparison.Ordinal);
        await _destination.EndForErasureAsync();
        Assert.Null(_secrets.Value);
    }

    // The send goes under the chosen page, ends with our mark, and the record holds where it is.
    [Fact]
    public async Task ASentNoteIsRecordedWithItsPageAndWorkspaceAndOpeningItAsksNothing()
    {
        await SignedInAndSetUp();

        var sent = await _service.SendAsync(new(_id));

        var page = _notion.Page(sent.FilePath!);
        var record = Record();
        Assert.Equal((NoteSendOutcome.Done, "Meetings", Parent, Title), (sent.Outcome, sent.Folder, page.Parent, page.Title));
        Assert.EndsWith($"\n\nEnviousMeet {record.NoteId.ToString("N")[..8].ToUpperInvariant()}", page.Text, StringComparison.Ordinal);
        Assert.Equal(("w", "Acme", "Meetings", Title, Hash(page.Text)),
            (record.VaultPath, record.ShownHome, record.ShownFolder, record.Title, record.FileHash));
        var before = _notion.Requests;
        var state = await _service.GetStateAsync(_id);
        Assert.Equal((NotePageStatus.Sent, sent.FilePath, "Meetings"), (state.Status, state.FilePath, state.Folder));
        Assert.Equal(before, _notion.Requests);
    }

    // Mac: "after a lost answer, the search finds the note". The write is never repeated.
    [Fact]
    public async Task ALostReplyIsLookedForAndNeverSentAgainByItself()
    {
        await SignedInAndSetUp();
        _notion.Fail("notion-create-pages", Fault.LostAfterWork);

        var sent = await _service.SendAsync(new(_id));
        var state = await _service.GetStateAsync(_id);

        Assert.Equal((NoteSendOutcome.Unsure, NoteSendReason.Unsure), (sent.Outcome, sent.Reason));
        Assert.Equal((NotePageStatus.Sent, true), (state.Status, state.HasNote));
        Assert.Equal(1, _notion.Count("notion-create-pages"));
    }

    // A note that cannot be found may still arrive, so only the person's "Send again" makes a second one.
    [Fact]
    public async Task ANoteThatIsNotFoundStaysUnsure()
    {
        await SignedInAndSetUp();
        _notion.Fail("notion-create-pages", Fault.Lost);
        await _service.SendAsync(new(_id));

        var state = await _service.GetStateAsync(_id);
        var again = await _service.SendAsync(new(_id));

        Assert.Equal((NotePageStatus.Failed, NoteSendReason.Unsure), (state.Status, state.Reason));
        Assert.Equal(NoteSendReason.Unsure, again.Reason);
        Assert.False(Record().Pending!.Absent);
        Assert.Equal(1, _notion.Count("notion-create-pages"));
    }

    // Mac: "a page with our title is ours only when it ends with our marker", and of two copies neither is taken.
    [Theory]
    [InlineData(0, NotePageStatus.Failed)]
    [InlineData(2, NotePageStatus.Failed)]
    [InlineData(1, NotePageStatus.Sent)]
    public async Task OnlyOnePageWithOurMarkIsTaken(int copies, NotePageStatus expected)
    {
        await SignedInAndSetUp();
        _notion.Fail("notion-create-pages", Fault.Lost);
        await _service.SendAsync(new(_id));
        var mark = "EnviousMeet " + Record().Pending!.NoteId.ToString("N")[..8].ToUpperInvariant();
        _notion.Add(Guid.NewGuid().ToString("D"), Title, Parent, "someone's own page");
        for (var i = 0; i < copies; i++)
        {
            _notion.Add(Guid.NewGuid().ToString("D"), Title, Parent, "text\n\n" + mark);
        }

        Assert.Equal(expected, (await _service.GetStateAsync(_id)).Status);
    }

    // Signed in to another workspace: nothing is written or even read there, and the line names the note's own.
    [Fact]
    public async Task ANoteInAnotherWorkspaceIsNotTouched()
    {
        await SignedInAndSetUp();
        await _service.SendAsync(new(_id));
        _notion.Fail("notion-update-page", Fault.Lost);
        await _store.SaveNotesAsync(_id, "newer");
        await _service.UpdateAsync(_id, replaceEdits: false);
        await _destination.SignOutAsync();
        _notion.Workspace = ("other", "Elsewhere Inc");
        await SignIn();
        var before = _notion.Requests;

        await _service.GetStateAsync(_id);
        Assert.Equal(before, _notion.Requests);
        var update = await _service.UpdateAsync(_id, replaceEdits: true);

        Assert.Equal((NoteSendReason.OtherWorkspace, "Acme"), (update.Reason, update.Folder));
        Assert.Equal(before, _notion.Requests);
        Assert.False(_destination.SaveNotion(new(Parent, "Meetings", null), NoteParts.Default));
    }

    // A page added between our look and our write: Notion refuses, and the person is told why.
    [Fact]
    public async Task ARefusedReplaceNamesThePagesThatAppearedMeanwhile()
    {
        await SignedInAndSetUp();
        var sent = await _service.SendAsync(new(_id));
        await _store.SaveNotesAsync(_id, "newer");
        _notion.OnCall = () =>
        {
            if (_notion.Count("notion-update-page") == 1)
            {
                _notion.Add("00000000-0000-0000-0000-00000000000a", "Theirs", sent.FilePath);
            }
        };
        _notion.Fail("notion-update-page", Fault.Tool("""{"code":"validation_error","message":"Would delete."}"""));

        Assert.Equal(NoteSendReason.HasOtherPages, (await _service.UpdateAsync(_id, replaceEdits: false)).Reason);
    }

    // The person's edit in Notion is replaced only on their word, and a page holding other pages never is.
    [Fact]
    public async Task AnEditInNotionIsReplacedOnlyOnRequestAndOtherPagesAreNeverRemoved()
    {
        await SignedInAndSetUp();
        var sent = await _service.SendAsync(new(_id));
        _notion.Page(sent.FilePath!).Text = "their words";
        _notion.Page(sent.FilePath!).Title = "Their title";
        await _store.SaveNotesAsync(_id, "newer");

        Assert.Equal(NoteSendOutcome.Conflict, (await _service.UpdateAsync(_id, replaceEdits: false)).Outcome);
        Assert.Equal(0, _notion.Count("notion-update-page"));

        var child = Guid.NewGuid().ToString("D");
        _notion.Add(child, "Their page", sent.FilePath);
        Assert.Equal(NoteSendReason.HasOtherPages, (await _service.UpdateAsync(_id, replaceEdits: true)).Reason);
        Assert.Equal("their words", _notion.Page(sent.FilePath!).Text);

        _notion.Remove(child);
        Assert.True((await _service.UpdateAsync(_id, replaceEdits: true)).Succeeded);
        Assert.Contains("newer", _notion.Page(sent.FilePath!).Text, StringComparison.Ordinal);
        Assert.Equal(NotePageStatus.Sent, (await _service.GetStateAsync(_id)).Status);
    }

    // Mac: "when the title worked and the text failed, the next update sends both again".
    [Fact]
    public async Task AnUpdateThatFailsAfterTheTitleSendsBothNextTime()
    {
        await SignedInAndSetUp();
        var sent = await _service.SendAsync(new(_id));
        await _store.SaveRecordAsync((await _store.TryGetAsync(_id))! with { Title = "New name" });
        _notion.Fail("notion-update-page", Fault.None, Fault.Tool("""{"code":"restricted_resource"}"""));

        Assert.Equal(NoteSendReason.PlaceReadOnly, (await _service.UpdateAsync(_id, replaceEdits: false)).Reason);
        Assert.Equal(("New name", Title), (_notion.Page(sent.FilePath!).Title, Record().Title));

        Assert.True((await _service.UpdateAsync(_id, replaceEdits: false)).Succeeded);
        Assert.Equal(4, _notion.Count("notion-update-page"));
        Assert.Equal("New name", Record().Title);
    }

    // An update whose reply is lost is our own words, not "the note in Notion has changes too".
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUpdateWithALostReplyIsNotTakenForTheirEdit(bool landsLate)
    {
        await SignedInAndSetUp();
        var sent = await _service.SendAsync(new(_id));
        await _store.SaveNotesAsync(_id, "newer");
        var before = _notion.Page(sent.FilePath!).Text;
        _notion.Fail("notion-update-page", Fault.LostAfterWork);
        Assert.Equal(NoteSendReason.Unsure, (await _service.UpdateAsync(_id, replaceEdits: false)).Reason);
        var written = _notion.Page(sent.FilePath!).Text;
        // Notion writes text in its own way, so it is the words that are compared.
        _notion.Page(sent.FilePath!).Text = landsLate ? before : written.Replace("- go", "*  go", StringComparison.Ordinal);

        var state = await _service.GetStateAsync(_id);
        if (landsLate)
        {
            Assert.Equal((NotePageStatus.Failed, NoteSendReason.Unsure), (state.Status, state.Reason));
            _notion.Page(sent.FilePath!).Text = written;
        }
        else
        {
            Assert.Equal(NotePageStatus.Sent, state.Status);
        }

        Assert.True((await _service.UpdateAsync(_id, replaceEdits: false)).Succeeded);
    }

    // Each failure says why. What leaves the PC as a count holds our own words only: no page, workspace or token.
    [Theory]
    [InlineData(403, null, NoteSendReason.NotAllowed, "not_allowed")]
    [InlineData(413, null, NoteSendReason.TooLong, "too_long")]
    [InlineData(429, null, NoteSendReason.TimedOut, "timed_out")]
    [InlineData(500, null, NoteSendReason.Unsure, "unsure")]
    [InlineData(401, null, NoteSendReason.SignedOut, "signed_out")]
    [InlineData(0, """{"code":"restricted_resource"}""", NoteSendReason.PlaceReadOnly, "place_read_only")]
    [InlineData(0, """{"code":"object_not_found","message":"Could not find page with ID: 1"}""", NoteSendReason.FolderMissing, "folder_missing")]
    [InlineData(0, """{"code":"validation_error","message":"Too large."}""", NoteSendReason.TooLong, "too_long")]
    [InlineData(0, """{"code":"x","message":"Acme access-1 Pricing review"}""", NoteSendReason.Unsure, "unsure")]
    public async Task AFailureSaysWhyAndCountsNothingPrivate(int status, string? error, NoteSendReason reason, string counted)
    {
        await SignedInAndSetUp();
        var fault = error is null ? new Fault((HttpStatusCode)status) : Fault.Tool(error);
        // A rejected token is replaced once, so the second rejection is the one that is told.
        _notion.Fail("notion-create-pages", fault, fault);

        var result = await _service.SendAsync(new(_id));

        Assert.Equal(reason, result.Reason);
        var sent = WindowsObservabilityService.BuildMeetingNoteSentProperties(Assert.Single(_events));
        Assert.Equal(
            [("action", "sent"), ("note_app", "notion"), ("result", counted)],
            sent.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (pair.Key, (string)pair.Value!)));
    }

    // A wait that Notion asked for is kept: nothing is sent before it is over.
    [Fact]
    public async Task NothingIsSentBeforeTheTimeNotionAskedFor()
    {
        await SignedInAndSetUp();
        _notion.Fail("notion-create-pages", new Fault(HttpStatusCode.TooManyRequests, RetryAfter: 60));
        await _service.SendAsync(new(_id));
        var before = _notion.Requests;

        Assert.Equal(NoteSendReason.TimedOut, (await _service.SendAsync(new(_id))).Reason);
        Assert.Equal(before, _notion.Requests);

        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True((await _service.SendAsync(new(_id))).Succeeded);
    }

    // Notion's own limit ends first, so a write with no answer is looked for, and one not begun says so.
    [Theory]
    [InlineData("notion-create-pages", NoteSendReason.Unsure, true)]
    [InlineData("initialize", NoteSendReason.TimedOut, false)]
    public async Task ASilentNotionEndsBeforeTheEngineStopsWaiting(string silent, NoteSendReason reason, bool pending)
    {
        await SignedInAndSetUp();
        var held = _notion.Hold(silent);
        var send = _service.SendAsync(new(_id));
        await held.Entered;

        _clock.Advance(TimeSpan.FromSeconds(26));

        Assert.Equal(reason, (await send).Reason);
        Assert.Equal(pending, Record().Pending is not null);
        held.Release();
    }

    [Fact]
    public async Task TheMeetingsPageIsMadeOnceAndAReadOnlyOneIsNotTaken()
    {
        await SignIn();
        const string Clients = "00000000-0000-0000-0000-000000000002";
        _notion.Add(Clients, "Clients", parent: null);
        var under = new NotionPage(Clients, "Clients", null);

        var made = (await _destination.UsePageAsync(under)).Page;
        var again = (await _destination.UsePageAsync(under)).Page;

        Assert.Equal(("Meetings", "Clients"), (made!.Title, made.Under));
        Assert.Equal(made, again);
        Assert.Equal(1, _notion.Count("notion-create-pages"));
        Assert.True(_destination.SaveNotion(made, NoteParts.Default));
        Assert.Equal(new NotionSetup(true, NoteParts.Default, "w", "Acme", made.Id, "Meetings", _clock.GetUtcNow()), _destination.ReadSetup().Setup);

        _notion.Fail("notion-update-page", Fault.Tool("""{"code":"restricted_resource"}"""));
        Assert.Equal(new NotionPageMade(null, NoteSendReason.PlaceReadOnly), await _destination.UsePageAsync(under));
    }

    // The reply that made the page is lost: the next call finds that page and does not make another.
    [Fact]
    public async Task AMeetingsPageWhoseReplyWasLostIsFoundNotMadeAgain()
    {
        await SignIn();
        const string Clients = "00000000-0000-0000-0000-000000000002";
        _notion.Add(Clients, "Clients", parent: null);
        var under = new NotionPage(Clients, "Clients", null);
        _notion.Fail("notion-create-pages", Fault.LostAfterWork);

        Assert.Equal(new NotionPageMade(null, NoteSendReason.Unsure), await _destination.UsePageAsync(under));
        Assert.Equal("Meetings", (await _destination.UsePageAsync(under)).Page!.Title);
        Assert.Equal(1, _notion.Count("notion-create-pages"));

        _notion.Remove(Clients);
        Assert.Equal(new NotionPageMade(null, NoteSendReason.FolderMissing), await _destination.UsePageAsync(under));
    }

    // Screen pictures use a fake Notion on this PC. Only a Debug build listens, and only beside a test sign-in entry.
    [Theory]
    [InlineData("http://127.0.0.1:5123", "x", true)]
    [InlineData("http://localhost:80/", "x", true)]
    [InlineData("http://127.0.0.1:5123", null, false)]
    [InlineData("https://127.0.0.1:5123", "x", false)]
    [InlineData("http://127.0.0.1", "x", false)]
    [InlineData("http://192.168.1.2:5123", "x", false)]
    [InlineData("http://127.0.0.1:5123/notion", "x", false)]
    [InlineData("http://me@127.0.0.1:5123", "x", false)]
    public void TheFakeNotionAddressIsTakenOnlyInADebugBuild(string address, string? suffix, bool accepted)
    {
#if !DEBUG
        accepted = false;
#endif
        var found = NotionUatOrigin.Resolve(name => name == NotionUatOrigin.Variable ? address : suffix);

        Assert.Equal(accepted, found is not null);
    }

#if DEBUG
    // With the fake, no browser opens: the app visits the sign-in address itself.
    [Fact]
    public async Task WithAFakeNotionTheSignInOpensNoBrowser()
    {
        var destination = new NotionDestination(_root, _secrets, "1.0", _notion, _clock, new Uri("http://127.0.0.1:5123"));

        var outcome = await destination.SignInAsync(_ => throw new InvalidOperationException("a browser"));

        Assert.Equal(NotionSignInOutcome.Done, outcome);
    }
#endif

    // Mac: "the four lists in order, without databases and without a page twice" and "one list that fails does not hide the others".
    [Fact]
    public async Task ThePagesOfferedLeaveOutDatabasesAndRepeats()
    {
        await SignIn();
        _notion.Lists["recent"] = """{"results":[{"type":"page","id":"00000000000000000000000000000002","title":"B"},{"type":"database","id":"00000000000000000000000000000003","title":"D"}]}""";
        _notion.Lists["private"] = """{"results":[{"type":"page","url":"https://app.notion.com/p/00000000000000000000000000000002","title":"B"},{"type":"page","id":"00000000000000000000000000000004","title":""}]}""";
        _notion.Lists["shared"] = "no list";

        var pages = await _destination.ListPagesAsync(null);

        Assert.Equal(["B", ""], pages.Pages!.Select(page => page.Title));
        Assert.Empty((await _destination.ListPagesAsync("nothing like it")).Pages!);
    }

    // Mac: "the whole note: date, people, headings, tick boxes, and our marker as the last line".
    [Fact]
    public void TheNoteReadsAsWrittenAndNotionMarksAreEscaped()
    {
        var note = new MeetingNote(
            "T",
            new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero),
            ["Dana <Lee>"],
            [
                new(NoteBlockKind.Heading, "Decisions", Level: 5),
                new(NoteBlockKind.Bullet, "costs $5 <soon>", Level: 3),
                new(NoteBlockKind.Task, "call", Level: 1, Mark: "x"),
                new(NoteBlockKind.Paragraph, "first\nsecond"),
                new(NoteBlockKind.Paragraph, "```\n<raw>"),
                new(NoteBlockKind.Heading, "My notes", Level: 2, IsPlain: true),
                new(NoteBlockKind.Paragraph, "12:00 *A*: #1", IsPlain: true),
            ]);

        Assert.Equal(
            note.Date.ToString("D", Loc.Dates) + "\n\nPeople: Dana \\<Lee\\>\n\n#### Decisions\n\n- costs \\$5 \\<soon>\n\t- [x] call"
            + "\n\nfirst\\\nsecond\n\n```\n<raw>\n```\n\n## My notes\n\n12:00 \\*A\\*: \\#1\n\nEnviousMeet 3F2A91C4",
            NotionNoteText.Text(note, Guid.Parse("3f2a91c4-0000-4000-8000-000000000001")));
    }

    [Theory]
    [InlineData("https://mcp.notion.com/")]
    [InlineData("../elsewhere")]
    public async Task OpenRefusesAnythingButAPageId(string id) =>
        Assert.Equal(EnviousWispr.Services.Shell.WebLinkResult.NotOpened, await EnviousWispr.Services.Shell.DesktopWebLink.OpenNotionAsync(id));

    // "Delete all data" lists one level under the app's prefix, and a UAT copy has a prefix of its own.
    [Fact]
    public void TheSignInIsKeptDirectlyUnderThisCopysPrefix()
    {
        static string Name(WindowsCredentialApiKeyStore store) =>
            ((WindowsCredentialNoteSecretStore)store.NotionSignInStore()).TargetName;

        Assert.Equal("EnviousLabs.EnviousWispr.ApiKey.NotionSignIn", Name(new WindowsCredentialApiKeyStore()));
        Assert.Equal("EnviousLabs.EnviousWispr.ApiKey.Uat.x.NotionSignIn", Name(WindowsCredentialApiKeyStore.CreateForIsolatedUat("x")));
    }

    [CredentialManagerFact]
    public void DeleteAllDataRemovesTheSignIn()
    {
        var store = new WindowsCredentialApiKeyStore($"EnviousLabs.EnviousWispr.Tests.{Guid.NewGuid():N}");
        var secret = store.NotionSignInStore();
        try
        {
            Assert.True(secret.Write("kept"));
            Assert.False(secret.Write(new string('a', 1_281)));
            Assert.Equal("kept", secret.Read().Value);

            Assert.Equal(0, store.DeleteAll());

            Assert.Equal(ApiKeyReadStatus.Missing, secret.Read().Status);
            Assert.True(secret.Delete());
        }
        finally
        {
            secret.Delete();
        }
    }

    // The person closes the page list on a bad network: the refresh they left fails later, which is no crash report.
    [Fact]
    public async Task ARefreshThatFailsAfterItsCallerLeftIsNotAnUnobservedError()
    {
        await SignIn();
        var reported = 0;
        void Seen(object? sender, UnobservedTaskExceptionEventArgs error)
        {
            if (error.Exception.InnerExceptions.Any(inner => inner is NotionFailure))
            {
                Interlocked.Increment(ref reported);
            }
        }

        TaskScheduler.UnobservedTaskException += Seen;
        try
        {
            var held = _notion.Hold("refresh_token");
            _notion.RefreshError = "invalid_grant";
            var ended = await LeaveWhileItRefreshes(Destination(), held);
            held.Release();
            await ended.WaitAsync(TimeSpan.FromSeconds(30));
            for (var pass = 0; pass < 3; pass++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.Equal(0, Volatile.Read(ref reported));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Seen;
        }
    }

    // In its own method, so nothing here keeps the refresh alive past the collection.
    private static async Task<Task> LeaveWhileItRefreshes(NotionDestination destination, Held held)
    {
        using var leaving = new CancellationTokenSource();
        var listing = destination.ListPagesAsync(null, leaving.Token);
        await held.Entered;
        var ended = WhenTheRefreshEnds(destination);
        await leaving.CancelAsync();
        try
        {
            _ = await listing;
        }
        catch (OperationCanceledException)
        {
        }

        return ended;
    }

    // A continuation does not read the refresh's failure, so watching it does not hide what is tested.
    private static Task WhenTheRefreshEnds(NotionDestination destination)
    {
        static object Field(object of, string name) =>
            of.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(of)!;
        return ((Task)Field(Field(destination, "_session"), "_refreshing"))
            .ContinueWith(_ => { }, TaskScheduler.Default);
    }

    // The user can take a page back into Notion's trash, and a page they changed or put pages in stays.
    [Fact]
    public async Task APageIsRemovedOnlyWhileItIsAsWeLeftIt()
    {
        await SignedInAndSetUp();
        var id = (await _service.SendAsync(new(_id))).FilePath!;
        var page = _notion.Page(id);
        var (text, title) = (page.Text, page.Title);

        page.Text = "theirs\n" + text;
        Assert.Equal(NoteSendOutcome.Conflict, (await _service.RemoveAsync(_id)).Outcome);
        (page.Text, page.Title) = (text, "Theirs");
        Assert.Equal(NoteSendOutcome.Conflict, (await _service.RemoveAsync(_id)).Outcome);
        page.Title = title;
        _notion.Add(Guid.NewGuid().ToString("D"), "My page", id);
        Assert.Equal(NoteSendReason.HasOtherPages, (await _service.RemoveAsync(_id)).Reason);
        _notion.Remove(_notion.ChildOf(id)!);
        _notion.Fail("notion-delete-pages", Fault.Lost);
        Assert.Equal(NoteSendOutcome.Unsure, (await _service.RemoveAsync(_id)).Outcome);
        Assert.True(Record().HasNote);

        Assert.True((await _service.RemoveAsync(_id)).Succeeded);
        Assert.Null(_notion.ChildOf(Parent));
        Assert.True(Record().Removed);
    }

    // Turning Notion off and on leaves earlier meetings alone; a new sign-in or another page does not.
    [Fact]
    public async Task TheTimeNotionWasTurnedOnChangesOnlyWithTheSwitch()
    {
        DateTimeOffset? Since() => _destination.ReadSetup().Setup!.OnSince;
        bool Save() => _destination.SaveNotion(new(Parent, "Meetings", null), NoteParts.Default);
        var first = _clock.GetUtcNow();
        await SignedInAndSetUp();
        _clock.Advance(TimeSpan.FromHours(1));
        await _destination.SignOutAsync();
        await SignIn();
        Assert.True(Save());
        Assert.Equal(first, Since());

        Assert.True(_destination.TurnOffNotion());
        Assert.True(Save());
        Assert.Equal(_clock.GetUtcNow(), Since());

        // As the released version saves it: it stays on, with no time made up for it.
        await File.WriteAllTextAsync(
            Path.Combine(_root, "notion.json"),
            $$$"""{"formatVersion":1,"notion":{"isOn":true,"parts":{"summary":true,"ownNotes":true,"transcript":false},"workspaceId":"w","workspaceName":"Acme","pageId":"{{{Parent}}}","pageName":"Meetings"}}""");
        Assert.Equal(new(new(true, NoteParts.Default, "w", "Acme", Parent, "Meetings"), NoteAppsStoreState.Ready), _destination.ReadSetup());
        Assert.True(Save());
        Assert.Null(Since());
        Assert.DoesNotContain("onSince", await File.ReadAllTextAsync(Path.Combine(_root, "notion.json")), StringComparison.Ordinal);
    }

    // The user's client note goes under the client's page, and the page they set up stays set up.
    [Fact]
    public async Task APageForOneNoteLeavesTheSavedOneAlone()
    {
        const string Client = "00000000-0000-0000-0000-000000000002";
        await SignedInAndSetUp();
        _notion.Add(Client, "Acme Corp", parent: null);
        var saved = _destination.ReadSetup().Setup;
        var place = _destination.PlaceOf(new(Client, "Acme Corp", null))!;

        var sent = await _service.SendAsync(new(_id, Place: place));

        Assert.Equal((NoteSendOutcome.Done, "Acme Corp"), (sent.Outcome, sent.Folder));
        Assert.Equal(sent.FilePath, _notion.ChildOf(Client));
        Assert.Equal(saved, _destination.ReadSetup().Setup);
        INoteDestination app = _destination;
        Assert.Null(app.Unavailable(place));
        Assert.Equal(NoteSendReason.OtherWorkspace, app.Unavailable(place with { Home = "v" }));
        await _destination.SignOutAsync();
        Assert.Equal(NoteSendReason.SignedOut, app.Unavailable(place));
    }

    private NotionDestination Destination() => new(_root, _secrets, "1.0", _notion, _clock);

    private async Task SignIn(NotionDestination? destination = null) => Assert.Equal(
        NotionSignInOutcome.Done,
        await (destination ?? _destination).SignInAsync(address => Answer(address, "code=good")));

    private async Task SignedInAndSetUp()
    {
        await SignIn();
        Assert.True(_destination.SaveNotion(new(Parent, "Meetings", null), NoteParts.Default));
    }

    private SentNote Record()
    {
        var records = new SentNoteStore(((INoteDestination)_destination).RecordFile);
        Assert.True(records.TryRead(_store.GetMeetingDirectory(_id), out var sent));
        return sent;
    }

    private static string Hash(string text) => NotionNoteText.Hash(text);

    private static Dictionary<string, string> Query(Uri address) =>
        address.Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2))
            .ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]));

    // What the person's browser does when Notion sends it back to this PC.
    private static async Task<HttpStatusCode> Answer(Uri authorize, string answer, string? state = null)
    {
        var asked = Query(authorize);
        using var browser = new HttpClient();
        using var reply = await browser.GetAsync(
            new Uri($"{asked["redirect_uri"]}?{answer}&state={state ?? asked["state"]}"));
        return reply.StatusCode;
    }

    private sealed class Secrets : INoteSecretStore
    {
        public string? Value { get; set; }

        public bool Refuses { get; set; }

        public ApiKeyReadResult Read() => Value is null ? ApiKeyReadResult.Missing : ApiKeyReadResult.Found(Value);

        public bool Write(string secret)
        {
            if (Refuses)
            {
                return false;
            }

            Value = secret;
            return true;
        }

        public bool Delete()
        {
            Value = null;
            return true;
        }
    }

    /// <summary>Time that moves only when the test says so; due timers ring as it does.</summary>
    internal sealed class ManualClock : TimeProvider
    {
        private readonly List<Alarm> _alarms = [];
        private DateTimeOffset _now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by)
        {
            List<Alarm> due;
            lock (_alarms)
            {
                _now += by;
                due = _alarms.Where(alarm => alarm.Due <= _now).ToList();
                _alarms.RemoveAll(due.Contains);
            }

            due.ForEach(alarm => alarm.Ring());
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var alarm = new Alarm(this, () => callback(state));
            alarm.Change(dueTime, period);
            return alarm;
        }

        private sealed class Alarm(ManualClock clock, Action ring) : ITimer
        {
            public DateTimeOffset Due { get; private set; }

            public void Ring() => ring();

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._alarms)
                {
                    clock._alarms.Remove(this);
                    if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        Due = clock._now + dueTime;
                        clock._alarms.Add(this);
                    }
                }

                return true;
            }

            public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed record Fault(
        HttpStatusCode Status, string? ToolError = null, int? RetryAfter = null, bool Drops = false, bool Works = false)
    {
        public static Fault None { get; } = new(HttpStatusCode.OK);

        public static Fault Lost { get; } = new(HttpStatusCode.OK, Drops: true);

        public static Fault LostAfterWork { get; } = new(HttpStatusCode.OK, Drops: true, Works: true);

        public static Fault Tool(string error) => new(HttpStatusCode.OK, error);
    }

    private sealed class Held
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public void Release() => _released.TrySetResult();

        public Task WaitAsync(CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            return _released.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
    }

    private sealed class FakePage
    {
        public required string Title { get; set; }
        public required string? Parent { get; init; }
        public required string Text { get; set; }
    }

    /// <summary>
    /// Notion's sign-in service and MCP server. The shapes of its replies are those of the Mac's <c>FakeNotion</c>
    /// (<c>NotionMCPClientTests.swift</c>), which the Mac measured.
    /// </summary>
    private sealed class FakeNotion : HttpMessageHandler
    {
        private readonly Dictionary<string, FakePage> _pages = [];
        private readonly Dictionary<string, Queue<Fault>> _faults = [];
        private readonly Dictionary<string, Held> _holds = [];
        private readonly Dictionary<string, int> _calls = [];
        private int _tokens;

        public List<Dictionary<string, string>> TokenRequests { get; } = [];
        public Dictionary<string, string> Lists { get; } = [];
        public (string Id, string Name) Workspace { get; set; } = ("w", "Acme");
        public int Requests { get; private set; }
        public int LoseRefreshes { get; set; }
        public string? RefreshError { get; set; }
        public HttpStatusCode RevokeStatus { get; set; } = HttpStatusCode.OK;
        public Action? OnCall { get; set; }

        public void Add(string id, string title, string? parent, string text = "") =>
            _pages[id] = new() { Title = title, Parent = parent, Text = text };

        public void Remove(string id) => _pages.Remove(id);

        public string? ChildOf(string parent) => _pages.FirstOrDefault(page => page.Value.Parent == parent).Key;

        public FakePage Page(string id) => _pages[id];

        public int Count(string tool) => _calls.GetValueOrDefault(tool);

        public void Fail(string tool, params Fault[] faults) => _faults[tool] = new(faults);

        public Held Hold(string what) => _holds[what] = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (request.Method == HttpMethod.Get && request.RequestUri!.Host == "127.0.0.1")
            {
                _ = await Answer(request.RequestUri, "code=good");
                return Reply(string.Empty);
            }

            Assert.True(request.RequestUri!.GetLeftPart(UriPartial.Authority) is "https://mcp.notion.com" or "http://127.0.0.1:5123");
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return request.RequestUri.AbsolutePath switch
            {
                "/register" => Reply("""{"client_id":"client-1"}""", HttpStatusCode.Created),
                "/token" => await TokenAsync(body, cancellationToken),
                "/mcp" => await McpAsync(JsonNode.Parse(body)!.AsObject(), cancellationToken),
                _ => Reply(string.Empty, HttpStatusCode.NotFound),
            };
        }

        private async Task<HttpResponseMessage> TokenAsync(string body, CancellationToken cancellationToken)
        {
            var fields = body.Split('&').Select(part => part.Split('=', 2))
                .ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1].Replace('+', ' ')));
            TokenRequests.Add(fields);
            if (fields.ContainsKey("token"))
            {
                return Reply(string.Empty, RevokeStatus);
            }

            if (_holds.Remove(fields["grant_type"], out var held))
            {
                await held.WaitAsync(cancellationToken);
            }

            if (fields.GetValueOrDefault("code") == "blocked")
            {
                return Reply(string.Empty, HttpStatusCode.Forbidden);
            }

            if (fields["grant_type"] == "refresh_token")
            {
                if (LoseRefreshes-- > 0)
                {
                    throw new HttpRequestException("lost");
                }

                if (RefreshError is { } error)
                {
                    return Reply($$"""{"error":"{{error}}"}""", HttpStatusCode.BadRequest);
                }
            }

            var number = ++_tokens;
            return Reply(
                $$"""{"access_token":"access-{{number}}","token_type":"bearer","expires_in":28800,"refresh_token":"refresh-{{number}}","workspace_id":"{{Workspace.Id}}","workspace_name":"{{Workspace.Name}}"}""");
        }

        private async Task<HttpResponseMessage> McpAsync(JsonObject message, CancellationToken cancellationToken)
        {
            var method = (string)message["method"]!;
            var tool = method == "tools/call" ? (string)message["params"]!["name"]! : method;
            _calls[tool] = Count(tool) + 1;
            if (_holds.Remove(tool, out var held))
            {
                await held.WaitAsync(cancellationToken);
            }

            var fault = _faults.GetValueOrDefault(tool) is { Count: > 0 } queue ? queue.Dequeue() : Fault.None;
            var arguments = message["params"]?["arguments"]?.AsObject();
            if (fault.Drops)
            {
                if (fault.Works)
                {
                    _ = Run(tool, arguments!);
                }

                throw new HttpRequestException("lost");
            }

            if (fault.Status != HttpStatusCode.OK)
            {
                var refused = Reply(string.Empty, fault.Status);
                if (fault.RetryAfter is { } seconds)
                {
                    refused.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
                }

                return refused;
            }

            if (message["id"] is not { } id)
            {
                return Reply(string.Empty, HttpStatusCode.Accepted);
            }

            JsonNode result;
            switch (method)
            {
                case "initialize":
                    result = new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject() };
                    break;
                case "tools/list":
                    string[] tools = ["notion-fetch", "notion-create-pages", "notion-update-page", "notion-list-pages", "notion-search", "notion-delete-pages"];
                    result = new JsonObject
                    {
                        ["tools"] = new JsonArray([.. tools.Select(name => new JsonObject { ["name"] = name })]),
                    };
                    break;
                default:
                    OnCall?.Invoke();
                    var (value, error) = fault.ToolError is { } told ? (null, told) : Run(tool, arguments!);
                    result = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = error ?? value!.ToJsonString() }),
                        ["isError"] = error is not null,
                    };
                    break;
            }

            var answer = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString();
            // Mac: "reads an event stream, and a reply that has only the text".
            var reply = method == "initialize"
                ? Reply(answer)
                : Reply($"event: message\r\ndata: {answer}\n\n", type: "text/event-stream");
            reply.Headers.Add("Mcp-Session-Id", "session-1");
            return reply;
        }

        private (JsonNode? Value, string? Error) Run(string tool, JsonObject arguments)
        {
            const string NotFound = """{"code":"object_not_found"}""";
            switch (tool)
            {
                case "notion-fetch":
                    var id = (string)arguments["id"]!;
                    return _pages.TryGetValue(id, out var page)
                        ? (new JsonObject { ["metadata"] = new JsonObject { ["type"] = "page" }, ["text"] = Shown(id, page) }, null)
                        : (null, NotFound);
                case "notion-create-pages":
                    var parent = (string)arguments["parent"]!["page_id"]!;
                    var made = arguments["pages"]![0]!;
                    var next = Guid.NewGuid().ToString("D");
                    Add(next, (string)made["properties"]!["title"]!, parent, (string?)made["content"] ?? string.Empty);
                    return (new JsonObject { ["pages"] = new JsonArray(new JsonObject { ["id"] = next }) }, null);
                case "notion-update-page":
                    var target = (string)arguments["page_id"]!;
                    if (!_pages.TryGetValue(target, out var there))
                    {
                        return (null, NotFound);
                    }

                    if ((string)arguments["command"]! == "replace_content")
                    {
                        there.Text = (string)arguments["new_str"]!;
                    }
                    else
                    {
                        there.Title = (string)arguments["properties"]!["title"]!;
                    }

                    return (new JsonObject { ["page_id"] = target }, null);
                case "notion-delete-pages":
                    Assert.True((bool)arguments["user_confirmed"]!);
                    var gone = (string)arguments["page_ids"]!.AsArray().Single()!;
                    return _pages.Remove(gone)
                        ? (new JsonObject { ["results"] = new JsonArray(new JsonObject { ["id"] = gone }) }, null)
                        : (null, NotFound);
                default:
                    var list = Lists.GetValueOrDefault((string?)arguments["source"] ?? "search", """{"results":[]}""");
                    return list.StartsWith('{') ? (JsonNode.Parse(list), null) : (null, NotFound);
            }
        }

        private string Shown(string id, FakePage page)
        {
            static string Url(string id) => "https://app.notion.com/p/" + id.Replace("-", string.Empty, StringComparison.Ordinal);
            var children = _pages.Where(child => child.Value.Parent == id)
                .Select(child => $"<page url=\"{Url(child.Key)}\">\n{child.Value.Title}\n</page>");
            var blocks = string.Join("\n\n", new[] { page.Text }.Concat(children).Where(block => block.Length > 0));
            var content = blocks.Length == 0
                ? "<blank-page>This page is blank and has no content.</blank-page>"
                : $"<content>\n{blocks}\n</content>";
            var title = JsonSerializer.Serialize(page.Title);
            return $"Here is the result of \"fetch\" as of now:\n<page url=\"{Url(id)}\">\n<ancestor-path></ancestor-path>\n"
                + $"<properties>\n{{\"title\":{title}}}\n</properties>\n{content}\n</page>";
        }

        private static HttpResponseMessage Reply(
            string body, HttpStatusCode status = HttpStatusCode.OK, string type = "application/json") =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, type) };
    }
}
