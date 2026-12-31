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
    public async Task SightingsCarryTheMeetingsOwnTimeAndNoneIsTakenWhileADictationRuns()
    {
        var meetingId = Guid.NewGuid();
        var talking = new CallPageRead(CallPageStatus.Read, [new("Priya Raman", true), new("Sam Okafor", false)]);
        // Before anybody is seen talking, what looks like a tile may be a menu of a page with no call in it.
        var quiet = new CallPageRead(CallPageStatus.Read, [new("Calendar", false)]);
        var reader = new Reader(quiet, talking, talking, talking);
        var looks = 0;
        CallSpeakerLog? saved = null;
        await using var coordinator = new MeetingCallNamesCoordinator(
            reader,
            () => new MeetingMoment(meetingId, TimeSpan.FromSeconds(++looks)),
            // A dictation runs through the second look.
            () => looks == 2,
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
        Assert.Equal(["Priya Raman", "Sam Okafor"], saved.Names);
        Assert.Equal([3_000L, 4_000, 5_000], saved.Sightings.Take(3).Select(sighting => sighting.AtMs));
        Assert.All(saved.Sightings, sighting => Assert.Equal(["Priya Raman"], sighting.Talking));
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

        Assert.Equal(["Priya Raman"], kept!.Names);
        Assert.Equal(500, kept.LagMs);
        Assert.Equal(1_500, Assert.Single(kept.Sightings).AtMs);
        Assert.True(gone);
        Assert.False(File.Exists(file));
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

        /// <summary>Done once a read past the last one given has been asked for, or after the last one failed.</summary>
        public Task ReadOut => _readOut.Task;

        public Task<CallPageRead> ReadAsync(CancellationToken cancellationToken = default)
        {
            var at = Interlocked.Increment(ref _reads) - 1;
            var read = reads[Math.Min(at, reads.Length - 1)];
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
