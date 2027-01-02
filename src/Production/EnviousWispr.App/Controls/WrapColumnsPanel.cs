using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace EnviousWispr.App.Controls;

/// <summary>Equal columns, as many as fit at their least width, and equal heights along a row.</summary>
public sealed class WrapColumnsPanel : Panel
{
    public double MinColumnWidth { get; set; } = 150;

    public double Spacing { get; set; } = 10;

    protected override Size MeasureOverride(Size availableSize)
    {
        var shown = Shown();
        if (shown.Length == 0)
        {
            return default;
        }

        var width = double.IsInfinity(availableSize.Width)
            ? (shown.Length * (MinColumnWidth + Spacing)) - Spacing
            : availableSize.Width;
        var (columns, columnWidth) = Columns(width, shown.Length);
        foreach (var child in shown)
        {
            child.Measure(new Size(columnWidth, double.PositiveInfinity));
        }

        return new Size(width, RowHeights(shown, columns).Sum() + (Spacing * ((shown.Length - 1) / columns)));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var shown = Shown();
        if (shown.Length == 0)
        {
            return finalSize;
        }

        var (columns, columnWidth) = Columns(finalSize.Width, shown.Length);
        var heights = RowHeights(shown, columns);
        var y = 0.0;
        for (var i = 0; i < shown.Length; i++)
        {
            var row = i / columns;
            if (i > 0 && i % columns == 0)
            {
                y += heights[row - 1] + Spacing;
            }

            shown[i].Arrange(new Rect((i % columns) * (columnWidth + Spacing), y, columnWidth, heights[row]));
        }

        return finalSize;
    }

    private (int Columns, double Width) Columns(double width, int children)
    {
        var columns = Math.Clamp((int)((width + Spacing) / (MinColumnWidth + Spacing)), 1, children);
        return (columns, Math.Max(0, (width - (Spacing * (columns - 1))) / columns));
    }

    private UIElement[] Shown() => Children.Where(child => child.Visibility == Visibility.Visible).ToArray();

    private static double[] RowHeights(UIElement[] shown, int columns) =>
        shown.Chunk(columns).Select(row => row.Max(child => child.DesiredSize.Height)).ToArray();
}
