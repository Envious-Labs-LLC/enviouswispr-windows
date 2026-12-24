using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App.Controls;

/// <summary>Dresses a dialog in the brand style (Theme/Dialogs.xaml) just before it is shown.</summary>
internal static class BrandDialog
{
    // The names WinUI's template looks the card's limits up under.
    private const string MinWidthKey = "ContentDialogMinWidth";
    private const string MaxWidthKey = "ContentDialogMaxWidth";

    public static void Apply(ContentDialog dialog, ElementTheme theme)
    {
        dialog.Style = Resource<Style>("BrandContentDialogStyle");
        dialog.RequestedTheme = theme;

        // A sentence or two reads better narrow. Anything built from controls gets the full width.
        if (!dialog.Resources.ContainsKey(MaxWidthKey))
        {
            dialog.Resources[MaxWidthKey] = Resource<double>(dialog.Content is string or TextBlock ? "BrandDialogCompactWidth" : "BrandDialogWidth");
        }

        dialog.Opened -= KeepScrollBarShowing;
        dialog.Opened += KeepScrollBarShowing;
    }

    /// <summary>Holds a dialog at the full width whatever it contains: the word and snippet editors match.</summary>
    public static void UseFullWidth(ContentDialog dialog)
    {
        dialog.Resources[MinWidthKey] = Resource<double>("BrandDialogWidth");
        dialog.Resources[MaxWidthKey] = Resource<double>("BrandDialogWidth");
    }

    private static T Resource<T>(string key) => (T)Application.Current.Resources[key];

    // WinUI hides a scroll bar until the pointer moves over it, so nothing says there is more below. The dialog's own
    // bar is held visible; it still only exists while there is something to scroll to.
    private static void KeepScrollBarShowing(ContentDialog dialog, ContentDialogOpenedEventArgs args)
    {
        if (Find<ScrollViewer>(dialog, "ContentScrollViewer") is not { } scroller ||
            Find<ScrollBar>(scroller, "VerticalScrollBar") is not { } bar)
        {
            return;
        }

        bar.IndicatorMode = ScrollingIndicatorMode.MouseIndicator;
        bar.RegisterPropertyChangedCallback(ScrollBar.IndicatorModeProperty, static (sender, _) =>
        {
            var shown = (ScrollBar)sender;
            if (shown.IndicatorMode != ScrollingIndicatorMode.MouseIndicator)
            {
                shown.IndicatorMode = ScrollingIndicatorMode.MouseIndicator;
            }
        });
    }

    private static T? Find<T>(DependencyObject root, string name)
        where T : FrameworkElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found && found.Name == name)
            {
                return found;
            }

            if (Find<T>(child, name) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
