using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace EnviousWispr.App.Controls;

/// <summary>
/// Flow-wrapping horizontal panel for chips and tags inside variable-width cards.
/// </summary>
public sealed class WrapPanel : Panel
{
    // Sizes come back from layout as single floats, so a row that fits exactly reads a fraction too wide.
    private const double Slack = 0.5;

    public static readonly DependencyProperty HorizontalSpacingProperty = DependencyProperty.Register(
        nameof(HorizontalSpacing),
        typeof(double),
        typeof(WrapPanel),
        new PropertyMetadata(6.0, OnSpacingChanged));

    public static readonly DependencyProperty VerticalSpacingProperty = DependencyProperty.Register(
        nameof(VerticalSpacing),
        typeof(double),
        typeof(WrapPanel),
        new PropertyMetadata(6.0, OnSpacingChanged));

    /// <summary>Centres each line in the panel, and each item in its line.</summary>
    public bool CentersLines { get; set; }

    /// <summary>Centres each item in the height of its line; the lines still start at the left.</summary>
    public bool CentersItems { get; set; }

    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    private static void OnSpacingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WrapPanel panel)
        {
            panel.InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : Math.Max(0, availableSize.Width);
        var hSpacing = Math.Max(0, HorizontalSpacing);
        var vSpacing = Math.Max(0, VerticalSpacing);

        var lineWidth = 0.0;
        var lineHeight = 0.0;
        var totalWidth = 0.0;
        var totalHeight = 0.0;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            // Measure unconstrained first so shrink-to-fit children (including Grids with a star text column)
            // take their compact natural width and wrap side by side; only cap children wider than the row.
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (child.DesiredSize.Width > maxWidth && !double.IsInfinity(maxWidth))
            {
                child.Measure(new Size(maxWidth, double.PositiveInfinity));
            }

            var desired = child.DesiredSize;

            var neededWidth = lineWidth > 0 ? lineWidth + hSpacing + desired.Width : desired.Width;
            if (lineWidth > 0 && neededWidth > maxWidth + Slack)
            {
                totalWidth = Math.Max(totalWidth, lineWidth);
                totalHeight += lineHeight + vSpacing;
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                lineWidth = neededWidth;
                lineHeight = Math.Max(lineHeight, desired.Height);
            }
        }

        totalWidth = Math.Max(totalWidth, lineWidth);
        totalHeight += lineHeight;
        return new Size(
            double.IsInfinity(availableSize.Width) ? totalWidth : Math.Min(totalWidth, availableSize.Width),
            totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var maxWidth = Math.Max(0, finalSize.Width);
        var hSpacing = Math.Max(0, HorizontalSpacing);
        var vSpacing = Math.Max(0, VerticalSpacing);

        var lines = new List<List<UIElement>>();
        var x = 0.0;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            var width = child.DesiredSize.Width;
            if (lines.Count == 0 || (x > 0 && x + width > maxWidth + Slack))
            {
                lines.Add([]);
                x = 0;
            }

            lines[^1].Add(child);
            x += Math.Min(width, Math.Max(0, maxWidth - x)) + hSpacing;
        }

        var y = 0.0;
        foreach (var line in lines)
        {
            var lineHeight = line.Max(child => child.DesiredSize.Height);
            var lineWidth = line.Sum(child => child.DesiredSize.Width) + (hSpacing * (line.Count - 1));
            x = CentersLines ? Math.Max(0, (maxWidth - lineWidth) / 2) : 0;
            foreach (var child in line)
            {
                var width = Math.Min(child.DesiredSize.Width, Math.Max(0, maxWidth - x));
                child.Arrange(new Rect(x, y, width, CentersLines || CentersItems ? lineHeight : child.DesiredSize.Height));
                x += width + hSpacing;
            }

            y += lineHeight + vSpacing;
        }

        return new Size(finalSize.Width, Math.Max(finalSize.Height, y - (lines.Count > 0 ? vSpacing : 0)));
    }
}
