using EnviousWispr.Core.Speakers;
using EnviousWispr.Presentation.TranscribeFile;

namespace EnviousWispr.Architecture.Tests;

/// <summary>When this fails, the Working page's bar shows the wrong person, or stripes where nobody talks. Ref: #924.</summary>
public sealed class FileTimelineTests
{
    private static readonly TimeSpan TwoMinutes = TimeSpan.FromSeconds(120);

    // One part is one second.
    [Fact]
    public void EachPartIsWhoeverTalksLongestAndAPauseBelongsToTheTurnBeforeIt()
    {
        var colours = FileTimeline.Colours(
            [Turn(2, 3_000, 10_400), Turn(1, 10_400, 20_000), Turn(SpeakerTurn.Both, 20_000, 30_000), Turn(3, 60_000, 500_000)],
            TwoMinutes);

        Assert.Equal(120, colours.Count);
        Assert.Equal([1, 1, 1], [colours[0], colours[3], colours[9]]);
        Assert.Equal([0, 0, 0], [colours[10], colours[25], colours[59]]);
        Assert.Equal([2, 2], [colours[60], colours[119]]);
        Assert.Equal([1, 0, 2], FileTimeline.TurnOrder(colours));
    }

    [Fact]
    public void WithoutTurnsOrALengthNobodyIsShown()
    {
        Assert.Empty(FileTimeline.Colours(null, TwoMinutes));
        Assert.Empty(FileTimeline.Colours([Turn(1, 0, 1_000)], null));
        Assert.Empty(FileTimeline.Colours([Turn(1, 0, 1_000)], TimeSpan.Zero));
        Assert.Empty(FileTimeline.Colours([Turn(SpeakerTurn.Both, 0, 1_000)], TwoMinutes));
        Assert.Empty(FileTimeline.TurnOrder([]));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0.0083, 0)]
    [InlineData(0.1, 12)]
    [InlineData(1, 120)]
    [InlineData(2, 120)]
    public void OnlyAWholePartCounts(double fraction, int parts) => Assert.Equal(parts, FileTimeline.WholeParts(fraction));

    private static SpeakerTurn Turn(int voice, long start, long end) => new(voice, 0, 1, start, end, "x");
}
