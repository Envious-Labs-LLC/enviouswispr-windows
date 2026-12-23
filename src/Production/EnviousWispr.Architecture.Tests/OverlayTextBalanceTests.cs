using EnviousWispr.Core.Presentation;

namespace EnviousWispr.Architecture.Tests;

public sealed class OverlayTextBalanceTests
{
    // Words of known widths, wrapped greedily the way a TextBlock wraps them.
    private static int Lines(int[] words, int width)
    {
        var lines = 1;
        var used = 0;
        foreach (var word in words)
        {
            var needed = used == 0 ? word : used + 4 + word;
            if (needed <= width)
            {
                used = needed;
                continue;
            }

            lines++;
            used = word;
        }

        return lines;
    }

    [Fact]
    public void ALineEndingInOneWordIsEvenedOutWithoutAddingALine()
    {
        int[] words = [50, 50, 50, 50, 50, 50, 50];
        const int Maximum = 340;
        Assert.Equal(2, Lines(words, Maximum));

        var width = OverlayTextBalance.NarrowestWidth(100, Maximum, w => Lines(words, w) <= 2);

        // Four words then three: any narrower and a third line appears.
        Assert.Equal(212, width);
        Assert.Equal(2, Lines(words, width));
        Assert.Equal(3, Lines(words, width - 1));
    }

    [Fact]
    public void TextThatCannotBeNarrowedKeepsTheMaximum() =>
        Assert.Equal(300, OverlayTextBalance.NarrowestWidth(100, 300, w => w >= 300));

    [Fact]
    public void TheWidthNeverGoesBelowTheMinimum() =>
        Assert.Equal(150, OverlayTextBalance.NarrowestWidth(150, 300, _ => true));

    [Fact]
    public void AMaximumUnderTheMinimumIsReturnedAsItIs() =>
        Assert.Equal(90, OverlayTextBalance.NarrowestWidth(150, 90, _ => true));
}
