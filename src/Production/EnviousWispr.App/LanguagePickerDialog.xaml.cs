using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace EnviousWispr.App;

public sealed record LanguagePickerOption(
    string Code,
    string DisplayTitle,
    string Subtitle,
    bool IsSelected)
{
    public Visibility SelectedVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;

    public string AccessibilityLabel => IsSelected
        ? Loc.Format("{0}, {1}, Selected", DisplayTitle, Subtitle)
        : $"{DisplayTitle}, {Subtitle}";

    public override string ToString() => DisplayTitle;
}

public sealed partial class LanguagePickerDialog : ContentDialog
{
    private readonly FinalAsrEngine _engine;
    private readonly Func<FinalAsrEngine, bool>? _isInstalled;
    private LanguageEntry? _needsModelEntry;
    private FinalAsrEngine? _needsModelChoice;
    private readonly string? _selectedEntryCode;
    private readonly bool _isAutomaticSelected;
    private readonly IReadOnlyList<LanguageEntry> _recentEntries;
    private LanguagePickerOption[] _visibleOptions = [];
    private bool _dialogOpened;
    private bool _hasScrolledInitialSelection;
    private bool _initialScrollQueued;
    private int _initialScrollAttempts;

    public LanguagePickerDialog(
        FinalAsrEngine engine,
        string? currentStoredCode,
        EnglishSpelling currentSpelling,
        IReadOnlyList<string>? recentCodes,
        Func<FinalAsrEngine, bool>? isInstalled = null)
    {
        InitializeComponent();
        _engine = engine;
        _isInstalled = isInstalled;
        var selected = LanguageCatalog.ResolveSelection(currentStoredCode, currentSpelling);
        _selectedEntryCode = selected?.Code;
        _isAutomaticSelected = selected is null;
        _recentEntries = LanguageCatalog.ResolveRecentEntries(recentCodes, engine);
        RecentListView.ContainerContentChanging += LanguageListView_ContainerContentChanging;
        AllLanguagesListView.ContainerContentChanging += LanguageListView_ContainerContentChanging;
        AllLanguagesListView.Loaded += AllLanguagesListView_Loaded;
        AllLanguagesListView.LayoutUpdated += AllLanguagesListView_LayoutUpdated;
        Closed += LanguagePickerDialog_Closed;

        ScopeText.Text = engine switch
        {
            FinalAsrEngine.Parakeet => Loc.T("Parakeet supports 25 European languages with script pinning, or use Automatic detection."),
            FinalAsrEngine.Whisper => Loc.T("Whisper supports 99+ languages, or use Automatic detection."),
            FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => Loc.T("Cohere supports 14 languages, or use Automatic detection. Other languages may be transcribed incorrectly."),
        };
        AutomaticCheckIcon.Visibility = _isAutomaticSelected ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(
            AutomaticOptionButton,
            _isAutomaticSelected ? Loc.T("Selected") : string.Empty);

        RefreshOptions(string.Empty);
    }

    public string? SelectedPickerCode { get; private set; }

    /// <summary>A model on this PC that knows the picked language, to switch to.</summary>
    internal FinalAsrEngine? UseModel { get; private set; }

    /// <summary>The person asked to see the models.</summary>
    internal bool SeeModels { get; private set; }

    /// <summary>A searched language the model in use does not know, and who does.</summary>
    private void ShowNeedsModel(string query)
    {
        var entry = _isInstalled is null ? null : LanguageCatalog.SearchNeedsAnotherModel(_engine, query);
        NeedsModelPanel.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
        _needsModelEntry = entry;
        if (entry is null)
        {
            return;
        }

        var knowing = SpeechModels.All
            .Where(model => model.Engine != _engine && LanguageCatalog.IsSupported(model.Engine, entry.LockCode))
            .ToArray();
        var onPc = knowing.FirstOrDefault(model => _isInstalled!(model.Engine));
        _needsModelChoice = onPc?.Engine;
        var inUse = SpeechModels.All.First(model => model.Engine == _engine).Name;
        var asked = LanguageScreenNames.InSentence(entry.Code, entry.DisplayName);
        NeedsModelText.Text = onPc is not null
            ? Loc.Format("{0} does not know {1}. {2} does, and it is on this PC.", inUse, asked, onPc.Name)
            : knowing.Length == 1
                ? Loc.Format("{0} does not know {1}. {2} does.", inUse, asked, knowing[0].Name)
                : Loc.Format("{0} does not know {1}. {2} do.", inUse, asked, string.Join(", ", knowing.Select(model => model.Name)));
        NeedsModelButton.Content = onPc is null ? Loc.T("See models") : Loc.Format("Use {0}", onPc.Name);
    }

    private void NeedsModelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_needsModelEntry is not { } entry)
        {
            return;
        }

        if (_needsModelChoice is { } model)
        {
            UseModel = model;
            SelectAndClose(entry.Code);
            return;
        }

        SeeModels = true;
        Hide();
    }

    private void LanguagePickerDialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _dialogOpened = true;
        SearchBox.Focus(FocusState.Programmatic);
        ScheduleInitialLanguageScroll();
    }

    private void LanguagePickerDialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _hasScrolledInitialSelection = true;
        DetachInitialScrollHandlers();
    }

    private void AllLanguagesListView_Loaded(object sender, RoutedEventArgs e)
    {
        if (_dialogOpened && !_hasScrolledInitialSelection)
        {
            ScheduleInitialLanguageScroll();
        }
    }

    private void AllLanguagesListView_LayoutUpdated(object? sender, object e)
    {
        if (_dialogOpened && !_hasScrolledInitialSelection)
        {
            ScheduleInitialLanguageScroll();
        }
    }

    private void ScheduleInitialLanguageScroll()
    {
        if (_hasScrolledInitialSelection || _initialScrollQueued)
        {
            return;
        }

        if (_isAutomaticSelected || string.IsNullOrEmpty(_selectedEntryCode))
        {
            _hasScrolledInitialSelection = true;
            DetachInitialScrollHandlers();
            return;
        }

        if (DispatcherQueue is null)
        {
            return;
        }

        _initialScrollQueued = true;
        if (!DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            RunQueuedInitialLanguageScroll))
        {
            _initialScrollQueued = false;
        }
    }

    private void RunQueuedInitialLanguageScroll()
    {
        _initialScrollQueued = false;
        TryScrollSelectedLanguageIntoView();
    }

    private void TryScrollSelectedLanguageIntoView()
    {
        if (_hasScrolledInitialSelection)
        {
            return;
        }

        if (_isAutomaticSelected ||
            string.IsNullOrEmpty(_selectedEntryCode) ||
            !string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            _hasScrolledInitialSelection = true;
            DetachInitialScrollHandlers();
            return;
        }

        if (!AllLanguagesListView.IsLoaded || AllLanguagesListView.ActualHeight <= 0)
        {
            return;
        }

        var selected = Array.Find(
            _visibleOptions,
            option => string.Equals(option.Code, _selectedEntryCode, StringComparison.Ordinal));
        if (selected is null)
        {
            _hasScrolledInitialSelection = true;
            DetachInitialScrollHandlers();
            return;
        }

        AllLanguagesListView.UpdateLayout();
        var scrollViewer = FindDescendantScrollViewer(AllLanguagesListView);
        if (scrollViewer is null ||
            scrollViewer.ViewportHeight <= 0 ||
            (_visibleOptions.Length > 6 && scrollViewer.ScrollableHeight <= 0))
        {
            QueueNextScrollAttempt();
            return;
        }

        AllLanguagesListView.ScrollIntoView(selected, ScrollIntoViewAlignment.Leading);
        AllLanguagesListView.UpdateLayout();

        if (AllLanguagesListView.ContainerFromItem(selected) is null && _visibleOptions.Length > 0)
        {
            var selectedIndex = Array.IndexOf(_visibleOptions, selected);
            if (selectedIndex >= 0 && scrollViewer.ExtentHeight > 0)
            {
                var estimatedOffset = Math.Clamp(
                    (selectedIndex / (double)_visibleOptions.Length) * scrollViewer.ExtentHeight,
                    0,
                    scrollViewer.ScrollableHeight);
                _ = scrollViewer.ChangeView(null, estimatedOffset, null, disableAnimation: true);
                AllLanguagesListView.UpdateLayout();
                AllLanguagesListView.ScrollIntoView(selected, ScrollIntoViewAlignment.Leading);
                AllLanguagesListView.UpdateLayout();
            }
        }

        if (AllLanguagesListView.ContainerFromItem(selected) is FrameworkElement container)
        {
            var relativeY = container.TransformToVisual(AllLanguagesListView).TransformPoint(new Point(0, 0)).Y;
            if (relativeY < 0 || relativeY > AllLanguagesListView.ActualHeight - Math.Max(1, container.ActualHeight))
            {
                var targetOffset = Math.Clamp(
                    scrollViewer.VerticalOffset + relativeY,
                    0,
                    scrollViewer.ScrollableHeight);
                _ = scrollViewer.ChangeView(null, targetOffset, null, disableAnimation: true);
                AllLanguagesListView.UpdateLayout();
            }

            _hasScrolledInitialSelection = true;
            DetachInitialScrollHandlers();
            return;
        }

        QueueNextScrollAttempt();
    }

    private void QueueNextScrollAttempt()
    {
        if (_initialScrollAttempts >= 6)
        {
            _hasScrolledInitialSelection = true;
            DetachInitialScrollHandlers();
            return;
        }

        _initialScrollAttempts++;
        ScheduleInitialLanguageScroll();
    }

    private void DetachInitialScrollHandlers()
    {
        AllLanguagesListView.Loaded -= AllLanguagesListView_Loaded;
        AllLanguagesListView.LayoutUpdated -= AllLanguagesListView_LayoutUpdated;
    }

    private static ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer)
            {
                return viewer;
            }

            if (FindDescendantScrollViewer(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            _hasScrolledInitialSelection = true;
            DetachInitialScrollHandlers();
        }

        RefreshOptions(SearchBox.Text);
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        if (_visibleOptions.Length == 1)
        {
            SelectAndClose(_visibleOptions[0].Code);
            e.Handled = true;
            return;
        }

        if (_visibleOptions.Length == 0 && AutomaticOptionButton.Visibility == Visibility.Visible)
        {
            SelectAndClose(LanguageCatalog.AutomaticCode);
            e.Handled = true;
        }
    }

    private void AutomaticOptionButton_Click(object sender, RoutedEventArgs e)
    {
        SelectAndClose(LanguageCatalog.AutomaticCode);
    }

    private void LanguageListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is LanguagePickerOption option)
        {
            SelectAndClose(option.Code);
        }
    }

    private static void LanguageListView_ContainerContentChanging(
        ListViewBase sender,
        ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is null || args.Item is not LanguagePickerOption option)
        {
            return;
        }

        AutomationProperties.SetName(args.ItemContainer, option.AccessibilityLabel);
        AutomationProperties.SetItemStatus(args.ItemContainer, option.IsSelected ? Loc.T("Selected") : string.Empty);
    }

    private void SelectAndClose(string pickerCode)
    {
        SelectedPickerCode = pickerCode;
        Hide();
    }

    private void RefreshOptions(string? query)
    {
        var trimmed = query?.Trim() ?? string.Empty;
        var isSearching = trimmed.Length > 0;

        var showAutomatic = !isSearching ||
            LanguageCatalog.AutomaticTitle.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
            LanguageScreenNames.MatchesAutomatic(trimmed) ||
            LanguageCatalog.AutomaticCode.Contains(trimmed, StringComparison.OrdinalIgnoreCase);
        AutomaticOptionButton.Visibility = showAutomatic ? Visibility.Visible : Visibility.Collapsed;

        var showRecent = !isSearching && _recentEntries.Count > 0;
        RecentSectionPanel.Visibility = showRecent ? Visibility.Visible : Visibility.Collapsed;
        RecentListView.ItemsSource = showRecent
            ? _recentEntries.Select(ToOption).ToArray()
            : Array.Empty<LanguagePickerOption>();

        var matches = LanguageScreenNames.InScreenOrder(LanguageCatalog.FilterEntries(_engine, trimmed))
            .Select(ToOption)
            .ToArray();
        _visibleOptions = matches;

        CatalogHeaderText.Text = isSearching
            ? Loc.T("MATCHING LANGUAGES")
            : _engine switch
            {
                FinalAsrEngine.Parakeet => Loc.T("EUROPEAN LANGUAGES (25)"),
                FinalAsrEngine.Whisper => Loc.T("ALL LANGUAGES"),
                FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => Loc.T("COHERE LANGUAGES (14)"),
            };

        AllLanguagesListView.ItemsSource = matches;
        ShowNeedsModel(trimmed);
        // An empty box would push the answer under the fold in a small window.
        CatalogSection.Visibility = matches.Length == 0 && _needsModelEntry is not null
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (matches.Length == 0)
        {
            AllLanguagesListView.Visibility = Visibility.Collapsed;
            EmptyStateText.Text = isSearching
                ? Loc.Format("No languages match \"{0}\".", trimmed)
                : Loc.T("No languages available.");
            EmptyStateText.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyStateText.Visibility = Visibility.Collapsed;
            AllLanguagesListView.Visibility = Visibility.Visible;
        }
    }

    private LanguagePickerOption ToOption(LanguageEntry entry) => new(
        entry.Code,
        LanguageScreenNames.InList(entry),
        entry.PickerSubtitle,
        !_isAutomaticSelected && string.Equals(entry.Code, _selectedEntryCode, StringComparison.Ordinal));
}
