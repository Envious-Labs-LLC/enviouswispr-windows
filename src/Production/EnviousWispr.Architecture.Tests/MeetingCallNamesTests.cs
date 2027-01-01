using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Who a meeting's call page showed talking, and where that is kept. Ref: #837.</summary>
public sealed class MeetingCallNamesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ew-call-names-837-");
    private readonly MeetingStore _store;

    public MeetingCallNamesTests() => _store = new MeetingStore(_root.FullName);

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(recursive: true);
    }

    [Fact]
    public void ATileGivesItsOwnFirstTextAndIsTalkingWhenTheMarkIsAnywhereInIt()
    {
        var page = Box(
            Tile(Box(Words("Priya Raman")), Mark("IisKdb kssMZb")),
            Tile(Words("Sam Okafor"), Mark("IisKdb"), Tile(Words("Shared screen"), Mark("BlxGDf"))));

        var tiles = CallPageRule.Meet.ReadTiles(page);

        Assert.Equal(
            [new CallTile("Priya Raman", true), new CallTile("Sam Okafor", false), new CallTile("Shared screen", true)],
            tiles);
        Assert.Equal(["Priya Raman", "Shared screen"], CallPageRule.TalkingNames(tiles));
    }

    [Fact]
    public void AReadingThatCannotSayWhoSpokeIsNotUsed()
    {
        // No tile the rule knows, a talker with no name, and a talker whose name two tiles carry.
        Assert.Null(CallPageRule.TalkingNames(CallPageRule.Meet.ReadTiles(Box(Box(Words("Priya Raman"), Mark("kssMZb"))))));
        Assert.Null(CallPageRule.TalkingNames([new(null, true), new("Sam Okafor", false)]));
        Assert.Null(CallPageRule.TalkingNames([new("Sam", true), new("Sam", false)]));
        // Silence is a good reading, and so is a tile nobody can name while it is quiet.
        Assert.Empty(CallPageRule.TalkingNames([new(null, false), new("Sam", false)])!);
    }

    [Fact]
    public void ATeamsTileIsAMenuItemNamedByItsOwnLabel()
    {
        var page = Box(
            Item("Guest Priya Unverified", Box(Mark("vdi-frame-occlusion"))),
            Item("Sam Okafor", Words("SO")),
            Item(string.Empty));

        var tiles = CallPageRule.TeamsWeb.ReadTiles(page);

        Assert.Equal([new CallTile("Guest Priya", true), new CallTile("Sam Okafor", false), new CallTile(null, false)], tiles);
        Assert.True(CallPageRule.TeamsWeb.IsCallAddress("https://teams.live.com/v2/"));
        Assert.False(CallPageRule.TeamsWeb.IsCallAddress("https://teams.live.com.example.org/v2/"));
        Assert.Empty(CallPageRule.Meet.ReadTiles(page));
        // Teams has one address for chat and calls, so its page is read only while it shows the button to leave.
        Assert.Equal("hangup-button", CallPageRule.TeamsWeb.JoinedCallButtonId);
        Assert.Null(CallPageRule.Meet.JoinedCallButtonId);
    }

    [Fact]
    public void TheAppReadsOnlyTheCallServicesThatPassedARealCall()
    {
        // Google Meet's rule is here to be tried, and the app does not read with it.
        Assert.Equal([CallPageRule.TeamsWeb], CallPageRule.Released);
        Assert.Equal([CallPageRule.Meet, CallPageRule.TeamsWeb], CallPageRule.All);
    }

    [Fact]
    public void AVoiceTakesTheNameThePageShowedWhileItSpokeAndNobodyIsNamedOnLess()
    {
        static MeetingTranscriptTurn Said(int voice, long from, long to) =>
            new(Guid.NewGuid(), MeetingTrackKind.System, from, to, "words", Voice: voice);
        static CallSighting Lit(long atMs, params string[] names) => new(atMs, names);
        MeetingTranscriptTurn[] turns =
        [
            Said(1, 0, 4_000), Said(2, 10_000, 14_000), Said(3, 20_000, 24_000), Said(4, 30_000, 34_000),
            new(Guid.NewGuid(), MeetingTrackKind.Microphone, 40_000, 44_000, "mine"),
        ];
        var log = new CallSpeakerLog(
            [],
            [
                // Three clean votes; a moment with two lit counts for neither.
                Lit(1_000, "Priya"), Lit(1_500, "Priya"), Lit(2_000, "Priya"), Lit(2_500, "Priya", "Sam"),
                // Each shown half a second late: the first belongs to the silence before, the last still to voice 2.
                Lit(10_200, "Sam"), Lit(11_000, "Sam"), Lit(12_000, "Sam"), Lit(14_400, "Sam"),
                // Two votes only.
                Lit(21_000, "Ana"), Lit(22_000, "Ana"),
                // Six in ten.
                Lit(31_000, "Ben"), Lit(31_500, "Ben"), Lit(32_000, "Ben"), Lit(32_500, "Cam"), Lit(33_000, "Cam"),
                // While only the user spoke.
                Lit(41_000, "Me"), Lit(41_500, "Me"), Lit(42_000, "Me"),
            ]);

        var names = CallSpeakerNamer.Propose(log, turns);

        Assert.Equal([(1, "Priya"), (2, "Sam")], names.OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value)));
        Assert.Empty(CallSpeakerNamer.Propose(log with { FormatVersion = 2 }, turns));
        // Two voices claiming one name equally: neither has it.
        var shared = new CallSpeakerLog(
            [],
            [Lit(1_000, "Priya"), Lit(2_000, "Priya"), Lit(3_000, "Priya"), Lit(11_000, "Priya"), Lit(12_000, "Priya"), Lit(13_000, "Priya")]);
        Assert.Empty(CallSpeakerNamer.Propose(shared, turns));
    }

    [Fact]
    public void AReadNameFillsOnlyAnEmptyVoiceAndAnEmptiedOneStaysEmpty()
    {
        var read = new Dictionary<int, string> { [1] = "Guest Priya", [2] = "Guest Sam" };
        var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet) with
        {
            Turns =
            [
                new(Guid.NewGuid(), MeetingTrackKind.System, 0, 1_000, "one", Voice: 1),
                new(Guid.NewGuid(), MeetingTrackKind.System, 2_000, 3_000, "two", Voice: 2),
            ],
        };

        var typed = MeetingSpeakers.WithCallNames(new Dictionary<int, string> { [2] = "guest priya" }, null, read);
        var emptied = MeetingSpeakers.WithName(record with { SpeakerNames = read }, 2, string.Empty)!;
        var again = MeetingSpeakers.WithCallNames(null, emptied.DismissedCallNames, read);
        var typedBack = MeetingSpeakers.WithName(emptied, 1, "Guest Sam")!;

        // Voice 2 keeps what was typed, and that name is not given to voice 1 as well.
        Assert.Equal("guest priya", Assert.Single(typed!).Value);
        Assert.Equal([(1, "Guest Priya")], again!.Select(pair => (pair.Key, pair.Value)));
        Assert.Null(typedBack.DismissedCallNames);
    }

    [Theory]
    [InlineData("https://meet.google.com/abc-defg-hij", true)]
    [InlineData("https://meet.google.com/abc-defg-hij?authuser=1", true)]
    [InlineData("https://meet.google.com/meet/abc-defg-hij", true)]
    [InlineData("https://meet.google.com/landing", false)]
    [InlineData("http://meet.google.com/abc-defg-hij", false)]
    [InlineData("https://meet.google.com.example.org/abc-defg-hij", false)]
    public void OnlyAGoogleMeetCallAddressIsRead(string address, bool isCall) =>
        Assert.Equal(isCall, CallPageRule.Meet.IsCallAddress(address));

    [Fact]
    public void TheNamesOfferedForAVoiceAreTheCallsWithoutThoseOtherVoicesHave()
    {
        var names = new Dictionary<int, string> { [1] = "Priya Raman", [2] = "Sam" };

        Assert.Equal(["Sam", "Alex"], MeetingSpeakers.Offered(["Priya Raman", "Sam", "Alex", "alex", " "], names, 2));
        Assert.Empty(MeetingSpeakers.Offered(null, names, 1));
    }

    [Fact]
    public async Task SightingsCarryTheMeetingsOwnTimeAndNoneIsTakenWhileADictationRuns()
    {
        var meetingId = Guid.NewGuid();
        var talking = new CallPageRead(CallPageStatus.Read, [new("Priya Raman", true), new("Sam Okafor", false)]);
        // Before anybody is seen talking, what looks like a tile may be a menu of a page with no call in it.
        var quiet = new CallPageRead(CallPageStatus.Read, [new("Calendar", false)]);
        var reader = new Reader(quiet, talking, talking, talking);
        // Each read takes a second. A dictation runs at the start, and another begins during the second read.
        var now = TimeSpan.Zero;
        var dictating = true;
        reader.OnRead = count =>
        {
            now += TimeSpan.FromSeconds(1);
            dictating |= count == 2;
        };
        CallSpeakerLog? saved = null;
        await using var coordinator = new MeetingCallNamesCoordinator(
            reader,
            () => new MeetingMoment(meetingId, now),
            () =>
            {
                var was = dictating;
                dictating = false;
                return was;
            },
            (id, log, _) =>
            {
                Assert.Equal(meetingId, id);
                saved = log;
                return Task.CompletedTask;
            },
            pollInterval: TimeSpan.FromMilliseconds(5));

        coordinator.StartSession();
        await reader.ReadOut.WaitAsync(TimeSpan.FromSeconds(10));
        await coordinator.StopSessionAsync();

        Assert.NotNull(saved);
        // Only who was seen talking is kept, at the middle of the read that saw it.
        Assert.Equal(["Priya Raman"], saved.Names);
        Assert.Equal([2_500L, 3_500, 4_500], saved.Sightings.Take(3).Select(sighting => sighting.AtMs));
        Assert.All(saved.Sightings, sighting => Assert.Equal(["Priya Raman"], sighting.Talking));
    }

    [Theory]
    [InlineData(13)] // Covered for a moment: the clock is only two further on.
    [InlineData(47)] // Covered for long.
    public async Task ALookAtAPageWhoseClockStandsStillIsNotKept(int shownAgainAt)
    {
        // The window is covered after the third look: the page goes on saying who was talking then, at the same time
        // on the call's clock, until it is shown again.
        var reader = new Reader(
            Clocked("Priya Raman", 10),
            Clocked("Priya Raman", 11),
            Clocked("Sam Okafor", 12),
            Clocked("Sam Okafor", 12),
            Clocked("Sam Okafor", 12),
            Clocked("Sam Okafor", 12),
            Clocked("Priya Raman", shownAgainAt),
            Clocked("Priya Raman", shownAgainAt + 1),
            Clocked("Priya Raman", shownAgainAt + 2),
            CallPageRead.Without(CallPageStatus.NoCallPage));

        var saved = await Saved(reader);

        // Each look waits for the clock to move on. Nothing seen in the second that stood is kept, nor the look that
        // saw the page move again; the one after that is kept once the next shows the clock running.
        Assert.Equal([250L, 750, 3_750], saved!.Sightings.Select(sighting => sighting.AtMs));
        Assert.All(saved.Sightings, sighting => Assert.Equal(["Priya Raman"], sighting.Talking));
        Assert.Equal(["Priya Raman"], saved.Names);
    }

    [Fact]
    public async Task ASecondThatStoodStillAsTheSpeakerChangedNamesNobody()
    {
        // The window is hidden for a moment as somebody else starts to speak: the page goes on showing the one before
        // at one second of the call's clock, read three times, before it is drawn again.
        var saved = await Saved(new Reader(
            Clocked("Priya Raman", 10), Clocked("Priya Raman", 10), Clocked("Priya Raman", 10), Clocked("Sam Okafor", 11),
            CallPageRead.Without(CallPageStatus.NoCallPage)));

        Assert.Equal(250, Assert.Single(saved!.Sightings).AtMs);
        MeetingTranscriptTurn[] newcomer = [new(Guid.NewGuid(), MeetingTrackKind.System, 0, 5_000, "the newcomer speaks", Voice: 2)];
        Assert.Empty(CallSpeakerNamer.Propose(saved, newcomer));
    }

    [Fact]
    public async Task ASecondThatShowedTwoPeopleInTurnCountsForNeither()
    {
        var saved = await Saved(new Reader(
            Clocked("Priya Raman", 10), Clocked("Sam Okafor", 10), Clocked("Sam Okafor", 11), Clocked("Sam Okafor", 11),
            Clocked("Sam Okafor", 12), CallPageRead.Without(CallPageStatus.NoCallPage)));

        var kept = Assert.Single(saved!.Sightings);
        Assert.Equal((1_250L, "Sam Okafor"), (kept.AtMs, Assert.Single(kept.Talking)));
    }

    [Fact]
    public async Task TheClockPassingTheHourStillCountsAsMovingOn()
    {
        var saved = await Saved(new Reader(
            Shown("59:58"), Shown("59:59"), Shown("1:00:00"), Shown("1:00:01"), CallPageRead.Without(CallPageStatus.NoCallPage)));

        Assert.Equal([250L, 750, 1_250], saved!.Sightings.Select(sighting => sighting.AtMs));
    }

    [Fact]
    public async Task LooksAtAQuietCallKeepTheClockInStep()
    {
        CallPageRead Quiet(int clock) => new(CallPageStatus.Read, [new("Priya Raman", false)], NeedsClock: true, Clock: clock);

        var saved = await Saved(new Reader(
            Quiet(10), Quiet(11), Quiet(12), Quiet(13), Quiet(14), Quiet(15), Clocked("Priya Raman", 16),
            Quiet(17), CallPageRead.Without(CallPageStatus.NoCallPage)));

        Assert.Equal(3_250, Assert.Single(saved!.Sightings).AtMs);
    }

    [Fact]
    public async Task APageThatShouldHaveAClockAndShowsNoneNamesNobody()
    {
        var none = new CallPageRead(CallPageStatus.Read, [new("Priya Raman", true)], NeedsClock: true);

        Assert.Null(await Saved(new Reader(none, none, none, CallPageRead.Without(CallPageStatus.NoCallPage))));
    }

    [Theory]
    [InlineData("02:14", 134)]
    [InlineData("0:07", 7)]
    [InlineData("1:02:03", 3723)]
    [InlineData("75:10", 4510)]
    [InlineData("7:42 PM", null)]
    [InlineData("12:60", null)]
    [InlineData("note 12", null)]
    public void OnlyATextThatIsAClockIsReadAsOne(string text, int? seconds) =>
        Assert.Equal(seconds, CallPageRule.ClockSeconds(text));

    // The other guests' tiles and the leave button as they stood on a real call's page in each language.
    [Theory]
    [InlineData("Leave", "Guest Priya Unverified", "Guest Vera")]
    [InlineData("Leave (Ctrl+Shift+H)", "Guest Priya Unverified", "Guest Vera")]
    [InlineData("Verlassen", "Guest Priya Ungeprüft", "Guest Vera")]
    [InlineData("Quitter", "Guest Priya Non vérifié", "Guest Vera")]
    [InlineData("Salir", "Guest Priya No comprobado", "Guest Vera")]
    public void AGuestsNameLosesTheWordTeamsAddsInEachLanguageSeen(string leave, string other, string own)
    {
        var page = Box(Item(other, Mark("vdi-frame-occlusion")), Item(own));

        var tiles = CallPageRule.TeamsWeb.ReadTiles(page, CallPageRule.TeamsNameSuffix(leave)!);

        Assert.Equal([new CallTile("Guest Priya", true), new CallTile(own, false)], tiles);
    }

    [Fact]
    public void ANoBreakBlankAndASplitAccentAreTheSameWord()
    {
        // "Non vérifié" with its blanks no-break ones and each é written as e and an accent.
        var page = Box(Item("Guest Priya\u00a0Non\u00a0ve\u0301rifie\u0301"));

        var tile = Assert.Single(CallPageRule.TeamsWeb.ReadTiles(page, CallPageRule.TeamsNameSuffix("Quitter")!));

        Assert.Equal("Guest Priya", tile.Name);
    }

    [Theory]
    [InlineData("Leave", "Guest Priya Ungeprüft")]
    [InlineData("Verlassen", "Guest Priya Unverified")]
    [InlineData("Salir", "Guest Priya Non vérifié")]
    public void ATileWordInAnotherLanguageThanTheLeaveButtonNamesNobody(string leave, string label)
    {
        var tiles = CallPageRule.TeamsWeb.ReadTiles(Box(Item(label, Mark("vdi-frame-occlusion"))), CallPageRule.TeamsNameSuffix(leave)!);

        Assert.Null(CallPageRule.TalkingNames(tiles));
    }

    [Theory]
    [InlineData("Afsluiten")]
    [InlineData("Leavetown")]
    [InlineData("Salirse")]
    [InlineData("")]
    public void ATeamsPageInALanguageNotSeenIsNotRead(string leave) => Assert.Null(CallPageRule.TeamsNameSuffix(leave));

    [Fact]
    public void TheCallsClockIsTheFirstTimeWrittenOnThePage()
    {
        var page = Box(Box(Words("Meeting"), Words("02:14")), Box(Words("10:30"), Item("Priya Raman")));

        Assert.Equal(134, CallPageRule.FirstClock(page));
        Assert.Null(CallPageRule.FirstClock(Box(Words("Meeting"), Item("02:14"))));
    }

    [Fact]
    public void TheTeamsPageIsCheckedByItsCallClock()
    {
        Assert.True(CallPageRule.TeamsWeb.HasCallClock);
        Assert.False(CallPageRule.Meet.HasCallClock);
    }

    private static CallPageRead Shown(string clock) => Clocked("Priya Raman", CallPageRule.ClockSeconds(clock)!.Value);

    private static CallPageRead Clocked(string talking, int clock) =>
        new(CallPageStatus.Read, [new(talking, true)], NeedsClock: true, Clock: clock);

    // What one recording keeps of these reads, made half a second of the meeting apart as the app makes them; null
    // when nothing is saved.
    private static async Task<CallSpeakerLog?> Saved(Reader reader)
    {
        var meetingId = Guid.NewGuid();
        var now = TimeSpan.Zero;
        reader.OnRead = _ => now += TimeSpan.FromMilliseconds(500);
        CallSpeakerLog? saved = null;
        await using var coordinator = new MeetingCallNamesCoordinator(
            reader,
            () => new MeetingMoment(meetingId, now),
            () => false,
            (_, log, _) =>
            {
                saved = log;
                return Task.CompletedTask;
            },
            pollInterval: TimeSpan.FromMilliseconds(5));

        coordinator.StartSession();
        await reader.ReadOut.WaitAsync(TimeSpan.FromSeconds(10));
        await coordinator.StopSessionAsync();
        return saved;
    }

    [Fact]
    public async Task AfterThreeReadsThatFailInARowTheMeetingIsNotReadAgain()
    {
        var failed = CallPageRead.Without(CallPageStatus.Failed, "read the tiles: COMException");
        var reader = new Reader(failed, failed, failed);
        var stopped = new TaskCompletionSource();
        await using var coordinator = new MeetingCallNamesCoordinator(
            reader,
            () => new MeetingMoment(Guid.NewGuid(), TimeSpan.Zero),
            () => false,
            (_, _, _) => Task.CompletedTask,
            pollInterval: TimeSpan.FromMilliseconds(5));

        coordinator.StartSession();
        await reader.ReadOut.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(100);
        await coordinator.StopSessionAsync();

        Assert.Equal(3, reader.Reads);
    }

    [Fact]
    public async Task TheNamesAreDeletedWithTheAudioAndNotWrittenAfterIt()
    {
        var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet);
        await _store.SaveRecordAsync(record);
        var log = new CallSpeakerLog(["Priya Raman"], [new(1_500, ["Priya Raman"])]);
        var file = Path.Combine(_store.GetMeetingDirectory(record.Id), MeetingStore.CallSpeakersFileName);

        await _store.SaveCallSpeakersAsync(record.Id, log);
        var kept = await _store.LoadCallSpeakersAsync(record.Id);
        await _store.DeleteAudioAsync(record.Id);
        var gone = !File.Exists(file);
        await _store.SaveCallSpeakersAsync(record.Id, log);
        var written = File.Exists(file);
        // As when another program held the file open while the audio was deleted: it is left, and not read.
        await File.WriteAllTextAsync(file, "{\"Names\":[\"Priya Raman\"],\"Sightings\":[],\"LagMs\":500,\"FormatVersion\":1}");
        var left = await _store.LoadCallSpeakersAsync(record.Id);

        Assert.Equal(["Priya Raman"], kept!.Names);
        Assert.Equal(500, kept.LagMs);
        Assert.Equal(1_500, Assert.Single(kept.Sightings).AtMs);
        Assert.True(gone);
        Assert.False(written);
        Assert.Null(left);
    }

    private static CallPageNode Box(params CallPageNode[] children) => new(string.Empty, string.Empty, CallPageRole.Other, children);

    private static CallPageNode Tile(params CallPageNode[] children) =>
        new("tile oZRSLe", string.Empty, CallPageRole.Other, children);

    private static CallPageNode Item(string label, params CallPageNode[] children) =>
        new(string.Empty, label, CallPageRole.MenuItem, children);

    private static CallPageNode Mark(string classes) => new(classes, string.Empty, CallPageRole.Other, []);

    private static CallPageNode Words(string text) => new(string.Empty, text, CallPageRole.Text, []);

    /// <summary>Gives the reads in order, then the last one again.</summary>
    private sealed class Reader(params CallPageRead[] reads) : ICallPageReader
    {
        private readonly TaskCompletionSource _readOut = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        /// <summary>What else happens while a read is out, given how many reads there have been.</summary>
        public Action<int>? OnRead { get; set; }

        /// <summary>Done once a read past the last one given has been asked for, or after the last one failed.</summary>
        public Task ReadOut => _readOut.Task;

        public Task<CallPageRead> ReadAsync(CancellationToken cancellationToken = default)
        {
            var at = Interlocked.Increment(ref _reads) - 1;
            var read = reads[Math.Min(at, reads.Length - 1)];
            OnRead?.Invoke(at + 1);
            if (at > reads.Length - 1 || (at == reads.Length - 1 && read.Status == CallPageStatus.Failed))
            {
                _readOut.TrySetResult();
            }

            return Task.FromResult(read);
        }

        public void Reset()
        {
        }
    }
}
