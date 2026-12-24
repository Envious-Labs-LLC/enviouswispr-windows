using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace EnviousWispr.App.Controls;

/// <summary>
/// One row of equal columns that gives up being equal before it cuts a label: when the widest child does not fit
/// an equal share, each column takes a share in proportion to what its child needs.
/// </summary>
public sealed class FitColumnsGrid : Grid
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var count = ColumnDefinitions.Count;
        if (count > 0 && !double.IsInfinity(availableSize.Width))
        {
            var needed = new double[count];
            foreach (var child in Children.OfType<FrameworkElement>())
            {
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var column = Math.Min(GetColumn(child), count - 1);
                needed[column] = Math.Max(needed[column], child.DesiredSize.Width);
            }

            var equalShare = (availableSize.Width - (ColumnSpacing * (count - 1))) / count;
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
}
