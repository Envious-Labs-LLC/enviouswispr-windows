using EnviousWispr.Presentation;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace EnviousWispr.App.Controls;

/// <summary>
/// One line of the Your Words table: Word, Category, "Fixes when you say", then the Edit column, in that order.
/// The heading and the rows are both this panel, so their columns line up in every language and at every width.
/// </summary>
public sealed class WordTableLine : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var action = Children[^1];
        action.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var widths = WordTableColumns.TextWidths(availableSize.Width, action.DesiredSize.Width);
        var height = action.DesiredSize.Height;
        for (var i = 0; i < widths.Length; i++)
        {
            Children[i].Measure(new Size(widths[i], widths[i] > 0 ? double.PositiveInfinity : 0));
            height = Math.Max(height, Children[i].DesiredSize.Height);
        }

        return new Size(availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var action = Children[^1];
        var actionWidth = action.DesiredSize.Width;
        var widths = WordTableColumns.TextWidths(finalSize.Width, actionWidth);
        var x = 0.0;
        for (var i = 0; i < widths.Length; i++)
        {
            Children[i].Arrange(new Rect(x, 0, widths[i], widths[i] > 0 ? finalSize.Height : 0));
            x += widths[i] > 0 ? widths[i] + WordTableColumns.Spacing : 0;
        }

        action.Arrange(new Rect(Math.Max(0, finalSize.Width - actionWidth), 0, actionWidth, finalSize.Height));
        return finalSize;
    }
}
