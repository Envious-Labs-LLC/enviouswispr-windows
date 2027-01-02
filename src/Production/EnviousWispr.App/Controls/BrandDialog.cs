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
        dialog.Style = (Style)Application.Current.Resources["BrandContentDialogStyle"];
        dialog.RequestedTheme = theme;
        dialog.Resources[typeof(ComboBox)] = (Style)Application.Current.Resources["BrandDialogComboBoxStyle"];

        // A sentence or two reads better narrow. Anything built from controls gets the full width.
        if (!dialog.Resources.ContainsKey(MaxWidthKey))
        {
            dialog.Resources[MaxWidthKey] = (double)Application.Current.Resources[dialog.Content is string or TextBlock ? "BrandDialogCompactWidth" : "BrandDialogWidth"];
        }

        dialog.Opened -= ShowScrollBar;
        dialog.Opened += ShowScrollBar;
    }

    /// <summary>Holds a dialog at the full width whatever it contains: the word and snippet editors match.</summary>
    public static void UseFullWidth(ContentDialog dialog)
    {
        dialog.Resources[MinWidthKey] = (double)Application.Current.Resources["BrandDialogWidth"];
        dialog.Resources[MaxWidthKey] = (double)Application.Current.Resources["BrandDialogWidth"];
    }

    /// <summary>For a few sentences and nothing to fill in.</summary>
    public static void UseCompactWidth(ContentDialog dialog) =>
        dialog.Resources[MaxWidthKey] = (double)Application.Current.Resources["BrandDialogCompactWidth"];

    /// <summary>For a long document: as wide as its lines need when the window has room, wrapping when it does not.</summary>
    public static void UseDocumentWidth(ContentDialog dialog)
    {
        dialog.Resources[MinWidthKey] = (double)Application.Current.Resources["BrandDialogWidth"];
        dialog.Resources[MaxWidthKey] = (double)Application.Current.Resources["BrandDialogDocumentWidth"];
    }

    // A bar that shows for as long as there is more to scroll to, kept in step with the dialog's scroller both ways.
    private static void ShowScrollBar(ContentDialog dialog, ContentDialogOpenedEventArgs args)
    {
        if (Find<ScrollViewer>(dialog, "ContentScrollViewer") is not { } scroller ||
            Find<ScrollBar>(dialog, "DialogScrollBar") is not { } bar)
        {
            return;
        }

        void Follow()
        {
            var more = scroller.ScrollableHeight > 0.5;
            var visibility = more ? Visibility.Visible : Visibility.Collapsed;
            if (bar.Visibility != visibility)
            {
                bar.Visibility = visibility;
            }

            // Text with nothing to Tab to (a licence, a long message) could only be scrolled by mouse, so the
            // scroller itself takes focus then. Dialogs with controls keep the Tab order they had.
            var reachable = more && scroller.Content is DependencyObject content && !HasTabStop(content);
            if (scroller.IsTabStop != reachable)
            {
                scroller.IsTabStop = reachable;
                scroller.UseSystemFocusVisuals = reachable;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(scroller, reachable ? dialog.Title as string ?? string.Empty : string.Empty);
            }

            if (!more)
            {
                return;
            }

            // Written only on change: this runs on every layout pass.
            if (bar.Maximum != scroller.ScrollableHeight || bar.ViewportSize != scroller.ViewportHeight)
            {
                bar.Maximum = scroller.ScrollableHeight;
                bar.ViewportSize = scroller.ViewportHeight;
                bar.LargeChange = scroller.ViewportHeight;
            }

            if (Math.Abs(bar.Value - scroller.VerticalOffset) > 0.5)
            {
                bar.Value = scroller.VerticalOffset;
            }
        }

        void OnLayout(object? sender, object e) => Follow();
        void OnView(object? sender, ScrollViewerViewChangedEventArgs e) => Follow();
        void OnDrag(object sender, ScrollEventArgs e) => scroller.ChangeView(null, e.NewValue, null, disableAnimation: true);
        void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs e)
        {
            scroller.LayoutUpdated -= OnLayout;
            scroller.ViewChanged -= OnView;
            bar.Scroll -= OnDrag;
            sender.Closed -= OnClosed;
        }

        scroller.LayoutUpdated += OnLayout;
        scroller.ViewChanged += OnView;
        bar.Scroll += OnDrag;
        dialog.Closed += OnClosed;
        Follow();
    }

    private static bool HasTabStop(DependencyObject root)
    {
        if (root is Control { IsTabStop: true, IsEnabled: true, Visibility: Visibility.Visible })
        {
            return true;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (HasTabStop(VisualTreeHelper.GetChild(root, i)))
            {
                return true;
            }
        }

        return false;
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
