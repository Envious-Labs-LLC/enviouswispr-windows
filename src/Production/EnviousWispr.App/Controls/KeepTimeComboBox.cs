using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Controls;

/// <summary>The History keep-time list: the mouse wheel does not change it while it is closed. Ref: #651.</summary>
/// <remarks>
/// A closed, focused list takes the wheel as a new choice, so scrolling the page past it shortened the keep time.
/// The event is left unhandled, so the page scrolls instead.
/// </remarks>
public sealed partial class KeepTimeComboBox : ComboBox
{
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        if (IsDropDownOpen)
        {
            base.OnPointerWheelChanged(e);
        }
    }
}
