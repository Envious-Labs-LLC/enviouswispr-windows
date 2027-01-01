using EnviousWispr.Presentation.TranscribeFile;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The three moving pictures of "What you get back" (#924): the still, the loop start and one middle moment.</summary>
public sealed class FileFeatureMotionTests
{
    [Fact]
    public void TheWordsCardShowsTheCleanSentenceStillAndStartsEmpty()
    {
        var still = FilePolishMoment.At(null);
        Assert.Equal((1.0, 1.0, 1.0, 1.0), (still.FirstStrike, still.Arrow, still.FirstCleanOpacity, still.SecondCleanOpacity));

        var start = FilePolishMoment.At(0);
        Assert.Equal((0.0, 4.0, 0.0, 0.0), (start.FillerOpacity, start.FillerDrop, start.FirstStrike, start.Arrow));
        Assert.Equal((0.1, 0.1, 0.15), (start.FirstCleanOpacity, start.SecondCleanOpacity, start.Glow));

        var middle = FilePolishMoment.At(4);
        Assert.Equal((0.46, 1.0, 1.0, 1.0), (middle.FillerOpacity, middle.FirstStrike, middle.SecondStrike, middle.Arrow));
        Assert.Equal(0.258, middle.FirstCleanOpacity, 3);
        Assert.Equal(0.1, middle.SecondCleanOpacity, 3);
        Assert.Equal(0.9, middle.LightOpacity, 3);
    }

    [Fact]
    public void TheSpeakersCardShowsEveryLabelStillAndFollowsThePlayingLine()
    {
        Assert.Equal(new FileSpeakerBar(1, 1), FileSpeakersMotion.Bar(0, null));
        Assert.Equal((1.0, 1.0, 1.0), (FileSpeakersMotion.TurnLit(0, null), FileSpeakersMotion.TurnLit(1, null), FileSpeakersMotion.TurnLit(2, null)));
        Assert.Equal(0, FileSpeakersMotion.PlayheadOpacity(null));

        Assert.Equal(new FileSpeakerBar(0.42, 0.6), FileSpeakersMotion.Bar(0, 0));
        Assert.Equal((0.0, 0.0, 0.0), (FileSpeakersMotion.NameLit(0, 0), FileSpeakersMotion.NameLit(1, 0), FileSpeakersMotion.TurnLit(0, 0)));

        // Half way through the loop the second person is speaking and the third turn has not been reached.
        Assert.Equal((0.0, 1.0), (FileSpeakersMotion.NameLit(0, 4.5), FileSpeakersMotion.NameLit(1, 4.5)));
        Assert.Equal((1.0, 1.0, 0.0), (FileSpeakersMotion.TurnLit(0, 4.5), FileSpeakersMotion.TurnLit(1, 4.5), FileSpeakersMotion.TurnLit(2, 4.5)));
        Assert.Equal(46.0 / 86, FileSpeakersMotion.Playhead(4.5), 6);
    }

    [Fact]
    public void TheSubtitleCardShowsOneSubtitleStillAndBuildsItInTime()
    {
        var still = FileSubtitleMoment.At(null);
        Assert.Equal((0.4, 1.0, 0.0), (still.Played, still.FirstCaption, still.SecondCaption));

        var start = FileSubtitleMoment.At(0);
        Assert.Equal((0.0, 0.0, 0.0, 0.0, 0.6), (start.Played, start.PlayedOpacity, start.FirstCaption, start.FirstCaptionStart, start.Glow));

        var middle = FileSubtitleMoment.At(2);
        Assert.Equal(20.0 / 96, middle.Played, 6);
        Assert.Equal((1.0, 0.0, 1.0, 1.0), (middle.FirstCaption, middle.SecondCaption, middle.FirstCaptionStart, middle.FirstCaptionEnd));
        Assert.Equal(0, middle.FirstFlight.Opacity);
    }
}
