using System.Runtime.InteropServices;
using EnviousWispr.App.Pages;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace EnviousWispr.App;

/// <summary>Sidebar settings search, Ctrl+F focus shortcut, target scrolling, and accent highlight ring.</summary>
public sealed partial class MainWindow
{
    private const double SearchHighlightPaddingPixels = 4;
    private const int SearchHighlightTickMilliseconds = 50;
    private const int SearchHighlightFadeStartTick = 24;
    private const int SearchHighlightTotalTicks = 32;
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
    private ScrollViewer? _highlightedSearchScrollViewer;
    private int _settingsSearchHighlightTick;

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
            : [new SearchSuggestionRow("No matching settings found", string.Empty, Entry: null)];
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

        var target = FindVisibleSearchElement(nameScopeRoot, entry.TargetElementName)
            ?? FindVisibleSearchElement(nameScopeRoot, entry.FallbackElementName)
            ?? FindVisibleSearchElement(MainContentGrid, entry.TargetElementName)
            ?? FindVisibleSearchElement(MainContentGrid, entry.FallbackElementName)
            ?? pageVisibilityElement;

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

        StartSettingsSearchHighlight(target, token);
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

        if (scopeRoot.FindName(elementName) is FrameworkElement found &&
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

    private void StartSettingsSearchHighlight(FrameworkElement target, long token)
    {
        StopSettingsSearchHighlight();
        if (_shuttingDownProductWindows || token != _settingsSearchToken)
        {
            return;
        }

        _highlightedSearchTarget = target;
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

        _settingsSearchHighlightTick++;
        if (_settingsSearchHighlightTick >= SearchHighlightTotalTicks)
        {
            StopSettingsSearchHighlight();
            return;
        }

        UpdateSettingsSearchHighlightBounds();
    }

    private void UpdateSettingsSearchHighlightBounds()
    {
        var target = _highlightedSearchTarget;
        if (target is null ||
            SettingsSearchHighlightCanvas is null ||
            SettingsSearchHighlightRing is null ||
            target.XamlRoot is null ||
            SettingsSearchHighlightCanvas.XamlRoot is null ||
            target.Visibility != Visibility.Visible ||
            target.ActualWidth <= 0 ||
            target.ActualHeight <= 0)
        {
            if (SettingsSearchHighlightRing is not null)
            {
                SettingsSearchHighlightRing.Visibility = Visibility.Collapsed;
            }

            return;
        }

        Point origin;
        try
        {
            origin = target.TransformToVisual(SettingsSearchHighlightCanvas).TransformPoint(new Point(0, 0));
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or ArgumentException)
        {
            SettingsSearchHighlightRing.Visibility = Visibility.Collapsed;
            return;
        }

        var centerY = origin.Y + (target.ActualHeight * 0.5);
        var canvasHeight = SettingsSearchHighlightCanvas.ActualHeight;
        if (canvasHeight > 0 && (centerY < 0 || centerY > canvasHeight))
        {
            SettingsSearchHighlightRing.Visibility = Visibility.Collapsed;
            return;
        }

        Canvas.SetLeft(SettingsSearchHighlightRing, origin.X - SearchHighlightPaddingPixels);
        Canvas.SetTop(SettingsSearchHighlightRing, origin.Y - SearchHighlightPaddingPixels);
        SettingsSearchHighlightRing.Width = target.ActualWidth + (SearchHighlightPaddingPixels * 2);
        SettingsSearchHighlightRing.Height = target.ActualHeight + (SearchHighlightPaddingPixels * 2);
        SettingsSearchHighlightRing.Visibility = Visibility.Visible;

        if (!_animationsEnabled || _settingsSearchHighlightTick <= SearchHighlightFadeStartTick)
        {
            SettingsSearchHighlightRing.Opacity = 1.0;
        }
        else
        {
            var fadeRange = Math.Max(1, SearchHighlightTotalTicks - SearchHighlightFadeStartTick);
            var remaining = Math.Max(0, SearchHighlightTotalTicks - _settingsSearchHighlightTick);
            SettingsSearchHighlightRing.Opacity = (double)remaining / fadeRange;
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
        _settingsSearchHighlightTick = 0;
        if (SettingsSearchHighlightRing is not null)
        {
            SettingsSearchHighlightRing.Opacity = 0;
            SettingsSearchHighlightRing.Visibility = Visibility.Collapsed;
        }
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
