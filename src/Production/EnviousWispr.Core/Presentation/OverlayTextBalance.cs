namespace EnviousWispr.Core.Presentation;

/// <summary>
/// Chooses the width of wrapped pill text, so a second line is not left holding one word.
/// </summary>
public static class OverlayTextBalance
{
    /// <summary>
    /// The narrowest width from <paramref name="minimum"/> to <paramref name="maximum"/> at which the text
    /// still takes no more lines than it does at <paramref name="maximum"/>.
    /// </summary>
    /// <param name="keepsLineCount">
    /// Whether the text, wrapped at this width, is no taller than at the maximum. True for every width above
    /// one for which it is true, which is what lets the answer be found by halving.
    /// </param>
    public static int NarrowestWidth(int minimum, int maximum, Func<int, bool> keepsLineCount)
    {
        ArgumentNullException.ThrowIfNull(keepsLineCount);
        var low = Math.Min(minimum, maximum);
        var high = maximum;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (keepsLineCount(middle))
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        return high;
    }
}
