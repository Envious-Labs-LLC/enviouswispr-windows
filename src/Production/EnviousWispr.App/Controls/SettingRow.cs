using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace EnviousWispr.App.Controls;

/// <summary>
/// A setting row: icon, text and control, side by side. When a wide control would leave the text too narrow to
/// read, the control moves to its own line under the text. A switch or one short button stays on the right.
/// </summary>
/// <remarks>
/// A <see cref="Grid"/> with the columns Auto, star, Auto, so a row with room to spare is laid out exactly as a
/// plain grid lays it out. The shape is decided while measuring, from the width on offer and the control's own
/// width, so it never waits for a second layout pass. A stacked row goes back only when the row itself has grown
/// or its control is gone: a status that changes length while the window stands still cannot make the page jump
/// back and forth.
/// </remarks>
public sealed class SettingRow : Grid
{
    // The narrowest the text may get beside a wide control.
    private const double MinimumTextWidth = 200;

    // A switch or one short button: it keeps its place at any width.
    private const double SmallControlWidth = 140;

    // Room beyond the minimum before a stacked row goes back, so dragging the window edge does not flicker.
    private const double ReturnSlack = 16;

    private const double StackedRowSpacing = 8;

    private FrameworkElement? _control;
    private bool _stacked;
    private double _stackedAtWidth;
    private int _addedRows;
    private HorizontalAlignment _controlAlignment;
    private double _rowSpacing;

    protected override Size MeasureOverride(Size availableSize)
    {
        ChooseShape(availableSize.Width);
        return base.MeasureOverride(availableSize);
    }

    private void ChooseShape(double width)
    {
        _control ??= Children.OfType<FrameworkElement>()
            .FirstOrDefault(child => GetColumn(child) == 2 && GetRow(child) == 0);
        if (_control is null || double.IsInfinity(width))
        {
            return;
        }

        var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
        _control.Measure(unbounded);
        var controlWidth = _control.DesiredSize.Width;
        if (_control is ShortcutField)
        {
            controlWidth = Math.Max(controlWidth, ShortcutField.ListeningWidth);
        }

        var iconWidth = 0.0;
        foreach (var icon in Children.OfType<FrameworkElement>().Where(child => GetColumn(child) == 0))
        {
            icon.Measure(unbounded);
            iconWidth = Math.Max(iconWidth, icon.DesiredSize.Width);
        }

        var textWidth = width - Padding.Left - Padding.Right - BorderThickness.Left - BorderThickness.Right
            - iconWidth - controlWidth - (2 * ColumnSpacing);

        if (!_stacked && controlWidth > SmallControlWidth && textWidth < MinimumTextWidth)
        {
            Stack();
            _stackedAtWidth = width;
        }
        else if (_stacked
            && (controlWidth == 0
                || (width > _stackedAtWidth
                    && (controlWidth <= SmallControlWidth || textWidth >= MinimumTextWidth + ReturnSlack))))
        {
            Unstack();
        }
    }

    private void Stack()
    {
        _stacked = true;
        _controlAlignment = _control!.HorizontalAlignment;
        _rowSpacing = RowSpacing;

        // The control takes the second line; rows already under the first one move down to make room.
        _addedRows = RowDefinitions.Count == 0 ? 2 : 1;
        if (RowDefinitions.Count == 0)
        {
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        else
        {
            RowDefinitions.Insert(1, new RowDefinition { Height = GridLength.Auto });
        }

        foreach (var child in Children.OfType<FrameworkElement>())
        {
            if (GetRow(child) > 0)
            {
                SetRow(child, GetRow(child) + 1);
            }
            else if (GetColumn(child) == 1)
            {
                SetColumnSpan(child, 2);
            }
        }

        SetRow(_control, 1);
        SetColumn(_control, 1);
        SetColumnSpan(_control, 2);
        _control.HorizontalAlignment = HorizontalAlignment.Left;
        RowSpacing = Math.Max(_rowSpacing, StackedRowSpacing);
    }

    private void Unstack()
    {
        _stacked = false;
        SetRow(_control!, 0);
        SetColumn(_control!, 2);
        SetColumnSpan(_control!, 1);
        _control!.HorizontalAlignment = _controlAlignment;

        foreach (var child in Children.OfType<FrameworkElement>())
        {
            if (GetRow(child) > 1)
            {
                SetRow(child, GetRow(child) - 1);
            }
            else if (GetColumn(child) == 1 && GetRow(child) == 0)
            {
                SetColumnSpan(child, 1);
            }
        }

        if (_addedRows == 2)
        {
            RowDefinitions.Clear();
        }
        else
        {
            RowDefinitions.RemoveAt(1);
        }

        RowSpacing = _rowSpacing;
    }
}
