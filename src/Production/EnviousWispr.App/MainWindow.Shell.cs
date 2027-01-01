using System.Globalization;
using System.Runtime.CompilerServices;
using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Lifecycle;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace EnviousWispr.App;

/// <summary>The window shell: the resizable sidebar, the section eyebrows and the pill page's link to Live Preview.</summary>
public sealed partial class MainWindow
{
    // Per step (drawn, then committed). A frame that is never reported must not leave the window unseen.
    private static readonly TimeSpan FirstFrameWaitLimit = TimeSpan.FromMilliseconds(750);

    private Action? _firstShow;

    /// <summary>
    /// The launch's first show. The window is activated at once but stays cloaked until its first frame is
    /// committed, so no blank window is seen; <paramref name="shown"/> runs once, when it is on screen.
    /// </summary>
    public void ActivateWhenDrawn(Action shown)
    {
        ArgumentNullException.ThrowIfNull(shown);
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd == 0 || !WindowCloak.TrySet(hwnd, cloaked: true))
        {
            Activate();
            shown();
            return;
        }

        _firstShow = () =>
        {
            _ = WindowCloak.TrySet(hwnd, cloaked: false);
            shown();
        };
        try
        {
            var drawn = WindowCloak.FrameCommittedAsync(FirstFrameWaitLimit);
            Activate();
            _ = RevealAfterAsync(drawn);
        }
        catch
        {
            Reveal();
            throw;
        }
    }

    /// <summary>
    /// The launch's first show after an update that installed itself. The window is drawn once, cloaked and
    /// without taking the keyboard, and then hidden, so nobody sees it and it opens as after being closed.
    /// </summary>
    public void StartHidden()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd == 0 || !WindowCloak.TrySet(hwnd, cloaked: true))
        {
            // Without the cloak it would flash on the screen, so it is drawn when somebody opens it.
            return;
        }

        _firstShow = () => _ = WindowCloak.TrySet(hwnd, cloaked: false);
        try
        {
            var drawn = WindowCloak.FrameCommittedAsync(FirstFrameWaitLimit);
            AppWindow.Show(activateWindow: false);
            _ = HideAfterAsync(drawn);
        }
        catch
        {
            Reveal();
            throw;
        }
    }

    private async Task HideAfterAsync(Task drawn)
    {
        try
        {
            await drawn.ConfigureAwait(true);
        }
        finally
        {
            // Nothing is pending when somebody opened the window meanwhile, and then it stays on the screen.
            if (_firstShow is not null)
            {
                AppWindow.Hide();
                Reveal();
            }
        }
    }

    private async Task RevealAfterAsync(Task drawn)
    {
        try
        {
            await drawn.ConfigureAwait(true);
        }
        finally
        {
            Reveal();
        }
    }

    // The first of the committed frame, the time limit, a failure and a request to come to the front wins.
    private void Reveal()
    {
        var firstShow = _firstShow;
        _firstShow = null;
        firstShow?.Invoke();
    }

    /// <summary>
    /// Shows the window if hidden in the notification area, restores it if minimized,
    /// and brings it to the foreground.
    /// </summary>
    public void BringToFront()
    {
        Reveal();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd != 0)
        {
            // Every time, in case Windows refused the first uncloak: it changes nothing on a visible window.
            _ = WindowCloak.TrySet(hwnd, cloaked: false);
        }

        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        Activate();
        if (hwnd != 0)
        {
            _ = WindowForegroundActivator.TryRestoreAndFocus(hwnd);
        }
    }
    /// <summary>How far one arrow press moves the sidebar edge.</summary>
    private const double SidebarKeyboardStep = 16;

    private double? _sidebarStartingWidth;
    private bool _sidebarResizing;

    internal static double LayoutDouble(string key) => (double)Application.Current.Resources[key];

    /// <summary>Shows every section heading in upper case, as macOS draws its pane eyebrows.</summary>
    internal static void UppercaseEyebrowsIn(DependencyObject? root)
    {
        if (root is null)
        {
            return;
        }

        var sectionStyle = Application.Current.Resources["BrandSectionEyebrowStyle"] as Style;
        var subsectionStyle = Application.Current.Resources["BrandSubsectionEyebrowStyle"] as Style;
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current is TextBlock textBlock &&
                (ReferenceEquals(textBlock.Style, sectionStyle) || ReferenceEquals(textBlock.Style, subsectionStyle)) &&
                !string.IsNullOrEmpty(textBlock.Text) &&
                textBlock.ReadLocalValue(TextBlock.TextProperty) is string localText &&
                !string.IsNullOrEmpty(localText))
            {
                var upper = localText.ToUpper(CultureInfo.CurrentUICulture);
                if (!string.Equals(textBlock.Text, upper, StringComparison.Ordinal))
                {
                    textBlock.Text = upper;
                }
            }

            var childCount = VisualTreeHelper.GetChildrenCount(current);
            for (var i = 0; i < childCount; i++)
            {
                queue.Enqueue(VisualTreeHelper.GetChild(current, i));
            }
        }
    }

    internal static void ApplyDisclosureSummaryCardVisual(
        Border? card,
        FrameworkElement? chooserPanel,
        Button? toggleButton,
        bool isPointerOver,
        string? closedToggleLabel = null,
        string? openToggleLabel = null)
    {
        var isOpen = chooserPanel?.Visibility == Visibility.Visible;
        if (toggleButton is not null)
        {
            toggleButton.Content = isOpen ? openToggleLabel ?? Loc.T("Close") : closedToggleLabel ?? Loc.T("Change");
        }

        if (card is null)
        {
            return;
        }

        if (!isOpen && isPointerOver)
        {
            // A hovered card is on screen, so its own theme is the one to draw in.
            card.BorderBrush = ThemeResourceLookup.Resolve<Brush>(card, "BrandAccentBrush");
            card.Background = ThemeResourceLookup.Resolve<Brush>(card, "BrandAccentLightBrush");
        }
        else
        {
            card.ClearValue(Border.BorderBrushProperty);
            card.ClearValue(Border.BackgroundProperty);
        }
    }

    internal static bool IsTapFromNestedActionButton(object? originalSource)
    {
        var current = originalSource as DependencyObject;
        while (current is not null)
        {
            if (current is Button)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    internal static void SetDisclosureChooserOpen(
        Border? card,
        FrameworkElement? chooserPanel,
        Button? toggleButton,
        bool open,
        bool isPointerOver)
    {
        if (chooserPanel is not null)
        {
            chooserPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        }

        ApplyDisclosureSummaryCardVisual(card, chooserPanel, toggleButton, isPointerOver);
    }

    internal static bool TryOpenDisclosureSummaryCard(
        object? originalSource,
        Border? card,
        FrameworkElement? chooserPanel,
        Button? toggleButton,
        bool isPointerOver)
    {
        if (chooserPanel is null || chooserPanel.Visibility == Visibility.Visible || IsTapFromNestedActionButton(originalSource))
        {
            return false;
        }

        SetDisclosureChooserOpen(card, chooserPanel, toggleButton, open: true, isPointerOver);
        return true;
    }

    private sealed class TabStripLayoutMemo(bool wrapTwoRows, int columnsWhenWrapped, int buttonCount, string labelsKey)
    {
        public bool WrapTwoRows { get; } = wrapTwoRows;
        public int ColumnsWhenWrapped { get; } = columnsWhenWrapped;
        public int ButtonCount { get; } = buttonCount;
        public string LabelsKey { get; } = labelsKey;
    }

    private sealed class TwoClusterLayoutMemo(bool stacked, Visibility primaryVisibility)
    {
        public bool Stacked { get; } = stacked;
        public Visibility PrimaryVisibility { get; } = primaryVisibility;
    }

    private static readonly ConditionalWeakTable<Grid, TabStripLayoutMemo> TabStripLayoutCache = new();
    private static readonly ConditionalWeakTable<Grid, TwoClusterLayoutMemo> TwoClusterLayoutCache = new();

    internal void SettingsTabStrip_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Grid stripGrid && e.NewSize.Width != e.PreviousSize.Width)
        {
            ApplyResponsiveTabStripLayout(stripGrid, e.NewSize.Width);
        }
    }

    private static void ApplyResponsiveTabStripLayout(Grid stripGrid, double availableWidth = 0)
    {
        var width = availableWidth > 0 ? availableWidth : stripGrid.ActualWidth;
        var buttons = stripGrid.Children.OfType<Button>().ToArray();
        if (buttons.Length == 0)
        {
            return;
        }

        var wrapTwoRows = TabStripLayoutCalculator.ShouldWrapTwoRows(width, buttons.Length);
        var labels = buttons.Select(ExtractTabLabelText).ToArray();
        var labelsKey = string.Join("|", labels);
        var tabWidths = buttons.Select(NaturalTabWidth).ToArray();
        double[] weights = [];
        if (!wrapTwoRows)
        {
            var byLength = TabStripLayoutCalculator.ComputeSingleRowStarWeights(labels);
            var oneRow = TabStripLayoutCalculator.SingleRowWeights(width, byLength, tabWidths);
            wrapTwoRows = oneRow is null;
            weights = oneRow ?? [];
        }

        var columnsWhenWrapped = wrapTwoRows
            ? TabStripLayoutCalculator.ColumnsWhenWrapped(width, tabWidths)
            : 0;
        labelsKey += "|" + string.Join(",", weights.Select(weight => Math.Round(weight)));
        if (TabStripLayoutCache.TryGetValue(stripGrid, out var memo) &&
            memo.WrapTwoRows == wrapTwoRows &&
            memo.ColumnsWhenWrapped == columnsWhenWrapped &&
            memo.ButtonCount == buttons.Length &&
            string.Equals(memo.LabelsKey, labelsKey, StringComparison.Ordinal))
        {
            return;
        }

        TabStripLayoutCache.AddOrUpdate(stripGrid, new TabStripLayoutMemo(wrapTwoRows, columnsWhenWrapped, buttons.Length, labelsKey));

        for (var i = stripGrid.Children.Count - 1; i >= 0; i--)
        {
            if (stripGrid.Children[i] is Border)
            {
                stripGrid.Children.RemoveAt(i);
            }
        }

        stripGrid.ColumnDefinitions.Clear();
        stripGrid.RowDefinitions.Clear();

        var verticalSepStyle = Application.Current.Resources["BrandTopTabVerticalSeparatorStyle"] as Style;
        var horizontalSepStyle = Application.Current.Resources["BrandTopTabHorizontalSeparatorStyle"] as Style;

        if (!wrapTwoRows)
        {
            stripGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var i = 0; i < buttons.Length; i++)
            {
                stripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weights[i], GridUnitType.Star) });
                Grid.SetRow(buttons[i], 0);
                Grid.SetColumn(buttons[i], i);
                Grid.SetColumnSpan(buttons[i], 1);

                if (i < buttons.Length - 1)
                {
                    var sep = new Border { Style = verticalSepStyle };
                    Grid.SetRow(sep, 0);
                    Grid.SetColumn(sep, i);
                    stripGrid.Children.Add(sep);
                }
            }

            return;
        }

        var rows = (buttons.Length + columnsWhenWrapped - 1) / columnsWhenWrapped;
        for (var r = 0; r < rows; r++)
        {
            stripGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        if (buttons.Length == 5 && columnsWhenWrapped == 3)
        {
            for (var c = 0; c < 6; c++)
            {
                stripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            for (var i = 0; i < 3; i++)
            {
                Grid.SetRow(buttons[i], 0);
                Grid.SetColumn(buttons[i], i * 2);
                Grid.SetColumnSpan(buttons[i], 2);
                if (i < 2)
                {
                    var sep = new Border { Style = verticalSepStyle };
                    Grid.SetRow(sep, 0);
                    Grid.SetColumn(sep, (i * 2) + 1);
                    stripGrid.Children.Add(sep);
                }
            }

            for (var i = 0; i < 2; i++)
            {
                var btn = buttons[3 + i];
                Grid.SetRow(btn, 1);
                Grid.SetColumn(btn, i * 3);
                Grid.SetColumnSpan(btn, 3);
                if (i == 0)
                {
                    var sep = new Border { Style = verticalSepStyle };
                    Grid.SetRow(sep, 1);
                    Grid.SetColumn(sep, 2);
                    stripGrid.Children.Add(sep);
                }
            }

            var rowDiv = new Border { Style = horizontalSepStyle };
            Grid.SetRow(rowDiv, 0);
            Grid.SetColumn(rowDiv, 0);
            Grid.SetColumnSpan(rowDiv, 6);
            stripGrid.Children.Add(rowDiv);
            return;
        }

        var cols = columnsWhenWrapped;
        for (var c = 0; c < cols; c++)
        {
            stripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        for (var i = 0; i < buttons.Length; i++)
        {
            var row = i / cols;
            var col = i % cols;
            Grid.SetRow(buttons[i], row);
            Grid.SetColumn(buttons[i], col);
            Grid.SetColumnSpan(buttons[i], 1);

            var isLastInRow = col == cols - 1 || i == buttons.Length - 1;
            if (!isLastInRow)
            {
                var sep = new Border { Style = verticalSepStyle };
                Grid.SetRow(sep, row);
                Grid.SetColumn(sep, col);
                stripGrid.Children.Add(sep);
            }
        }

        for (var r = 0; r < rows - 1; r++)
        {
            var divider = new Border { Style = horizontalSepStyle };
            Grid.SetRow(divider, r);
            Grid.SetColumn(divider, 0);
            Grid.SetColumnSpan(divider, cols);
            stripGrid.Children.Add(divider);
        }
    }

    // The width a tab asks for when nothing squeezes it, read from its content so the strip's own columns do not cap it.
    private static double NaturalTabWidth(Button button)
    {
        if (button.Content is not FrameworkElement content)
        {
            return 0;
        }

        // The chosen tab is drawn heavier than the others, so every label is measured at that weight:
        // a strip laid out for the lighter one cuts the last letter of whichever tab is then chosen.
        var texts = content is Panel panel ? panel.Children.OfType<TextBlock>().ToArray() : [];
        foreach (var text in texts)
        {
            text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        }

        content.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = content.DesiredSize.Width + button.Padding.Left + button.Padding.Right
            + button.BorderThickness.Left + button.BorderThickness.Right;
        foreach (var text in texts)
        {
            text.ClearValue(TextBlock.FontWeightProperty);
        }

        content.InvalidateMeasure();
        return width;
    }

    private static string ExtractTabLabelText(Button button)
    {
        if (button.Content is string text)
        {
            return text;
        }

        if (button.Content is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is TextBlock textBlock && !string.IsNullOrWhiteSpace(textBlock.Text))
                {
                    return textBlock.Text;
                }
            }
        }

        return string.Empty;
    }

    private static void ApplyResponsiveThreeCardGridLayout(
        Grid? grid,
        double availableWidth,
        double stackThreshold,
        FrameworkElement?[] cards)
    {
        if (grid is null || cards.Any(c => c is null))
        {
            return;
        }

        var stackVertically = availableWidth > 0 && availableWidth < stackThreshold;
        grid.RowSpacing = stackVertically ? LayoutDouble("BrandSpacingM") : 0;
        var span = stackVertically ? cards.Length : 1;
        for (var i = 0; i < cards.Length; i++)
        {
            var card = cards[i]!;
            Grid.SetRow(card, stackVertically ? i : 0);
            Grid.SetColumn(card, stackVertically ? 0 : i);
            Grid.SetColumnSpan(card, span);
        }
    }

    private static void ApplyResponsiveTwoClusterRowLayout(
        Grid? grid,
        FrameworkElement? primary,
        FrameworkElement? secondary,
        double availableWidth,
        double stackThreshold)
    {
        if (grid is null || primary is null || secondary is null)
        {
            return;
        }

        var stack = availableWidth > 0
            && availableWidth < stackThreshold
            && primary.Visibility == Visibility.Visible;
        if (TwoClusterLayoutCache.TryGetValue(grid, out var memo) &&
            memo.Stacked == stack &&
            memo.PrimaryVisibility == primary.Visibility)
        {
            return;
        }

        TwoClusterLayoutCache.AddOrUpdate(grid, new TwoClusterLayoutMemo(stack, primary.Visibility));
        if (stack)
        {
            grid.RowSpacing = LayoutDouble("BrandSpacingS");
            Grid.SetRow(primary, 0);
            Grid.SetColumn(primary, 0);
            Grid.SetColumnSpan(primary, 2);
            Grid.SetRow(secondary, 1);
            Grid.SetColumn(secondary, 0);
            Grid.SetColumnSpan(secondary, 2);
            secondary.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            grid.RowSpacing = 0;
            Grid.SetRow(primary, 0);
            Grid.SetColumn(primary, 0);
            Grid.SetColumnSpan(primary, 1);
            Grid.SetRow(secondary, 0);
            Grid.SetColumn(secondary, 1);
            Grid.SetColumnSpan(secondary, 1);
            secondary.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

    private void HistoryHeaderBarGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateHistoryHeaderBarLayout(e.NewSize.Width);

    internal void UpdateHistoryHeaderBarLayout(double? availableWidth = null)
    {
        if (HistoryHeaderBarGrid is null)
        {
            return;
        }

        var width = availableWidth ?? HistoryHeaderBarGrid.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        // Longer words than the English ones need more than the usual room to stand beside the count. The tabs' own
        // widths are summed, because the strip around them is already cut to the room it was given.
        var threshold = Math.Max(
            HistoryRecordMeetingButton?.Visibility == Visibility.Visible ? 590 : 420,
            RowWidth(HistoryFilterButtonsPanel) + RowWidth(HistoryStatusChipsPanel) + HistoryHeaderBarGrid.ColumnSpacing);
        ApplyResponsiveTwoClusterRowLayout(
            HistoryHeaderBarGrid,
            HistoryFilterTabsContainer,
            HistoryStatusChipsPanel,
            width,
            stackThreshold: threshold);
    }

    // A gap after each child, which also covers the strip's own padding and a chosen tab's heavier words.
    private static double RowWidth(Panel? row) =>
        row is null
            ? 0
            : row.Children
                .Where(child => child.Visibility == Visibility.Visible)
                .Sum(child => child.DesiredSize.Width + LayoutDouble("BrandSpacingS"));

    internal void WordListHeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyResponsiveTwoClusterRowLayout(
            WordListHeaderGrid,
            WordCountText,
            WordListActionButtonsPanel,
            e.NewSize.Width,
            // Words longer than the English ones need more than the usual room to sit beside the count.
            stackThreshold: Math.Max(500, OneLineWidth(WordCountText, WordListActionButtonsPanel)));

    // What a label and its actions take on one line, from their own widths. The extra pixel stacks a row that
    // already overflows, whose reported width is then exactly its content's.
    private static double OneLineWidth(FrameworkElement? label, Panel? actions) =>
        label is null || actions is null
            ? 0
            : label.DesiredSize.Width
                + actions.Children.Sum(child => child.DesiredSize.Width)
                + (actions.Children.Count * LayoutDouble("BrandSpacingS"))
                + 1;

    internal void SnippetsToolbarGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateSnippetsToolbarLayout(e.NewSize.Width);

    private void UpdateSnippetsToolbarLayout(double availableWidth) =>
        ApplyResponsiveTwoClusterRowLayout(
            SnippetsToolbarGrid,
            SnippetSearchContainer,
            SnippetsToolbarActionsPanel,
            availableWidth,
            stackThreshold: 520);

    private Brush ResolveWindowThemeBrush(string key) =>
        ThemeResourceLookup.Resolve<Brush>(WindowRoot, key)
        ?? (Brush)Application.Current.Resources[key];

    private void SetSidebarWidth(double requested)
    {
        _sidebarStartingWidth ??= ProductNavigation.OpenPaneLength;
        var width = Math.Clamp(requested, LayoutDouble("BrandSidebarMinWidth"), LayoutDouble("BrandSidebarMaxWidth"));
        if (Math.Abs(ProductNavigation.OpenPaneLength - width) >= 0.5)
        {
            ProductNavigation.OpenPaneLength = width;
        }

        PlaceSidebarResizeHandle();
    }

    /// <summary>Centres the handle in the gutter between the floating sidebar card and content card.</summary>
    private void PlaceSidebarResizeHandle()
    {
        var frameInset = ((Thickness)Application.Current.Resources["BrandWindowFrameInset"]).Left;
        var offsetX = ProductNavigation.OpenPaneLength + ((frameInset - SidebarResizeHandle.Width) / 2.0);
        SidebarResizeHandle.Margin = new Thickness(offsetX, 0, 0, 0);
    }

    /// <summary>A finished resize moves the window's minimum width with the sidebar, as the shell arithmetic requires.</summary>
    private void FinishSidebarResize()
    {
        _sidebarResizing = false;
        SidebarResizeGrip.Opacity = 0;
        ConfigureMinimumWindowWidth();
    }

    private void SidebarResizeHandle_Loaded(object sender, RoutedEventArgs e)
    {
        _sidebarStartingWidth ??= ProductNavigation.OpenPaneLength;
        PlaceSidebarResizeHandle();
    }

    private void SidebarResizeHandle_PointerEntered(object sender, PointerRoutedEventArgs e) =>
        SidebarResizeGrip.Opacity = 1;

    private void SidebarResizeHandle_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_sidebarResizing)
        {
            SidebarResizeGrip.Opacity = 0;
        }
    }

    private void SidebarResizeHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(SidebarResizeHandle).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _sidebarResizing = SidebarResizeHandle.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void SidebarResizeHandle_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_sidebarResizing)
        {
            return;
        }

        // The sidebar card starts at TwoCardShellGrid's left edge, so pointer X there IS the new width.
        SetSidebarWidth(e.GetCurrentPoint(TwoCardShellGrid ?? ShellContentGrid).Position.X);
        e.Handled = true;
    }

    private void SidebarResizeHandle_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_sidebarResizing)
        {
            return;
        }

        SidebarResizeHandle.ReleasePointerCapture(e.Pointer);
        FinishSidebarResize();
        e.Handled = true;
    }

    private void SidebarResizeHandle_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_sidebarResizing)
        {
            FinishSidebarResize();
        }
    }

    private void SidebarResizeHandle_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        SetSidebarWidth(_sidebarStartingWidth ?? ProductNavigation.OpenPaneLength);
        ConfigureMinimumWindowWidth();
        e.Handled = true;
    }

    private void SidebarResizeHandle_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        double? target = e.Key switch
        {
            VirtualKey.Left => ProductNavigation.OpenPaneLength - SidebarKeyboardStep,
            VirtualKey.Right => ProductNavigation.OpenPaneLength + SidebarKeyboardStep,
            VirtualKey.Home => LayoutDouble("BrandSidebarMinWidth"),
            VirtualKey.End => LayoutDouble("BrandSidebarMaxWidth"),
            _ => null,
        };
        if (target is not { } width)
        {
            return;
        }

        SetSidebarWidth(width);
        ConfigureMinimumWindowWidth();
        e.Handled = true;
    }

    /// <summary>The pill page's "Configure Live Preview" link opens the Live Preview tab beside it.</summary>
    internal void ConfigureLivePreviewLink_Click(object sender, RoutedEventArgs e) =>
        NavigateToDictationTab("live-preview");

    /// <summary>Opens AI Polish settings when clicking the link below the greyed Record and translate row.</summary>
    internal void OpenAiPolishFromKeybindsLink_Click(object sender, RoutedEventArgs e) =>
        OpenPage("settings-ai-polish");

    private Flyout? _whatsNewFlyout;

    private void InitializeNavigationChrome()
    {
#if !DEBUG
        if (DiagnosticsNavItem is not null)
        {
            DiagnosticsNavItem.Visibility = Visibility.Collapsed;
        }
#endif
        if (MeetingsNavItem is not null)
        {
            MeetingsNavItem.Loaded += (_, _) =>
            {
                AttachNavBadgeTemplate(MeetingsNavItem, "MeetingsNavItemTemplate");
                UpdateSidebarNavigationVisuals();
            };
        }
        if (AiPolishNavItem is not null)
        {
            AiPolishNavItem.Loaded += (_, _) =>
            {
                AttachNavBadgeTemplate(AiPolishNavItem, "AiPolishNavItemTemplate");
                UpdateSidebarNavigationVisuals();
            };
        }
        InitializeNotificationEntrance();
    }

    private void ShutdownToolbarPopovers()
    {
        CancelNotificationEntrance();
        if (_whatsNewFlyout is { } whatsNew)
        {
            _whatsNewFlyout = null;
            whatsNew.Hide();
            whatsNew.Content = null;
        }

        DisposeFeedbackPopover();
    }

    private void WhatsNewToolbarButton_Click(object sender, RoutedEventArgs e)
    {
        if (WhatsNewToolbarButton is null || WindowRoot.XamlRoot is null)
        {
            return;
        }

        _ = MarkReleaseNotesSeenAsync();

        if (_whatsNewFlyout is { IsOpen: true })
        {
            _whatsNewFlyout.Hide();
            return;
        }

        var content = new Controls.WhatsNewPopoverView(_buildInfoText);
        var flyout = new Flyout
        {
            Content = content,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom,
            FlyoutPresenterStyle = Application.Current.Resources["BrandPopoverFlyoutPresenterStyle"] as Style,
        };
        content.CloseRequested += () => flyout.Hide();
        content.OpenUpdatesRequested += () =>
        {
            flyout.Hide();
            OpenPage("settings-app", "updates-licenses");
        };
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_whatsNewFlyout, flyout))
            {
                _whatsNewFlyout = null;
            }
            flyout.Content = null;
        };
        _whatsNewFlyout = flyout;
        flyout.ShowAt(WhatsNewToolbarButton);
    }

    internal void UpdateSidebarNavigationVisuals()
    {
        if (_shuttingDownProductWindows || ProductNavigation is null || WindowRoot is null)
        {
            return;
        }

        var highContrast = ThemeResourceLookup.IsHighContrastActive();
        var selectedItem = ProductNavigation.SelectedItem;
        var accentBrush = ResolveWindowThemeBrush("BrandAccentBrush");
        var onAccentBrush = ResolveWindowThemeBrush("BrandOnAccentBrush");
        var subtleOnAccent = ResolveWindowThemeBrush("BrandOnAccentSubtleBrush");

        foreach (var row in NavigationRows())
        {
            var isSelected = ReferenceEquals(row, selectedItem);
            if (row.Icon is FontIcon glyph)
            {
                if (highContrast)
                {
                    glyph.ClearValue(Control.ForegroundProperty);
                }
                else
                {
                    glyph.Foreground = isSelected ? onAccentBrush : accentBrush;
                }
            }
        }

        if (MeetingsNavItem is not null &&
            FindDescendantByTag<Border>(MeetingsNavItem, "BetaBadge") is { } betaBorder &&
            FindDescendant<TextBlock>(betaBorder) is { } betaText)
        {
            var meetingsSelected = ReferenceEquals(selectedItem, MeetingsNavItem);
            betaBorder.Background = meetingsSelected
                ? subtleOnAccent
                : ResolveWindowThemeBrush("BrandBetaChipBgBrush");
            betaText.Foreground = meetingsSelected
                ? onAccentBrush
                : ResolveWindowThemeBrush("BrandBetaChipFgBrush");
        }

        if (AiPolishNavItem is not null &&
            FindDescendantByTag<Border>(AiPolishNavItem, "SetupBadge") is { } setupBorder &&
            FindDescendant<TextBlock>(setupBorder) is { } setupText)
        {
            var readiness = GetCurrentPolishReadiness();
            var showSetup = _settings?.Preferences.Polish.Provider is { } provider &&
                provider != Core.Settings.PolishProvider.None &&
                !readiness.IsReady;
            setupBorder.Visibility = showSetup ? Visibility.Visible : Visibility.Collapsed;
            // Only the English word fits beside the row's name. In a longer language the chip is a mark that says
            // the word when pointed at or read aloud, so the name is not cut off.
            if (Loc.Language != "en")
            {
                setupText.Text = "!";
                AutomationProperties.SetName(setupText, Loc.T("Set up"));
                ToolTipService.SetToolTip(setupBorder, Loc.T("Set up"));
            }

            var polishSelected = ReferenceEquals(selectedItem, AiPolishNavItem);
            setupBorder.Background = polishSelected
                ? subtleOnAccent
                : ResolveWindowThemeBrush("BrandWarningSoftBrush");
            setupText.Foreground = polishSelected
                ? onAccentBrush
                : ResolveWindowThemeBrush("BrandWarningBrush");
        }
    }

    private void AttachNavBadgeTemplate(NavigationViewItem navItem, string resourceKey)
    {
        if (ProductNavigation?.Resources.TryGetValue(resourceKey, out var value) == true
            && value is DataTemplate template
            && FindStringContentPresenter(navItem) is { } presenter
            && !ReferenceEquals(presenter.ContentTemplate, template))
        {
            presenter.ContentTemplate = template;
        }
    }

    private static ContentPresenter? FindStringContentPresenter(DependencyObject? root)
    {
        if (root is null)
        {
            return null;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ContentPresenter presenter && presenter.Content is string)
            {
                return presenter;
            }

            if (FindStringContentPresenter(child) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    private static T? FindDescendantByTag<T>(DependencyObject? root, string tag) where T : FrameworkElement
    {
        if (root is null)
        {
            return null;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && string.Equals(match.Tag as string, tag, StringComparison.Ordinal))
            {
                return match;
            }

            if (FindDescendantByTag<T>(child, tag) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }
}
