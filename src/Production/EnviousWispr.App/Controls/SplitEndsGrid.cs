using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace EnviousWispr.App.Controls;

/// <summary>
/// Two groups at opposite ends of one line (columns star, Auto). When the line cannot hold both at their own
/// widths, the second group takes the next line, still at the right edge, and the first gets the whole width.
/// </summary>
public sealed class SplitEndsGrid : Grid
{
    private bool _split;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 2
            && Children[0] is FrameworkElement first
            && Children[1] is FrameworkElement second
            && !double.IsInfinity(availableSize.Width))
        {
            var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
            first.Measure(unbounded);
            second.Measure(unbounded);
            // A collapsed group takes no room and needs no gap, so one group alone never splits.
            var split = first.Visibility == Visibility.Visible
                && second.Visibility == Visibility.Visible
                && first.DesiredSize.Width + ColumnSpacing + second.DesiredSize.Width > availableSize.Width;
            if (split != _split)
            {
                Arrange(first, second, split);
            }
        }

        return base.MeasureOverride(availableSize);
    }

    private void Arrange(FrameworkElement first, FrameworkElement second, bool split)
    {
        _split = split;
        if (split)
        {
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowSpacing = ColumnSpacing;
        }
        else
        {
            RowDefinitions.Clear();
        }

        SetColumnSpan(first, split ? 2 : 1);
        SetRow(second, split ? 1 : 0);
        SetColumn(second, split ? 0 : 1);
        SetColumnSpan(second, split ? 2 : 1);
        second.HorizontalAlignment = split ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
    }
}
