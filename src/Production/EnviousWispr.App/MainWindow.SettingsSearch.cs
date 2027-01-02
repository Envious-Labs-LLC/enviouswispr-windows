using System.Runtime.InteropServices;
using EnviousWispr.App.Pages;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace EnviousWispr.App;

/// <summary>Sidebar settings search, Ctrl+F focus shortcut, target scrolling, and accent highlight ring.</summary>
public sealed partial class MainWindow
{
    private const double SearchHighlightPaddingPixels = 4;
    private const double SearchRevealHintGapPixels = 6;
    private const double SearchRevealHintMarginPixels = 8;
    private const int SearchHighlightTickMilliseconds = 50;
    private const int SearchHighlightFadeStartTick = 24;
    private const int SearchHighlightTotalTicks = 32;
    private const int SearchHintFadeStartTick = 52;
    private const int SearchHintTotalTicks = 64;
    private const int MaxSearchTargetLayoutRetries = 6;

    private sealed record PendingSettingsSearchNavigation(
        SettingsRoute Route,
        SettingsSearchEntry Entry,
        long Token);

    private long _settingsSearchToken;
    private PendingSettingsSearchNavigation? _pendingSettingsSearch;
    private FrameworkElement? _pendingSearchLoadElement;
    private RoutedEventHandler? _pendingSearchLoadHandler;
    private KeyEventHandler? _settingsSearchKeyDownHandler;
    private DispatcherTimer? _settingsSearchHighlightTimer;
    private FrameworkElement? _highlightedSearchTarget;
    private FrameworkElement? _highlightedSearchPageElement;
    private FrameworkElement? _highlightedSearchNameScopeRoot;
    private SettingsSearchEntry? _highlightedSearchEntry;
    private bool _highlightedSearchLandedOnTarget;
    private ScrollViewer? _highlightedSearchScrollViewer;
    private string? _activeSearchRevealHint;
    private int _settingsSearchHighlightTick;
    private int _settingsSearchHighlightTotalTicks = SearchHighlightTotalTicks;
    private int _settingsSearchHighlightFadeStartTick = SearchHighlightFadeStartTick;

    private void InitializeSettingsSearch()
    {
        if (SidebarSearchBox is null || _settingsSearchKeyDownHandler is not null)
        {
            return;
        }

        // WinUI AutoSuggestBox handles VirtualKey.Escape internally to close its popup without
        // clearing query text, so handledEventsToo ensures our Escape clear/unfocus runs reliably.
        _settingsSearchKeyDownHandler = SidebarSearchBox_KeyDown;
        SidebarSearchBox.AddHandler(UIElement.KeyDownEvent, _settingsSearchKeyDownHandler, handledEventsToo: true);
        SidebarSearchBox.Loaded += SidebarSearchBox_Loaded;
        if (ProductNavigation is not null)
        {
            ProductNavigation.SelectionChanged += OnSettingsSearchNavigationSelectionChanged;
        }
    }

    private bool _searchPopupSizedHooked;

    private void SidebarSearchBox_Loaded(object sender, RoutedEventArgs e)
    {
        EnsureSearchPopupSized();
    }

    private void EnsureSearchPopupSized()
    {
        if (SidebarSearchBox is null || _searchPopupSizedHooked)
        {
            return;
        }

        if (FindDescendantByName<Popup>(SidebarSearchBox, "SuggestionsPopup") is not { } popup)
        {
            return;
        }

        _searchPopupSizedHooked = true;
        ApplySearchPopupDimensions(popup);
        popup.Opened += (_, _) => ApplySearchPopupDimensions(popup);
    }

    private void ApplySearchPopupDimensions(Popup popup)
    {
        if (popup.Child is not FrameworkElement container)
        {
            return;
        }

        var desiredWidth = Math.Max(LayoutDouble("BrandSearchPopupWidth"), SidebarSearchBox.ActualWidth);
        container.MinWidth = desiredWidth;
        container.Width = desiredWidth;
        container.MaxWidth = LayoutDouble("BrandSearchPopupMaxWidth");
    }

    private static T? FindDescendantByName<T>(DependencyObject? root, string elementName) where T : FrameworkElement
    {
        if (root is null)
        {
            return null;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && string.Equals(match.Name, elementName, StringComparison.Ordinal))
            {
                return match;
            }

            if (FindDescendantByName<T>(child, elementName) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    private void OnSettingsSearchNavigationSelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        if (_isHandlingGuardedNavigation)
        {
            return;
        }

        StopSettingsSearchHighlight();
    }

    private sealed record SearchSuggestionRow(
        string DisplayName,
        string Subtitle,
        SettingsSearchEntry? Entry)
    {
        public Visibility SubtitleVisibility =>
            string.IsNullOrEmpty(Subtitle) ? Visibility.Collapsed : Visibility.Visible;

        public string AccessibleLabel =>
            string.IsNullOrEmpty(Subtitle) ? DisplayName : $"{DisplayName}, {Subtitle}";

        public override string ToString() => DisplayName;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML event handler")]
    private void SidebarSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        var query = sender.Text.Trim();
        EnsureSearchPopupSized();
        if (string.IsNullOrWhiteSpace(query))
        {
            sender.ItemsSource = null;
            return;
        }

        var matches = SettingsSearchCatalog.Search(query);
        sender.ItemsSource = matches.Count > 0
            ? matches
                .Select(match => new SearchSuggestionRow(
                    match.Entry.DisplayName,
                    match.Entry.SectionTitle,
                    match.Entry))
                .ToArray()
            : [new SearchSuggestionRow(Loc.T("No matching settings found"), string.Empty, Entry: null)];
    }

    private void SidebarSearchBox_QuerySubmitted(
        AutoSuggestBox sender,
        AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is SearchSuggestionRow chosenRow)
        {
            if (chosenRow.Entry is { } entry)
            {
                CommitSettingsSearchNavigation(sender, entry);
            }
            else
            {
                ClearSettingsSearchBox(sender);
            }

            return;
        }

        if (args.ChosenSuggestion is not null)
        {
            ClearSettingsSearchBox(sender);
            return;
        }

        var query = args.QueryText.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            return;
        }

        var topMatch = SettingsSearchCatalog.Search(query, maxResults: 1);
        if (topMatch.Count > 0)
        {
            CommitSettingsSearchNavigation(sender, topMatch[0].Entry);
        }
    }

    private void SidebarSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || sender is not AutoSuggestBox box)
        {
            return;
        }

        StopSettingsSearchHighlight();

        if (!string.IsNullOrEmpty(box.Text) || box.IsSuggestionListOpen || box.ItemsSource is not null)
        {
            ClearSettingsSearchBox(box);
            e.Handled = true;
            return;
        }

        if ((ProductNavigation?.SelectedItem as Control ?? HistoryNavItem)?.Focus(FocusState.Programmatic) == true ||
            ProductNavigation?.Focus(FocusState.Programmatic) == true)
        {
            e.Handled = true;
        }
    }

    private static void ClearSettingsSearchBox(AutoSuggestBox box)
    {
        box.Text = string.Empty;
        box.ItemsSource = null;
        box.IsSuggestionListOpen = false;
    }

    private void SettingsSearchAccelerator_Invoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_shuttingDownProductWindows ||
            OnboardingView?.Visibility == Visibility.Visible ||
            _capturingSlot is not null ||
            ShouldYieldSearchShortcutToFocusedElement())
        {
            return;
        }

        if (ProductNavigation is not null && !ProductNavigation.IsPaneOpen)
        {
            ProductNavigation.IsPaneOpen = true;
        }

        SidebarSearchBox.Focus(FocusState.Keyboard);
        if (FindDescendant<TextBox>(SidebarSearchBox) is { } innerBox)
        {
            innerBox.SelectAll();
        }

        args.Handled = true;
    }

    private void CommitSettingsSearchNavigation(AutoSuggestBox sender, SettingsSearchEntry entry)
    {
        var token = ++_settingsSearchToken;
        DetachPendingSearchLoadWaiter();
        StopSettingsSearchHighlight();
        ClearSettingsSearchBox(sender);

        // Defer scroll + highlight until NavigateCommittedRoute confirms the route change, so an
        // incomplete setup leave-guard dialog neither fires on the old page nor runs if canceled.
        _pendingSettingsSearch = new PendingSettingsSearchNavigation(
            SettingsRoute.Normalize(entry.PageTag, entry.TabKey),
            entry,
            token);
        OpenPage(entry.PageTag, entry.TabKey);
    }

    private void ClearPendingSettingsSearchNavigation()
    {
        _pendingSettingsSearch = null;
        ++_settingsSearchToken;
        DetachPendingSearchLoadWaiter();
    }

    private void CompletePendingSettingsSearchNavigation(SettingsRoute committedRoute)
    {
        var pending = _pendingSettingsSearch;
        _pendingSettingsSearch = null;
        if (pending is null ||
            pending.Route != committedRoute ||
            pending.Token != _settingsSearchToken ||
            _shuttingDownProductWindows)
        {
            return;
        }

        EnqueueSearchTargetAttempt(pending.Entry, pending.Token, MaxSearchTargetLayoutRetries);
    }

    private void EnqueueSearchTargetAttempt(SettingsSearchEntry entry, long token, int remainingAttempts)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_shuttingDownProductWindows || token != _settingsSearchToken)
            {
                return;
            }

            NavigateToSearchTarget(entry, token, remainingAttempts);
        });
    }

    private void DetachPendingSearchLoadWaiter()
    {
        if (_pendingSearchLoadElement is { } element && _pendingSearchLoadHandler is { } handler)
        {
            element.Loaded -= handler;
        }

        _pendingSearchLoadElement = null;
        _pendingSearchLoadHandler = null;
    }

    private void WaitForSearchElementLoadedAndRetry(
        FrameworkElement element,
        SettingsSearchEntry entry,
        long token,
        int remainingAttempts)
    {
        DetachPendingSearchLoadWaiter();
        if (_shuttingDownProductWindows || token != _settingsSearchToken)
        {
            return;
        }

        RoutedEventHandler handler = (_, _) =>
        {
            DetachPendingSearchLoadWaiter();
            if (_shuttingDownProductWindows || token != _settingsSearchToken)
            {
                return;
            }

            EnqueueSearchTargetAttempt(entry, token, remainingAttempts);
        };

        _pendingSearchLoadElement = element;
        _pendingSearchLoadHandler = handler;
        element.Loaded += handler;

        if (element.IsLoaded && element.XamlRoot is not null)
        {
            DetachPendingSearchLoadWaiter();
            EnqueueSearchTargetAttempt(entry, token, remainingAttempts);
        }
    }

    private void NavigateToSearchTarget(SettingsSearchEntry entry, long token, int remainingAttempts)
    {
        DetachPendingSearchLoadWaiter();
        if (_shuttingDownProductWindows || token != _settingsSearchToken)
        {
            return;
        }

        var (resolvedTag, _) = ResolvePageAndTab(entry.PageTag);
        var (pageVisibilityElement, nameScopeRoot) = ResolveSearchPageHost(resolvedTag);
        if (pageVisibilityElement is null ||
            pageVisibilityElement.Visibility != Visibility.Visible ||
            nameScopeRoot is null)
        {
            return;
        }

        // First materialization of a lazy UserControl (MeetingsPageView, SettingsPageView, etc.)
        // attaches asynchronously; wait for Loaded before resolving layout and BringIntoView.
        if (!nameScopeRoot.IsLoaded ||
            nameScopeRoot.XamlRoot is null ||
            !pageVisibilityElement.IsLoaded ||
            pageVisibilityElement.XamlRoot is null)
        {
            if (remainingAttempts > 0)
            {
                var waitHost = (!nameScopeRoot.IsLoaded || nameScopeRoot.XamlRoot is null)
                    ? nameScopeRoot
                    : pageVisibilityElement;
                WaitForSearchElementLoadedAndRetry(waitHost, entry, token, remainingAttempts - 1);
            }

            return;
        }

        var (target, matchedElementName, landedOnTarget) = ResolveVisibleSearchTarget(
            nameScopeRoot,
            pageVisibilityElement,
            entry);

        if (!target.IsLoaded || target.XamlRoot is null)
        {
            if (remainingAttempts > 0)
            {
                WaitForSearchElementLoadedAndRetry(target, entry, token, remainingAttempts - 1);
            }

            return;
        }

        var scrollViewer = FindAncestor<ScrollViewer>(target);
        if (target.ActualWidth <= 0 ||
            target.ActualHeight <= 0 ||
            (scrollViewer is not null && scrollViewer.ViewportHeight <= 0))
        {
            try
            {
                if (pageVisibilityElement.XamlRoot is not null &&
                    pageVisibilityElement.Visibility == Visibility.Visible)
                {
                    pageVisibilityElement.UpdateLayout();
                }
            }
            catch (COMException)
            {
            }

            if (target.ActualWidth <= 0 ||
                target.ActualHeight <= 0 ||
                (scrollViewer is not null && scrollViewer.ViewportHeight <= 0))
            {
                if (remainingAttempts > 0)
                {
                    EnqueueSearchTargetAttempt(entry, token, remainingAttempts - 1);
                }

                return;
            }
        }

        try
        {
            target.StartBringIntoView(new BringIntoViewOptions
            {
                AnimationDesired = _animationsEnabled,
                VerticalAlignmentRatio = 0.25,
            });
        }
        catch (COMException)
        {
        }

        if (target is Control focusable &&
            target is not TextBox &&
            target is not PasswordBox &&
            focusable.IsEnabled &&
            focusable.IsTabStop)
        {
            focusable.Focus(FocusState.Programmatic);
        }

        var revealHint = entry.ResolveRevealHint(matchedElementName, landedOnTarget);
        StartSettingsSearchHighlight(
            target,
            pageVisibilityElement,
            nameScopeRoot,
            entry,
            landedOnTarget,
            revealHint,
            token);
    }

    private (FrameworkElement Target, string? MatchedElementName, bool LandedOnTarget) ResolveVisibleSearchTarget(
        FrameworkElement nameScopeRoot,
        FrameworkElement pageVisibilityElement,
        SettingsSearchEntry entry)
    {
        var primary = FindVisibleSearchElement(nameScopeRoot, entry.TargetElementName)
            ?? FindVisibleSearchElement(MainContentGrid, entry.TargetElementName);
        if (primary is not null)
        {
            return (primary, entry.TargetElementName, true);
        }

        foreach (var step in entry.EnumerateFallbackSteps())
        {
            var fallback = FindVisibleSearchElement(nameScopeRoot, step.ElementName)
                ?? FindVisibleSearchElement(MainContentGrid, step.ElementName);
            if (fallback is not null)
            {
                return (fallback, step.ElementName, false);
            }
        }

        return (pageVisibilityElement, null, false);
    }

    private (FrameworkElement? VisibilityElement, FrameworkElement? NameScopeRoot) ResolveSearchPageHost(string resolvedTag) =>
        PageKeyForTag(resolvedTag) switch
        {
            WindowPageKey.Settings => (SettingsPage, _settingsPageView),
            WindowPageKey.Meetings => (MeetingsPage, _meetingsPageView),
            WindowPageKey.Dictionary => (DictionaryPage, _dictionaryPageView),
            WindowPageKey.Snippets => (SnippetsPage, _snippetsPageView),
            WindowPageKey.WhatsNew => (WhatsNewPage, _whatsNewPageView),
            WindowPageKey.History => (HistoryPage, MainContentGrid),
            _ => (null, null),
        };

    private static FrameworkElement? FindVisibleSearchElement(FrameworkElement? scopeRoot, string elementName)
    {
        if (scopeRoot is null || string.IsNullOrWhiteSpace(elementName))
        {
            return null;
        }

        var match = scopeRoot switch
        {
            Pages.SettingsPageView settingsPageView => settingsPageView.FindNamedInLoadedSections(elementName),
            // The Summaries tab has names of its own.
            Pages.MeetingsPageView meetings => meetings.FindName(elementName) ?? meetings.MeetingsPanelSummaries.FindName(elementName),
            _ => scopeRoot.FindName(elementName),
        };
        if (match is FrameworkElement found &&
            IsElementVisibleInTree(found, scopeRoot))
        {
            return found;
        }

        return null;
    }

    private static bool IsElementVisibleInTree(FrameworkElement element, FrameworkElement boundary)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement { Visibility: Visibility.Collapsed })
            {
                return false;
            }

            if (ReferenceEquals(current, boundary))
            {
                return true;
            }
        }

        return element.Visibility == Visibility.Visible;
    }

    private void StartSettingsSearchHighlight(
        FrameworkElement target,
        FrameworkElement pageVisibilityElement,
        FrameworkElement nameScopeRoot,
        SettingsSearchEntry entry,
        bool landedOnTarget,
        string? revealHint,
        long token)
    {
        StopSettingsSearchHighlight();
        if (_shuttingDownProductWindows || token != _settingsSearchToken)
        {
            return;
        }

        _highlightedSearchTarget = target;
        _highlightedSearchPageElement = pageVisibilityElement;
        _highlightedSearchNameScopeRoot = nameScopeRoot;
        _highlightedSearchEntry = entry;
        _highlightedSearchLandedOnTarget = landedOnTarget;
        _activeSearchRevealHint = string.IsNullOrWhiteSpace(revealHint) ? null : revealHint;
        var hasRevealHint = _activeSearchRevealHint is not null;
        _settingsSearchHighlightTotalTicks = hasRevealHint ? SearchHintTotalTicks : SearchHighlightTotalTicks;
        _settingsSearchHighlightFadeStartTick = hasRevealHint ? SearchHintFadeStartTick : SearchHighlightFadeStartTick;

        if (SettingsSearchRevealHintBanner is not null && SettingsSearchRevealHintText is not null)
        {
            if (_activeSearchRevealHint is not null)
            {
                SettingsSearchRevealHintBanner.Visibility = Visibility.Visible;
                SetLiveText(SettingsSearchRevealHintText, _activeSearchRevealHint);
            }
            else
            {
                SettingsSearchRevealHintBanner.Opacity = 0;
                SettingsSearchRevealHintBanner.Visibility = Visibility.Collapsed;
                SetLiveText(SettingsSearchRevealHintText, string.Empty);
            }
        }

        _highlightedSearchScrollViewer = FindAncestor<ScrollViewer>(target);
        if (_highlightedSearchScrollViewer is not null)
        {
            _highlightedSearchScrollViewer.ViewChanged += OnSearchHighlightScrollChanged;
        }

        _settingsSearchHighlightTick = 0;
        UpdateSettingsSearchHighlightBounds();

        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(SearchHighlightTickMilliseconds),
        };
        timer.Tick += (s, args) => OnSettingsSearchHighlightTick(token);
        _settingsSearchHighlightTimer = timer;
        timer.Start();
    }

    private void OnSearchHighlightScrollChanged(object? sender, ScrollViewerViewChangedEventArgs e) =>
        UpdateSettingsSearchHighlightBounds();

    private void OnSettingsSearchHighlightTick(long token)
    {
        if (_shuttingDownProductWindows || token != _settingsSearchToken)
        {
            StopSettingsSearchHighlight();
            return;
        }

        if (_highlightedSearchTarget is not { } target ||
            _highlightedSearchPageElement is not { Visibility: Visibility.Visible } pageElement ||
            !IsElementVisibleInTree(target, pageElement))
        {
            StopSettingsSearchHighlight();
            return;
        }

        if (TryPromoteRevealedFallbackTarget(pageElement))
        {
            return;
        }

        _settingsSearchHighlightTick++;
        if (_settingsSearchHighlightTick >= _settingsSearchHighlightTotalTicks)
        {
            StopSettingsSearchHighlight();
            return;
        }

        UpdateSettingsSearchHighlightBounds();
    }

    private bool TryPromoteRevealedFallbackTarget(FrameworkElement pageElement)
    {
        if (_highlightedSearchLandedOnTarget ||
            _highlightedSearchEntry is not { } entry ||
            _highlightedSearchNameScopeRoot is not { } nameScopeRoot)
        {
            return false;
        }

        var revealed = FindVisibleSearchElement(nameScopeRoot, entry.TargetElementName)
            ?? FindVisibleSearchElement(MainContentGrid, entry.TargetElementName);
        if (revealed is null)
        {
            return false;
        }

        DismissRevealHintBanner();
        if (revealed.XamlRoot is null || revealed.ActualWidth <= 0 || revealed.ActualHeight <= 0)
        {
            return false;
        }

        _highlightedSearchLandedOnTarget = true;
        _highlightedSearchTarget = revealed;
        if (_highlightedSearchScrollViewer is { } oldScrollViewer)
        {
            oldScrollViewer.ViewChanged -= OnSearchHighlightScrollChanged;
        }

        _highlightedSearchScrollViewer = FindAncestor<ScrollViewer>(revealed);
        if (_highlightedSearchScrollViewer is not null)
        {
            _highlightedSearchScrollViewer.ViewChanged += OnSearchHighlightScrollChanged;
        }

        _settingsSearchHighlightTick = 0;
        _settingsSearchHighlightTotalTicks = SearchHighlightTotalTicks;
        _settingsSearchHighlightFadeStartTick = SearchHighlightFadeStartTick;

        try
        {
            revealed.StartBringIntoView(new BringIntoViewOptions
            {
                AnimationDesired = _animationsEnabled,
                VerticalAlignmentRatio = 0.25,
            });
        }
        catch (COMException)
        {
        }

        UpdateSettingsSearchHighlightBounds();
        return IsElementVisibleInTree(revealed, pageElement);
    }

    private void DismissRevealHintBanner()
    {
        _activeSearchRevealHint = null;
        if (SettingsSearchRevealHintBanner is not null)
        {
            SettingsSearchRevealHintBanner.Opacity = 0;
            SettingsSearchRevealHintBanner.Visibility = Visibility.Collapsed;
        }

        if (SettingsSearchRevealHintText is not null)
        {
            SetLiveText(SettingsSearchRevealHintText, string.Empty);
        }
    }

    private void UpdateSettingsSearchHighlightBounds()
    {
        var target = _highlightedSearchTarget;
        var pageElement = _highlightedSearchPageElement;
        if (target is null ||
            pageElement is null ||
            SettingsSearchHighlightCanvas is null ||
            SettingsSearchHighlightRing is null ||
            target.XamlRoot is null ||
            SettingsSearchHighlightCanvas.XamlRoot is null ||
            pageElement.Visibility != Visibility.Visible ||
            !IsElementVisibleInTree(target, pageElement) ||
            target.ActualWidth <= 0 ||
            target.ActualHeight <= 0)
        {
            HideSettingsSearchOverlayVisuals();
            return;
        }

        Point origin;
        try
        {
            origin = target.TransformToVisual(SettingsSearchHighlightCanvas).TransformPoint(new Point(0, 0));
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or ArgumentException)
        {
            HideSettingsSearchOverlayVisuals();
            return;
        }

        var centerY = origin.Y + (target.ActualHeight * 0.5);
        var canvasWidth = SettingsSearchHighlightCanvas.ActualWidth;
        var canvasHeight = SettingsSearchHighlightCanvas.ActualHeight;
        if (canvasHeight > 0 && (centerY < 0 || centerY > canvasHeight))
        {
            HideSettingsSearchOverlayVisuals();
            return;
        }

        var ringLeft = origin.X - SearchHighlightPaddingPixels;
        var ringTop = origin.Y - SearchHighlightPaddingPixels;
        var ringWidth = target.ActualWidth + (SearchHighlightPaddingPixels * 2);
        var ringHeight = target.ActualHeight + (SearchHighlightPaddingPixels * 2);

        Canvas.SetLeft(SettingsSearchHighlightRing, ringLeft);
        Canvas.SetTop(SettingsSearchHighlightRing, ringTop);
        SettingsSearchHighlightRing.Width = ringWidth;
        SettingsSearchHighlightRing.Height = ringHeight;
        SettingsSearchHighlightRing.Visibility = Visibility.Visible;

        double opacity;
        if (!_animationsEnabled || _settingsSearchHighlightTick <= _settingsSearchHighlightFadeStartTick)
        {
            opacity = 1.0;
        }
        else
        {
            var fadeRange = Math.Max(1, _settingsSearchHighlightTotalTicks - _settingsSearchHighlightFadeStartTick);
            var remaining = Math.Max(0, _settingsSearchHighlightTotalTicks - _settingsSearchHighlightTick);
            opacity = (double)remaining / fadeRange;
        }

        SettingsSearchHighlightRing.Opacity = opacity;
        PositionSearchRevealHintBanner(ringLeft, ringTop, ringHeight, canvasWidth, canvasHeight, opacity);
    }

    private void PositionSearchRevealHintBanner(
        double ringLeft,
        double ringTop,
        double ringHeight,
        double canvasWidth,
        double canvasHeight,
        double opacity)
    {
        if (SettingsSearchRevealHintBanner is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_activeSearchRevealHint))
        {
            SettingsSearchRevealHintBanner.Opacity = 0;
            SettingsSearchRevealHintBanner.Visibility = Visibility.Collapsed;
            return;
        }

        SettingsSearchRevealHintBanner.Visibility = Visibility.Visible;
        var bannerWidth = SettingsSearchRevealHintBanner.ActualWidth;
        var bannerHeight = SettingsSearchRevealHintBanner.ActualHeight;
        if (bannerWidth <= 0 || bannerHeight <= 0)
        {
            var maxBannerWidth = double.IsFinite(SettingsSearchRevealHintBanner.MaxWidth)
                ? SettingsSearchRevealHintBanner.MaxWidth
                : 440.0;
            var availableWidth = canvasWidth > (SearchRevealHintMarginPixels * 2)
                ? Math.Min(canvasWidth - (SearchRevealHintMarginPixels * 2), maxBannerWidth)
                : maxBannerWidth;
            var availableHeight = canvasHeight > 0 ? canvasHeight : 400.0;
            SettingsSearchRevealHintBanner.Measure(new Size(availableWidth, availableHeight));
            bannerWidth = SettingsSearchRevealHintBanner.DesiredSize.Width;
            bannerHeight = SettingsSearchRevealHintBanner.DesiredSize.Height;
        }

        var maxLeft = canvasWidth > 0
            ? Math.Max(SearchRevealHintMarginPixels, canvasWidth - bannerWidth - SearchRevealHintMarginPixels)
            : Math.Max(SearchRevealHintMarginPixels, ringLeft);
        var hintLeft = Math.Clamp(ringLeft, SearchRevealHintMarginPixels, maxLeft);

        var belowTop = ringTop + ringHeight + SearchRevealHintGapPixels;
        var aboveTop = ringTop - bannerHeight - SearchRevealHintGapPixels;
        double hintTop;
        if (canvasHeight <= 0 || belowTop + bannerHeight <= canvasHeight - SearchRevealHintMarginPixels)
        {
            hintTop = belowTop;
        }
        else if (aboveTop >= SearchRevealHintMarginPixels)
        {
            hintTop = aboveTop;
        }
        else
        {
            var maxTop = Math.Max(
                SearchRevealHintMarginPixels,
                canvasHeight - bannerHeight - SearchRevealHintMarginPixels);
            hintTop = Math.Clamp(belowTop, SearchRevealHintMarginPixels, maxTop);
        }

        Canvas.SetLeft(SettingsSearchRevealHintBanner, hintLeft);
        Canvas.SetTop(SettingsSearchRevealHintBanner, hintTop);
        SettingsSearchRevealHintBanner.Opacity = opacity;
    }

    private void HideSettingsSearchOverlayVisuals()
    {
        if (SettingsSearchHighlightRing is not null)
        {
            SettingsSearchHighlightRing.Visibility = Visibility.Collapsed;
        }

        if (SettingsSearchRevealHintBanner is not null)
        {
            SettingsSearchRevealHintBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void StopSettingsSearchHighlight()
    {
        if (_settingsSearchHighlightTimer is { } timer)
        {
            _settingsSearchHighlightTimer = null;
            timer.Stop();
        }

        if (_highlightedSearchScrollViewer is { } scrollViewer)
        {
            _highlightedSearchScrollViewer = null;
            scrollViewer.ViewChanged -= OnSearchHighlightScrollChanged;
        }

        _highlightedSearchTarget = null;
        _highlightedSearchPageElement = null;
        _highlightedSearchNameScopeRoot = null;
        _highlightedSearchEntry = null;
        _highlightedSearchLandedOnTarget = false;
        _settingsSearchHighlightTick = 0;
        _settingsSearchHighlightTotalTicks = SearchHighlightTotalTicks;
        _settingsSearchHighlightFadeStartTick = SearchHighlightFadeStartTick;

        if (SettingsSearchHighlightRing is not null)
        {
            SettingsSearchHighlightRing.Opacity = 0;
            SettingsSearchHighlightRing.Visibility = Visibility.Collapsed;
        }

        DismissRevealHintBanner();
    }

    private bool ShouldYieldSearchShortcutToFocusedElement()
    {
        if (Content?.XamlRoot is not { } xamlRoot)
        {
            return false;
        }

        if (FocusManager.GetFocusedElement(xamlRoot) is not DependencyObject node)
        {
            return false;
        }

        if (IsDescendantOrSelf(node, SidebarSearchBox))
        {
            return false;
        }

        return node is TextBox or PasswordBox or RichEditBox
            || FindAncestor<TextBox>(node) is not null
            || FindAncestor<PasswordBox>(node) is not null;
    }

    private static bool IsDescendantOrSelf(DependencyObject candidate, DependencyObject root)
    {
        for (DependencyObject? current = candidate; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, root))
            {
                return true;
            }
        }

        return false;
    }

    private static T? FindAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        for (var current = start; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }
}
