using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.NoteApps;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Who a saved client is, and the file they are kept in. Ref: #842.</summary>
public sealed class NoteClientTests : IDisposable
{
    private static readonly NoteClientPlace Place = new(NoteApp.Obsidian, @"C:\vault", "vault", "Clients/Acme", "Clients/Acme");

    private readonly string _root = Directory.CreateTempSubdirectory("ew-clients-").FullName;
    private readonly MeetingNotionTests.ManualClock _clock = new();
    private readonly NoteClientStore _store;

    public NoteClientTests() => _store = new(_root, _clock);

    private string FilePath => Path.Combine(_root, "note-clients.json");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // The user's note goes to the folder of the person they met, and to nobody's on a guess.
    [Fact]
    public void AClientIsFoundByANumberFirstThenByAFullNameAndNeverByHalfOfOne()
    {
        var acme = Client("Alex Rivera", "4155550100");
        var other = Client("Sam Stone", "4155550111");
        NoteClientMatch Match(params NotePerson[] people) => NoteClientMatch.Of(people, [acme, other]);

        Assert.Equal((NoteClientMatchKind.OneClient, acme), Of(Match(new NotePerson("alex RIVERA"))));
        // The number says who called, whatever name the page gives them.
        Assert.Equal((NoteClientMatchKind.OneClient, acme), Of(Match(new NotePerson("Sam Stone", "4155550100"))));
        Assert.Equal((NoteClientMatchKind.OneClient, other), Of(Match(new NotePerson("Sam Stone", "4155559999"))));
        Assert.Equal((NoteClientMatchKind.NoClient, null), Of(Match(new NotePerson("Alex"))));
        Assert.Equal((NoteClientMatchKind.NoClient, null), Of(Match()));
        Assert.Equal((NoteClientMatchKind.SeveralClients, null), Of(Match(new("Alex Rivera"), new("Sam Stone"))));
        Assert.Equal((NoteClientMatchKind.ClientAndOthers, acme), Of(Match(new("Alex Rivera"), new("Kim"))));
        Assert.Equal((NoteClientMatchKind.ClientAndOthers, acme), Of(Match(new("Alex Rivera"), new(null, "4155550122"))));
        Assert.Equal(
            NoteClientMatchKind.OneClient,
            NoteClientMatch.Of([new("Alex Rivera"), new("Kim")], [acme with { Names = ["Alex Rivera", "Kim"] }]).Kind);

        static (NoteClientMatchKind, NoteClient?) Of(NoteClientMatch match) => (match.Kind, match.Client);
    }

    // The user is offered to save a person only when one full name is known, and never their own.
    [Fact]
    public void OnlyTheOneOtherFullNameIsOffered()
    {
        var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), _clock.GetUtcNow(), FinalAsrEngine.Parakeet) with
        {
            CallParties = [new("Alex  Rivera", "+1 (415) 555-0100")],
            SpeakerNames = new Dictionary<int, string> { [MeetingSpeakerLabel.You] = "Me Myself", [1] = "alex rivera" },
        };
        var people = NoteClientMatch.People(record, ["Me Myself", "My Work Name", "Alex Rivera"], ["my work name"]);

        Assert.Equal([new("Alex Rivera", "4155550100")], people);
        var offer = NoteClientMatch.Of(people, []);
        Assert.Equal(("Alex Rivera", "4155550100"), (offer.OfferName, offer.OfferNumber));
        Assert.Null(NoteClientMatch.Of([new("Alex")], []).OfferName);
        Assert.Null(NoteClientMatch.Of([new("Alex Rivera"), new("Kim")], []).OfferName);
        Assert.Equal([new(null, "4155550100")], NoteClientMatch.People(record with { CallParties = null, SpeakerNames = null }, ["+1 415 555 0100"], []));
    }

    // The user types who a caller without a name was: that is one person, and the next call from the number is theirs.
    [Fact]
    public void OneNumberAndOneTypedNameAreOnePerson()
    {
        MeetingRecord Call(string? caller, params string[] typed) =>
            MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), _clock.GetUtcNow(), FinalAsrEngine.Parakeet) with
            {
                CallParties = [new(caller, "+1 (415) 555-0100")],
                SpeakerNames = typed.Index().ToDictionary(name => name.Index + 1, name => name.Item),
            };
        NoteClientMatch Match(MeetingRecord call, params NoteClient[] clients) =>
            NoteClientMatch.Of(NoteClientMatch.People(call, null, []), clients);
        var acme = Client("Acme Corp", "4155550100");

        var offer = Match(Call(null, "Alex Rivera"));
        Assert.Equal(("Alex Rivera", "4155550100"), (offer.OfferName, offer.OfferNumber));
        Assert.Equal((NoteClientMatchKind.OneClient, acme), (Match(Call(null, "Alex Rivera"), acme) is var one ? (one.Kind, one.Client) : default));
        Assert.Equal(NoteClientMatchKind.ClientAndOthers, Match(Call(null, "Alex Rivera", "Sam Stone"), acme).Kind);
        // The phone already says who called, so the typed name is somebody else beside them.
        Assert.Equal(NoteClientMatchKind.ClientAndOthers, Match(Call("Kim Lee", "Alex Rivera"), acme).Kind);
        // The call lists the typed name as a second caller: a call for two never goes to one client by itself.
        var conference = Call(null, "Alex Rivera") with { CallParties = [new(null, "+1 (415) 555-0100"), new("Alex Rivera", null)] };
        Assert.Equal(NoteClientMatchKind.ClientAndOthers, Match(conference, acme).Kind);
    }

    // A call with a voice nobody named goes to no client by itself: the second person may not belong to them.
    [Fact]
    public void AVoiceWithoutANameIsSomebodyElse()
    {
        MeetingRecord Talk(MeetingTrackKind track, int voices, params string[] typed) =>
            MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), _clock.GetUtcNow(), FinalAsrEngine.Parakeet) with
            {
                Turns = Enumerable.Range(0, voices + 1)
                    .Select(voice => new MeetingTranscriptTurn(Guid.NewGuid(), track, voice, voice + 1, "words", Voice: voice)).ToArray(),
                SpeakerNames = typed.Index().ToDictionary(name => name.Index + 1, name => name.Item),
            };
        var acme = Client("Alex Rivera", "4155550100");
        NoteClientMatchKind Match(MeetingRecord talk, params string[] callPage) =>
            NoteClientMatch.Of(NoteClientMatch.People(talk, callPage, ["Me Myself"]), [acme]).Kind;

        Assert.Equal(NoteClientMatchKind.OneClient, Match(Talk(MeetingTrackKind.System, 1, "Alex Rivera")));
        Assert.Equal(NoteClientMatchKind.ClientAndOthers, Match(Talk(MeetingTrackKind.System, 2, "Alex Rivera")));
        Assert.Equal(NoteClientMatchKind.NoClient, Match(Talk(MeetingTrackKind.System, 2)));
        // The call page lists everybody.
        Assert.Equal(NoteClientMatchKind.OneClient, Match(Talk(MeetingTrackKind.System, 2, "Alex Rivera"), "Alex Rivera"));
        // In one room, one of the voices is the user's.
        Assert.Equal(NoteClientMatchKind.OneClient, Match(Talk(MeetingTrackKind.Microphone, 2, "Alex Rivera")));
        Assert.Equal(NoteClientMatchKind.ClientAndOthers, Match(Talk(MeetingTrackKind.Microphone, 3, "Alex Rivera")));
        Assert.Equal(NoteClientMatchKind.ClientAndOthers, Match(Talk(MeetingTrackKind.Microphone, 3, "Alex Rivera", "me myself")));
    }

    [Theory]
    [InlineData("Interview with Alex", true)]
    [InlineData("2. vorstellungsgesprach", true)]
    [InlineData("Entretien: Alex", true)]
    [InlineData("Interviewing trends", false)]
    [InlineData(null, false)]
    public void AnInterviewIsKnownByAWholeWord(string? title, bool expected) =>
        Assert.Equal(expected, NoteClientMatch.IsInterview(title));

    // The user's clients, names and switches are there after a restart, and an old switch keeps its start.
    [Fact]
    public void ClientsAreSavedAndEachChangeKeepsTheRest()
    {
        var changes = 0;
        _store.Changed += () => changes++;
        Assert.Equal((0, null, NoteAppsStoreState.Ready), State());
        var alex = _store.Save("Alex Rivera", "+1 (415) 555-0100", Place, automatic: false)!;
        Assert.Null(alex.AutomaticSince);
        Assert.False(_store.Read().Setup.IsAnythingAutomatic);
        var since = _clock.GetUtcNow();
        Assert.True(_store.SetAutomatic(alex.Id, on: true));
        _clock.Advance(TimeSpan.FromHours(1));

        // Saved a second time, by another name on the same number: still one client, and on since the first time.
        var again = _store.Save("Alexandra Rivera", "4155550100", Place with { Folder = "B" }, automatic: true)!;
        Assert.Equal((alex.Id, "Alex Rivera", "B", since), (again.Id, again.Name, again.Place.Folder, again.AutomaticSince));
        Assert.Equal(["Alex Rivera", "Alexandra Rivera"], again.Names);
        Assert.True(_store.Rename(alex.Id, "Acme"));
        Assert.True(_store.MoveTo(alex.Id, Place));
        Assert.True(_store.SetEveryoneElse(NoteApp.Notion));
        Assert.Equal(6, changes);

        var read = new NoteClientStore(_root, _clock).Read().Setup;
        var saved = Assert.Single(read.Clients);
        Assert.Equal(("Acme", Place, since), (saved.Name, saved.Place, saved.AutomaticSince));
        Assert.Equal(["Alex Rivera", "Alexandra Rivera"], saved.Names);
        Assert.Equal(["4155550100"], saved.Numbers);
        Assert.Equal(new(NoteApp.Notion, _clock.GetUtcNow()), read.EveryoneElse);

        Assert.True(_store.SetAutomatic(alex.Id, on: false));
        Assert.True(_store.SetEveryoneElse(null));
        Assert.Equal((1, null, NoteAppsStoreState.Ready), State());
        Assert.True(_store.Remove(alex.Id));
        Assert.False(_store.Rename(alex.Id, "Acme"));
        Assert.Equal((0, null, NoteAppsStoreState.Ready), State());
    }

    // The user picks another app for everyone else, and the meetings since they turned it on still go.
    [Fact]
    public void AnotherAppForEveryoneElseKeepsItsStart()
    {
        var since = _clock.GetUtcNow();
        Assert.True(_store.SetEveryoneElse(NoteApp.Obsidian));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.True(_store.SetEveryoneElse(NoteApp.Notion));
        Assert.Equal(new(NoteApp.Notion, since), State().Item2);

        Assert.True(_store.SetEveryoneElse(null));
        Assert.True(_store.SetEveryoneElse(NoteApp.Notion));
        Assert.Equal(new(NoteApp.Notion, _clock.GetUtcNow()), State().Item2);
    }

    // The user loses no client to a file that is busy, damaged or from a newer version.
    [Fact]
    public void AFileThatCannotBeReadIsNeverWrittenOver()
    {
        Assert.NotNull(_store.Save("Alex Rivera", null, Place, automatic: true));
        var saved = File.ReadAllText(FilePath);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(NoteAppsStoreState.Unreadable, _store.Read().State);
            Assert.Null(_store.Save("Sam Stone", null, Place, automatic: true));
        }

        Assert.Equal(saved, File.ReadAllText(FilePath));

        var newer = saved.Replace("\"formatVersion\": 1", "\"formatVersion\": 2", StringComparison.Ordinal);
        File.WriteAllText(FilePath, newer);
        Assert.Equal((1, null, NoteAppsStoreState.NewerVersion), State());
        Assert.False(_store.SetEveryoneElse(NoteApp.Obsidian));
        Assert.Equal(newer, File.ReadAllText(FilePath));

        const string damaged = "{\"formatVersion\":1,\"clients\":[{\"name\":\"Alex\"}]}";
        File.WriteAllText(FilePath, damaged);
        Assert.Equal((0, null, NoteAppsStoreState.Unreadable), State());
        Assert.Equal((0, null, NoteAppsStoreState.Unreadable), State());
        Assert.Equal(damaged, File.ReadAllText(Assert.Single(Directory.GetFiles(_root, "note-clients.damaged-*.json"))));
        Assert.NotNull(_store.Save("Sam Stone", null, Place, automatic: false));
        Assert.Equal((1, null, NoteAppsStoreState.Ready), State());
    }

    private (int, NoteEveryoneElse?, NoteAppsStoreState) State()
    {
        var read = _store.Read();
        return (read.Setup.Clients.Count, read.Setup.EveryoneElse, read.State);
    }

    private static NoteClient Client(string name, string number) => new(Guid.NewGuid(), name, [name], [number], Place);
}
