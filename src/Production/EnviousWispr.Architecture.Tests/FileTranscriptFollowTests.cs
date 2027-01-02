using EnviousWispr.Presentation.TranscribeFile;

namespace EnviousWispr.Architecture.Tests;

public sealed class FileTranscriptFollowTests
{
    // Spoken from 2 to 4, 6 to 8 and 10 to 12 seconds. The line between them has no known time.
    private static readonly FileTranscriptLine[] Lines =
    [
        Line(2000, 4000),
        Line(null, null),
        Line(6000, 8000),
        Line(10000, 12000),
    ];

    [Theory]
    [InlineData(0.5, -1)]
    [InlineData(2, 0)]
    [InlineData(5, 0)]
    [InlineData(6.1, 2)]
    [InlineData(30, 3)]
    public void TheLastLineThatStartedIsTheOneBeingPlayed(double seconds, int expected)
    {
        var follow = new FileTranscriptFollow();

        var move = follow.Update(Lines, At(seconds));

        Assert.Equal(new FileTranscriptMove(-1, expected, expected >= 0), move);
        Assert.Equal(expected, follow.Active);
    }

    [Fact]
    public void ATickInsideALineMovesNothing()
    {
        var follow = new FileTranscriptFollow();
        follow.Update(Lines, At(2));

        Assert.Equal(new FileTranscriptMove(0, 0, false), follow.Update(Lines, At(3)));
        Assert.Equal(new FileTranscriptMove(0, 2, true), follow.Update(Lines, At(6)));
    }

    [Fact]
    public void ScrollingByHandStopsTheFollowingUntilThePersonReturns()
    {
        var follow = new FileTranscriptFollow();
        follow.Update(Lines, At(2));
        follow.ScrolledByHand();

        Assert.True(follow.OffersReturn);
        Assert.Equal(new FileTranscriptMove(0, 2, false), follow.Update(Lines, At(6)));

        Assert.Equal(2, follow.Return());
        Assert.False(follow.OffersReturn);
        Assert.True(follow.Update(Lines, At(10)).Scroll);
    }

    [Fact]
    public void PlayingAnewFollowsAgain()
    {
        var follow = new FileTranscriptFollow();
        follow.Update(Lines, At(2));
        follow.ScrolledByHand();
        follow.Update(Lines, At(3, playing: false));
        Assert.False(follow.OffersReturn);

        Assert.Equal(new FileTranscriptMove(0, 0, true), follow.Update(Lines, At(3)));
        Assert.False(follow.OffersReturn);
    }

    [Fact]
    public void AScrollBeforePlayDoesNotStopTheFollowing()
    {
        var follow = new FileTranscriptFollow();
        Assert.Equal(new FileTranscriptMove(-1, -1, false), follow.Update(Lines, At(0, playing: false)));
        follow.ScrolledByHand();

        Assert.True(follow.Update(Lines, At(2)).Scroll);
        Assert.False(follow.OffersReturn);
    }

    private static FileTranscriptLine Line(long? start, long? end) => new(null, null, null, start, end, "Words.");

    private static FilePlayerSnapshot At(double seconds, bool playing = true) =>
        FilePlayerSnapshot.Closed with { IsReady = true, CanSeek = true, IsPlaying = playing, Position = TimeSpan.FromSeconds(seconds) };
}
