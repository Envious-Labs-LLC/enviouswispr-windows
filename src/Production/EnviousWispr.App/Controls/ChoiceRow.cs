using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace EnviousWispr.App.Controls;

/// <summary>
/// Choice buttons side by side at their own widths, like a horizontal stack. When the line cannot hold them, the
/// widest give up width first so their labels wrap, and all stay the same height. A label wraps only between
/// words: where a word would be split or cut, as translated labels can at the smallest window, the buttons keep
/// their own widths and continue on the next line instead.
/// </summary>
public sealed class ChoiceRow : Panel
{
    private UIElement[] _shown = [];
    private double[] _widths = [];
    private Rect[]? _lines;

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
        _lines = null;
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

            if (_shown.Where((child, i) => share < Math.Min(_widths[i], NarrowestUnsplit(child, _widths[i]))).Any())
            {
                return MeasureLines(availableSize.Width);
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

    private Size MeasureLines(double room)
    {
        var lines = new Rect[_shown.Length];
        double x = 0, y = 0, line = 0, widest = 0;
        for (var i = 0; i < _shown.Length; i++)
        {
            var width = _widths[i];
            // Only a button wider than the line is measured again: at its own rounded width a label that has the
            // room can still wrap.
            if (width > room)
            {
                width = room;
                _shown[i].Measure(new Size(width, double.PositiveInfinity));
            }

            if (x > 0 && x + width > room)
            {
                y += line + Spacing;
                x = line = 0;
            }

            lines[i] = new Rect(x, y, width, _shown[i].DesiredSize.Height);
            line = Math.Max(line, lines[i].Height);
            widest = Math.Max(widest, x + width);
            x += width + Spacing;
        }

        _lines = lines;
        return new Size(widest, y + line);
    }

    // The narrowest a button can be without splitting a word of its label: its padding plus its longest word.
    private static double NarrowestUnsplit(UIElement child, double natural)
    {
        if (child is not Button button)
        {
            return 0;
        }

        var label = button.Content as TextBlock;
        if ((label?.Text ?? button.Content as string) is not { Length: > 0 } text)
        {
            return 0;
        }

        var probe = new TextBlock
        {
            FontFamily = label?.FontFamily ?? button.FontFamily,
            FontSize = label?.FontSize ?? button.FontSize,
            FontWeight = label?.FontWeight ?? button.FontWeight,
        };
        double Width(string words)
        {
            probe.Text = words;
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return probe.DesiredSize.Width;
        }

        return natural - Width(text) + text.Split(' ').Max(Width);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_lines is not null)
        {
            for (var i = 0; i < _shown.Length; i++)
            {
                _shown[i].Arrange(_lines[i]);
            }

            return finalSize;
        }

        var x = 0.0;
        for (var i = 0; i < _shown.Length; i++)
        {
            _shown[i].Arrange(new Rect(x, 0, _widths[i], finalSize.Height));
            x += _widths[i] + Spacing;
        }

        return finalSize;
    }
}
