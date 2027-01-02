using Microsoft.UI.Xaml;

namespace EnviousWispr.App.Controls;

/// <summary>Takes a control out of its page's spacing while every row in it is hidden.</summary>
internal static class RowVisibility
{
    public static void Follow(UIElement control, params UIElement[] rows)
    {
        void Update() => control.Visibility = rows.Any(row => row.Visibility == Visibility.Visible)
            ? Visibility.Visible
            : Visibility.Collapsed;

        foreach (var row in rows)
        {
            row.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Update());
        }

        Update();
    }
}
