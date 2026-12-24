namespace EnviousWispr.Presentation;

/// <summary>Computes responsive row-wrapping and label-proportional widths for top tab strips.</summary>
public static class TabStripLayoutCalculator
{
    public const double WrapWidthThreshold = 680d;
    public const int MinimumTabsToWrap = 4;
    private const double MinimumStarWeight = 10d;
    private const double FixedChromeWeight = 6d;

    public static bool ShouldWrapTwoRows(double availableWidth, int tabCount) =>
        availableWidth > 0d && availableWidth < WrapWidthThreshold && tabCount >= MinimumTabsToWrap;

    /// <summary>
    /// Tabs per row for a wrapped strip: two rows' worth, or fewer when a label would not fit its share, which
    /// gives the strip a further row instead of a cut word.
    /// </summary>
    public static int ColumnsWhenWrapped(double availableWidth, IReadOnlyList<double> tabWidths)
    {
        ArgumentNullException.ThrowIfNull(tabWidths);
        var columns = (tabWidths.Count + 1) / 2;
        if (tabWidths.Count == 0 || availableWidth <= 0d)
        {
            return columns;
        }

        var widest = tabWidths.Max();
        while (columns > 1 && widest > availableWidth / columns)
        {
            columns--;
        }

        return columns;
    }

    public static double[] ComputeSingleRowStarWeights(IReadOnlyList<string?> labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var weights = new double[labels.Count];
        for (var i = 0; i < labels.Count; i++)
        {
            var trimmedLength = labels[i]?.Trim().Length ?? 0;
            weights[i] = Math.Max(MinimumStarWeight, trimmedLength + FixedChromeWeight);
        }

        return weights;
    }
}
