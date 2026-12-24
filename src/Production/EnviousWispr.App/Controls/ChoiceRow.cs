using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace EnviousWispr.App.Controls;

/// <summary>
/// Choice buttons side by side at their own widths, like a horizontal stack. When the line cannot hold them, the
/// widest give up width first so their labels wrap, and all stay the same height.
/// </summary>
public sealed class ChoiceRow : Panel
{
    private UIElement[] _shown = [];
    private double[] _widths = [];

    public double Spacing { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
        // A collapsed button takes neither room nor a gap, as in a StackPanel.
        _shown = [.. Children.Where(child => child.Visibility == Visibility.Visible)];
        foreach (var child in _shown)
        {
            child.Measure(unbounded);
        }

        _widths = [.. _shown.Select(child => child.DesiredSize.Width)];
        var gaps = Spacing * Math.Max(0, _shown.Length - 1);
        if (_widths.Sum() + gaps > availableSize.Width)
        {
            // Narrow buttons keep their width; what is left is shared equally among the wider ones.
            var left = Math.Max(0, availableSize.Width - gaps);
            var share = 0.0;
            var narrowestFirst = _widths.Order().ToArray();
            for (var i = 0; i < narrowestFirst.Length; i++)
            {
                share = left / (narrowestFirst.Length - i);
                if (narrowestFirst[i] > share)
                {
                    break;
                }

                left -= narrowestFirst[i];
            }

            for (var i = 0; i < _widths.Length; i++)
            {
                _widths[i] = Math.Min(_widths[i], share);
                _shown[i].Measure(new Size(_widths[i], double.PositiveInfinity));
            }
        }

        var height = _shown.Length == 0 ? 0 : _shown.Max(child => child.DesiredSize.Height);
        return new Size(_widths.Sum() + gaps, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0.0;
        for (var i = 0; i < _shown.Length; i++)
        {
            _shown[i].Arrange(new Rect(x, 0, _widths[i], finalSize.Height));
            x += _widths[i] + Spacing;
        }

        return finalSize;
    }
}
