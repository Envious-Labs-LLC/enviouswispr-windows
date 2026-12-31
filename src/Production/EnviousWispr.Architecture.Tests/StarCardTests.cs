using EnviousWispr.Core.Presentation;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Shell;
using EnviousWispr.Storage.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The one-time GitHub star card: when it comes, that it comes once, and that an answer ends it. Ref: #845.</summary>
public sealed class StarCardTests
{
    private static readonly DateTimeOffset Noon = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SomeoneWhoWasAlreadySetUpIsAskedAfterTheTenthDictation()
    {
        var progress = new StarCardProgress(IsCurrentUser: true);
        for (var dictation = 1; dictation <= 10; dictation++)
        {
            var at = Noon.AddSeconds(dictation * 10);
            (progress, var mayShow) = StarCardRules.Count(progress, 4, at, at, TimeZoneInfo.Utc);
            Assert.Equal(dictation == 10, mayShow);
        }

        Assert.Equal(40, progress.Words);
    }

    [Fact]
    public void ANewPersonIsAskedOnTheFourthDayWithADictationAndAfterABreak()
    {
        // Ten dictations over three different days, with days between them that had none.
        var progress = new StarCardProgress(IsCurrentUser: false);
        foreach (var day in new[] { 0, 0, 0, 0, 2, 2, 2, 7, 7, 7 })
        {
            var at = Noon.AddDays(day);
            (progress, var early) = StarCardRules.Count(progress, 1, at, at, TimeZoneInfo.Utc);
            Assert.False(early);
        }

        Assert.Equal(3, progress.Days);

        var fourth = Noon.AddDays(9);
        var (onFourth, shows) = StarCardRules.Count(progress, 1, fourth, fourth, TimeZoneInfo.Utc);
        Assert.True(shows);
        Assert.Equal(4, onFourth.Days);

        // The next recording starts 4 minutes after the last one ended and runs long: no break yet.
        var soon = fourth.AddMinutes(4);
        var (afterRun, inARun) = StarCardRules.Count(onFourth, 1, soon, soon.AddMinutes(3), TimeZoneInfo.Utc);
        Assert.False(inARun);
        var later = soon.AddMinutes(3) + StarCardRules.Break;
        Assert.True(StarCardRules.Count(afterRun, 1, later, later, TimeZoneInfo.Utc).MayShow);
    }

    [Fact]
    public async Task ACardThePillRefusesIsNotUsedUpAndThenShowsOnce()
    {
        var world = new World();
        world.PillIsFree = false;
        await world.DictateAsync(10);

        Assert.Equal(StarCardPresenter.Tries, world.Asked);
        Assert.Null(world.Saved().Outcome);

        world.PillIsFree = true;
        await world.DictateAsync(1);
        await world.DictateAsync(1);

        Assert.Equal(1, world.Drawn);
        Assert.Equal(StarCardOutcome.Shown, world.Saved().Outcome);
        Assert.Equal(StarCardOutcome.Shown, world.SavedWhenDrawn);
    }

    [Fact]
    public async Task NoCardIsDrawnWhenShownCannotBeSaved()
    {
        var world = new World { SaveFails = true };

        await world.DictateAsync(10);

        Assert.Equal(0, world.Drawn);
        Assert.True(world.Asked > 0);
    }

    [Fact]
    public async Task ADictationWhoseWordsCannotBeCountedStillCounts()
    {
        var world = new World { CountWords = _ => throw new DllNotFoundException() };

        await world.DictateAsync(3);

        Assert.Equal(3, world.Saved().Progress.Dictations);
        Assert.Equal(0, world.Saved().Progress.Words);
    }

    [Fact]
    public async Task ACardWithNoWordsToShowIsNotOfferedOrUsedUp()
    {
        var world = new World { CountWords = _ => 0 };

        await world.DictateAsync(10);

        Assert.Equal(0, world.Asked);
        Assert.Null(world.Saved().Outcome);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task NoCardComesWhileAMeetingOrADictationRecords(bool meeting, bool dictation)
    {
        var world = new World { Meeting = meeting, Dictating = dictation };

        await world.DictateAsync(10);

        Assert.Equal(0, world.Drawn);
        Assert.Null(world.Saved().Outcome);
    }

    [Fact]
    public async Task ARecordingThatStartsBeforeTheCardLeavesItForTheNextDictation()
    {
        var world = new World { HoldWaits = true };
        await world.DictateAsync(10, settle: false);

        world.Presenter.RecordingStarted();
        await world.Presenter.Attempt;

        Assert.Equal(0, world.Asked);
        world.HoldWaits = false;
        await world.DictateAsync(1);
        Assert.Equal(1, world.Drawn);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task TheStarButtonOpensThePageOnlyWhenNothingIsBeingDictated(bool dictating, int opened)
    {
        var world = new World();
        await world.DictateAsync(10);
        world.Dictating = dictating;

        world.Presenter.Star();
        await world.Presenter.Opening;

        Assert.False(world.CardUp);
        Assert.Equal(
            Enumerable.Repeat(new Uri("https://github.com/Envious-Labs-LLC/enviouswispr-windows"), opened),
            world.Opened);
        Assert.Equal(StarCardOutcome.Star, world.Saved().Outcome);
    }

    [Fact]
    public async Task ARecordingThatStartsDuringTheThanksOpensNothing()
    {
        var world = new World();
        await world.DictateAsync(10);
        world.HoldWaits = true;

        world.Presenter.Star();
        world.Presenter.RecordingStarted();
        await world.Presenter.Opening;

        Assert.Empty(world.Opened);
        Assert.Equal(StarCardOutcome.Star, world.Saved().Outcome);
    }

    [Theory]
    [InlineData(StarCardOutcome.Shown)]
    [InlineData(StarCardOutcome.NoThanks)]
    public async Task AShownOrDeclinedCardNeverComesBackAfterARestart(StarCardOutcome outcome)
    {
        using var folder = new TemporaryDirectory();
        var first = new World(folder.Path);
        await first.DictateAsync(10);
        if (outcome == StarCardOutcome.NoThanks)
        {
            first.Presenter.NoThanks();
            Assert.False(first.CardUp);
        }

        var restarted = new World(folder.Path);
        await restarted.DictateAsync(30);

        Assert.Equal(0, restarted.Asked);
        Assert.Empty(first.Opened);
        Assert.Equal(outcome, restarted.Saved().Outcome);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"outcome\":\"later\",\"isCurrentUser\":true}")]
    [InlineData("{\"outcome\":null,\"dictations\":\"many\"}")]
    public void ASavedFileThisVersionCannotReadCountsAsAlreadyShown(string content)
    {
        using var folder = new TemporaryDirectory();
        var path = Path.Combine(folder.Path, JsonStarCardStore.FileName);
        File.WriteAllText(path, content);

        Assert.Equal(StarCardOutcome.Shown, new JsonStarCardStore(path).Read()?.Outcome);
    }

    [Fact]
    public void TheSavedCountsComeBackAndHoldNoText()
    {
        using var folder = new TemporaryDirectory();
        var path = Path.Combine(folder.Path, JsonStarCardStore.FileName);
        var store = new JsonStarCardStore(path);
        Assert.Null(store.Read());
        var record = new StarCardRecord(new StarCardProgress(true, 3, 41, 2, Noon));

        Assert.True(store.Write(record));

        Assert.Equal(record, store.Read());
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(124, null)]
    [InlineData(250, "That's about a page you didn't type.")]
    [InlineData(1000, "That's about 4 pages you didn't type.")]
    public void ThePagesLineSaysOnlyWhatTheWordsAddUpTo(long words, string? expected) =>
        Assert.Equal(expected, StarCardCopy.PagesLine(words));

    [Theory]
    [InlineData("Hello, world. It isn't 3.14!", 5)]
    [InlineData("  ", 0)]
    public void PunctuationAndSpacesAreNotWords(string text, int words) =>
        Assert.Equal(words, WindowsWordCount.Count(text));

    // Six characters and no space. How Windows groups the last pair can change with Windows; six never counts.
    [Fact]
    public void ALanguageWrittenWithoutSpacesIsCountedInWords() =>
        Assert.InRange(WindowsWordCount.Count("\u4ECA\u5929\u5929\u6C14\u5F88\u597D"), 3, 4);

    // The app around the card: a pill that is free or not, a real saved file and a clock the test moves.
    private sealed class World
    {
        private readonly JsonStarCardStore _store;
        private readonly Deterministic.ManualClock _clock = new();
        private readonly string _path;

        public World(string? folder = null)
        {
            var own = folder ?? Directory.CreateTempSubdirectory("EnviousWispr-star-card-").FullName;
            _path = Path.Combine(own, JsonStarCardStore.FileName);
            _store = new JsonStarCardStore(_path);
            Presenter = new StarCardPresenter(
                new Store(this),
                new StarCardHost(
                    IsSetupComplete: () => true,
                    IsMeetingRecording: () => Meeting,
                    IsDictationActive: () => Dictating,
                    CountWords: text => CountWords(text),
                    SavedWords: _ => Task.FromResult<long?>(null),
                    TryShow: TryShow,
                    IsCardUp: () => CardUp,
                    CloseCard: () =>
                    {
                        var was = CardUp;
                        CardUp = false;
                        return was;
                    },
                    AnimationsEnabled: () => true,
                    OpenPage: address =>
                    {
                        Opened.Add(address);
                        return Task.CompletedTask;
                    }),
                _clock,
                (_, token) => HoldWaits ? Task.Delay(Timeout.InfiniteTimeSpan, token) : Task.CompletedTask);
            Presenter.Begin(isSetupComplete: true);
        }

        public StarCardPresenter Presenter { get; }

        public Func<string, int> CountWords { get; init; } = _ => 3;

        public bool PillIsFree { get; set; } = true;

        public bool SaveFails { get; init; }

        public bool Meeting { get; init; }

        public bool Dictating { get; set; }

        public bool HoldWaits { get; set; }

        public bool CardUp { get; private set; }

        public int Asked { get; private set; }

        public int Drawn { get; private set; }

        public List<Uri> Opened { get; } = [];

        public StarCardOutcome? SavedWhenDrawn { get; private set; }

        public StarCardRecord Saved() => Assert.IsType<StarCardRecord>(new JsonStarCardStore(_path).Read());

        public async Task DictateAsync(int count, bool settle = true)
        {
            for (var index = 0; index < count; index++)
            {
                Presenter.DictationCompleted("three short words");
                if (settle)
                {
                    await Presenter.Attempt;
                }
            }
        }

        private bool TryShow(long words, Func<bool> spend)
        {
            Asked++;
            if (!PillIsFree || !spend())
            {
                return false;
            }

            SavedWhenDrawn = Saved().Outcome;
            Drawn++;
            CardUp = true;
            return true;
        }

        private sealed class Store(World world) : IStarCardStore
        {
            public StarCardRecord? Read() => world._store.Read();

            // Only the outcome is refused: the counts still save, as when the disk fills later.
            public bool Write(StarCardRecord record) =>
                !(world.SaveFails && record.Outcome is not null) && world._store.Write(record);
        }
    }
}
