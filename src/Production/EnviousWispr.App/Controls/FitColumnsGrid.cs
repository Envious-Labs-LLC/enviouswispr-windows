using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace EnviousWispr.App.Controls;

/// <summary>
/// One row of equal columns that gives up being equal before it cuts a label: when the widest child does not fit
/// an equal share, each column takes a share in proportion to what its child needs. A child that is a border
/// around a stack (a badge and its words) puts the badge above the words when the row cannot hold them all side
/// by side.
/// </summary>
public sealed class FitColumnsGrid : Grid
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var count = ColumnDefinitions.Count;
        if (count > 0 && !double.IsInfinity(availableSize.Width))
        {
            var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
            var needed = new double[count];
            var sideBySide = new double[count];
            foreach (var child in Children.OfType<FrameworkElement>())
            {
                child.Measure(unbounded);
                var column = Math.Min(GetColumn(child), count - 1);
                sideBySide[column] = Math.Max(sideBySide[column], SideBySideWidth(child));
            }

            var room = availableSize.Width - (ColumnSpacing * (count - 1));
            // Decided from the widths side by side, so the answer is the same whichever way the stacks stand now.
            var orientation = sideBySide.Sum() > room ? Orientation.Vertical : Orientation.Horizontal;
            foreach (var child in Children.OfType<FrameworkElement>())
            {
                if (child is Border { Child: StackPanel stack } && stack.Orientation != orientation)
                {
                    stack.Orientation = orientation;
                    child.Measure(unbounded);
                }

                var column = Math.Min(GetColumn(child), count - 1);
                needed[column] = Math.Max(needed[column], child.DesiredSize.Width);
            }

            var equalShare = room / count;
            var equal = needed.Max() <= equalShare;
            for (var i = 0; i < count; i++)
            {
                var width = new GridLength(equal ? 1 : Math.Max(1, needed[i]), GridUnitType.Star);
                if (ColumnDefinitions[i].Width != width)
                {
                    ColumnDefinitions[i].Width = width;
                }
            }
        }

        return base.MeasureOverride(availableSize);
    }

    private static double SideBySideWidth(FrameworkElement child) =>
        child is Border { Child: StackPanel stack } border
            ? border.Padding.Left + border.Padding.Right
                + stack.Children.Sum(item => item.DesiredSize.Width)
                + (stack.Spacing * Math.Max(0, stack.Children.Count - 1))
            : child.DesiredSize.Width;
}
