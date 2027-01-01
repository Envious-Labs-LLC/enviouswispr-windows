using EnviousWispr.Presentation.TranscribeFile;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The file player's decisions, without Windows media (#924).</summary>
public sealed class FilePlayerRulesTests
{
    private static readonly TimeSpan Length = At(60);

    [Fact]
    public void AnAnswerOfAFileThatWasClosedChangesNothing()
    {
        var rules = new FilePlayerRules();
        var generation = rules.Open(TimeSpan.Zero);
        rules.AskToStart();
        rules.Play();
        rules.Close();

        Assert.False(rules.Accepts(generation));
        Assert.Equal(FilePlayerOrder.None, rules.Opened(generation, Length, canSeek: true, hasVideo: true));
        rules.Failed(generation);

        Assert.Equal(FilePlayerSnapshot.Closed, rules.Snapshot);
    }

    [Fact]
    public void AnAnswerOfAFileThatWasReplacedChangesNothing()
    {
        var rules = new FilePlayerRules();
        var first = rules.Open(TimeSpan.Zero);
        var second = rules.Open(At(5));

        rules.Opened(first, Length, canSeek: true, hasVideo: false);
        Assert.False(rules.Snapshot.IsReady);

        // The place asked for is where the new file stands, without sound.
        Assert.Equal(new FilePlayerOrder(At(5), null), rules.Opened(second, Length, canSeek: true, hasVideo: false));
        Assert.True(rules.Snapshot is { IsReady: true, CanSeek: true, IsPlaying: false });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PauseDuringOpeningTakesTheStartBack(bool paused)
    {
        var rules = new FilePlayerRules();
        var generation = rules.Open(TimeSpan.Zero);
        rules.AskToStart();
        rules.Play();
        Assert.True(rules.Snapshot is { IsPlaying: true, CanSeek: false });
        if (paused)
        {
            rules.Pause();
        }

        var order = rules.Opened(generation, Length, canSeek: true, hasVideo: false);

        Assert.Equal(paused ? null : true, order.Run);
        Assert.Equal(!paused, rules.Snapshot.IsPlaying);
    }

    // A recording that begins answers the question with Pause or Close, before the sound has started.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStartStoppedWhileTheOthersAreToldStaysStopped(bool closed)
    {
        var (rules, _) = Opened();
        Assert.True(rules.AskToStart());
        if (closed)
        {
            rules.Close();
        }
        else
        {
            rules.Pause();
        }

        Assert.Equal(FilePlayerOrder.None, rules.Play());
        Assert.False(rules.Snapshot.IsPlaying);
    }

    [Fact]
    public void OnlyTheChosenPartsPlayAndTheGapIsJumped()
    {
        var (rules, generation) = Opened();
        rules.AskToStart();
        // The middle part follows the first without a gap; the last runs past the end of the file.
        Assert.Equal(
            new FilePlayerOrder(At(10), true),
            rules.PlayOnly([(At(10), At(12)), (At(12), At(14)), (At(50), At(70))]));

        // Still the place before the seek.
        Assert.Equal(FilePlayerOrder.None, rules.Progress(generation, At(40)));
        Assert.Equal(At(10), rules.Snapshot.Position);

        rules.SeekCompleted(generation);
        Assert.Equal(FilePlayerOrder.None, rules.Progress(generation, At(12.02)));
        Assert.Equal(new FilePlayerOrder(At(50), null), rules.Progress(generation, At(14.02)));
        Assert.True(rules.Snapshot.IsPlaying);

        // The place reported during the jump lies behind the end of no part.
        Assert.Equal(FilePlayerOrder.None, rules.Progress(generation, At(14.05)));
        rules.SeekCompleted(generation);
        Assert.Equal(new FilePlayerOrder(null, false), rules.Ended(generation, rules.Moves));
        Assert.True(rules.Snapshot is { IsPlaying: false, HasEnded: true });
    }

    // Windows never reports the arrival for some formats. Without a limit the time on the screen would stand still.
    [Fact]
    public void AMoveThatLandsElsewhereIsFollowedAfterAMoment()
    {
        var (rules, generation) = Opened();
        rules.AskToStart();
        rules.Play();
        rules.Seek(At(30));

        for (var report = 0; report < 21; report++)
        {
            rules.Progress(generation, At(33));
        }

        Assert.Equal(At(33), rules.Snapshot.Position);
    }

    [Fact]
    public void AfterTheLastPartItStandsStillAndPlayGoesOnFromThere()
    {
        var (rules, generation) = Opened();
        rules.AskToStart();
        rules.PlayOnly([(At(10), At(12))]);
        rules.SeekCompleted(generation);

        Assert.Equal(new FilePlayerOrder(null, false), rules.Progress(generation, At(12)));
        Assert.True(rules.Snapshot is { IsPlaying: false, HasEnded: false });

        rules.AskToStart();
        Assert.Equal(new FilePlayerOrder(null, true), rules.Play());
        Assert.Equal(FilePlayerOrder.None, rules.Progress(generation, At(30)));
    }

    [Fact]
    public void PartsChosenDuringOpeningStartWhenItIsOpen()
    {
        var rules = new FilePlayerRules();
        var generation = rules.Open(TimeSpan.Zero);
        rules.AskToStart();
        rules.PlayOnly([(At(20), At(22))]);

        Assert.Equal(new FilePlayerOrder(At(20), true), rules.Opened(generation, Length, canSeek: true, hasVideo: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlayAfterTheEndStartsOver(bool byMoving)
    {
        var (rules, generation) = Opened();
        rules.AskToStart();
        rules.Play();

        var atEnd = byMoving ? rules.Skip(At(500)) : rules.Ended(generation, rules.Moves);

        Assert.Equal(false, atEnd.Run);
        Assert.True(rules.Snapshot is { HasEnded: true, IsPlaying: false });
        Assert.Equal(Length, rules.Snapshot.Position);

        rules.AskToStart();
        Assert.Equal(new FilePlayerOrder(TimeSpan.Zero, true), rules.Play());
        Assert.False(rules.Snapshot.HasEnded);
    }

    [Fact]
    public void AMoveAwayFromTheEndPlaysFromThereAndAnEndOnItsWayIsDropped()
    {
        var (rules, generation) = Opened();
        rules.AskToStart();
        rules.Play();
        var movesAtTheEnd = rules.Moves;

        Assert.Equal(new FilePlayerOrder(At(20), null), rules.Seek(At(20)));
        Assert.Equal(FilePlayerOrder.None, rules.Ended(generation, movesAtTheEnd));
        Assert.True(rules.Snapshot is { IsPlaying: true, HasEnded: false });

        rules.Ended(generation, rules.Moves);
        rules.Seek(At(30));
        Assert.True(rules.Snapshot is { IsPlaying: false, HasEnded: false });
        rules.AskToStart();
        Assert.Equal(new FilePlayerOrder(null, true), rules.Play());
    }

    [Fact]
    public void AMoveStaysInsideTheFileAndAFileThatCannotBeMovedStaysPut()
    {
        var (rules, _) = Opened();
        rules.Seek(At(10));
        Assert.Equal(TimeSpan.Zero, rules.Skip(-FilePlayerRules.SkipStep).SeekTo);

        var generation = rules.Open(At(10));
        rules.Opened(generation, Length, canSeek: false, hasVideo: false);
        Assert.Equal(FilePlayerOrder.None, rules.Seek(At(20)));
        Assert.Equal(TimeSpan.Zero, rules.Snapshot.Position);
    }

    [Fact]
    public void TheSpeedIsKeptAcrossPauseMoveAndTheNextFile()
    {
        var (rules, _) = Opened();
        rules.SetSpeed(1.5);
        rules.AskToStart();
        rules.Play();
        rules.Pause();
        rules.Seek(At(10));
        rules.Close();
        rules.Opened(rules.Open(TimeSpan.Zero), Length, canSeek: true, hasVideo: false);

        Assert.Equal(1.5, rules.Snapshot.Speed);

        rules.SetSpeed(9);
        Assert.Equal(2, rules.Speed);
        rules.SetSpeed(double.NaN);
        Assert.Equal(2, rules.Speed);
    }

    [Fact]
    public void AFileThatCannotBePlayedSaysSoUntilTheNextOne()
    {
        var (rules, generation) = Opened();
        rules.AskToStart();
        rules.Play();

        rules.Failed(generation);

        Assert.True(rules.Snapshot is { IsReady: false, IsPlaying: false, Problem: not null });
        Assert.Equal(Length, rules.Snapshot.Duration);
        Assert.False(rules.AskToStart());

        rules.Open(TimeSpan.Zero);
        Assert.Null(rules.Snapshot.Problem);
    }

    [Theory]
    [InlineData("en", "1.25×")]
    [InlineData("de", "1,25×")]
    public void ASpeedIsWrittenAsTheLanguageWritesIt(string language, string expected) =>
        Assert.Equal(expected, FilePlayerRules.SpeedText(1.25, language));

    // A bar in the wrong place sends a click to the wrong place.
    [Theory]
    [InlineData(1)]
    [InlineData(4_096)]
    public void TheLoudHalfOfARecordingIsDrawnInItsOwnHalf(int seconds)
    {
        var shape = new SoundShape();
        var quiet = new float[1_600];
        var loud = Enumerable.Repeat(0.5f, 1_600).ToArray();
        for (var piece = 0; piece < seconds * 10; piece++)
        {
            shape.Add(piece < seconds * 5 ? quiet : loud);
        }

        var levels = shape.Levels();
        Assert.NotNull(levels);
        Assert.InRange(levels.Count, 1, 1_024);
        Assert.Equal([0f, 0f, 1f, 1f], SoundShape.Fit(levels, 4));
    }

    [Fact]
    public void ARecordingWithoutSoundToReadHasNoShape() => Assert.Null(new SoundShape().Levels());

    private static (FilePlayerRules Rules, long Generation) Opened()
    {
        var rules = new FilePlayerRules();
        var generation = rules.Open(TimeSpan.Zero);
        rules.Opened(generation, Length, canSeek: true, hasVideo: false);
        return (rules, generation);
    }

    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);
}
