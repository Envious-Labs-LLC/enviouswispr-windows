using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App.Controls;

/// <summary>
/// Applies shared <c>BrandRowHoverBrush</c> pointer hover feedback onto clickable settings and toggle rows
/// while staying inert when the row or its primary interactive control is disabled.
/// </summary>
public static class RowHover
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(RowHover),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return (bool)obj.GetValue(IsEnabledProperty);
    }

    public static void SetIsEnabled(DependencyObject obj, bool value)
    {
        ArgumentNullException.ThrowIfNull(obj);
        obj.SetValue(IsEnabledProperty, value);
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        element.PointerEntered -= OnPointerEntered;
        element.PointerExited -= OnPointerExited;
        element.PointerCaptureLost -= OnPointerCaptureLost;
        element.Unloaded -= OnUnloaded;

        if (e.NewValue is true)
        {
            element.PointerEntered += OnPointerEntered;
            element.PointerExited += OnPointerExited;
            element.PointerCaptureLost += OnPointerCaptureLost;
            element.Unloaded += OnUnloaded;
        }
        else
        {
            RestoreDefaultBackground(element);
        }
    }

    private static void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element)
        {
            return;
        }

        if (!IsRowInteractive(element))
        {
            RestoreDefaultBackground(element);
            return;
        }

        var hoverBrush = ThemeResourceLookup.Resolve<Brush>(element, "BrandRowHoverBrush");
        if (element is Panel panel)
        {
            panel.Background = hoverBrush;
        }
        else if (element is Border border)
        {
            border.Background = hoverBrush;
        }
    }

    private static void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            RestoreDefaultBackground(element);
        }
    }

    private static void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            RestoreDefaultBackground(element);
        }
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            RestoreDefaultBackground(element);
        }
    }

    private static void RestoreDefaultBackground(FrameworkElement element)
    {
        var hitTestBrush = ThemeResourceLookup.Resolve<Brush>(element, "BrandHitTestBrush");
        if (element is Panel panel)
        {
            panel.Background = hitTestBrush;
        }
        else if (element is Border border)
        {
            border.Background = hitTestBrush;
        }
    }

    private static bool IsRowInteractive(FrameworkElement row)
    {
        if (!row.IsHitTestVisible)
        {
            return false;
        }

        // Toggle rows carry one primary ToggleSwitch; disabled locked rows must stay quiet on hover.
        ToggleSwitch? primaryToggle = null;
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(row);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current is ToggleSwitch toggle)
            {
                primaryToggle = toggle;
                break;
            }

            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = 0; i < count; i++)
            {
                queue.Enqueue(VisualTreeHelper.GetChild(current, i));
            }
        }

        return primaryToggle is null || primaryToggle.IsEnabled;
    }
}
