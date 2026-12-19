using EnviousWispr.App.Controls;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages;

/// <summary>Standalone load-on-demand page for <see cref="DictionaryPage"/>.</summary>
public sealed partial class DictionaryPageView : UserControl
{
    internal const string PackSaveErrorMessage = "Couldn't save this pack change. Nothing was changed. Try again.";

    private readonly EnviousWispr.App.Collections.BulkObservableCollection<DictionaryWordRow> _dictionaryRows = new();
    private readonly EnviousWispr.App.Collections.BulkObservableCollection<PackWordRowItem> _packWordRows = new();
    private readonly Dictionary<string, PackCardControls> _packCards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _packAliasDrafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PackWordRowItem> _packRowItemsByCanonical = new(StringComparer.Ordinal);
    private readonly PackWordRowCallbacks _packWordCallbacks;
    private long _visibilityCallbackToken;
    private double[]? _wordFilterChipWidths;
    private int _lastWordFilterChipSplitIndex = -1;
    private CancellationTokenSource? _dictionaryRefreshCts;
    private int _dictionaryRefreshGeneration;
    private bool _dictionaryViewDirty;
    private (IReadOnlyList<CustomWordEntry> Source, DictionaryWordRow[] Rows)? _dictionaryRowCache;
    private string _wordFilterCategory = "all";
    private bool _isDictionaryMassEdit;
    private bool _showSelectedWordsOnly;
    private bool _isReconcilingDictionarySelection;
    private bool _isDetached;
    private readonly HashSet<string> _selectedWordIds = new(StringComparer.Ordinal);
    private IReadOnlyList<CustomWordEntry> _latestWords = Array.Empty<CustomWordEntry>();
    private bool _syncingVocabularyPacks;
    private string? _openPackId;
    private string _packWordFilter = "all";
    private IReadOnlyList<string> _enabledPackIds = Array.Empty<string>();
    private IReadOnlyDictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>> _packOverrides =
        VocabularyPacks.EmptyOverrides;

    public DictionaryPageView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        _packWordCallbacks = new PackWordRowCallbacks
        {
            SetWordEnabledAsync = HandlePackWordEnabledAsync,
            SetWordAliasesAsync = HandlePackWordAliasesAsync,
            RestoreWordAsync = HandlePackWordRestoreAsync,
            GetDraft = GetPackAliasDraft,
            SetDraft = SetPackAliasDraft,
        };
        InitializeComponent();
        DictionaryList.ItemsSource = _dictionaryRows;
        PackWordsList.ItemsSource = _packWordRows;
        PopulateHelpFaq(DictionaryHelpTopic.All);
        _dictionaryViewDirty = true;
        Visibility = DictionaryPage.Visibility;
        _visibilityCallbackToken = DictionaryPage.RegisterPropertyChangedCallback(
            VisibilityProperty,
            (_, _) => Visibility = DictionaryPage.Visibility);
    }

    internal MainWindow Host { get; }

    internal bool IsInactive => _isDetached || _visibilityCallbackToken == 0 || Host.IsClosing;

    internal void Detach()
    {
        if (_isDetached)
        {
            return;
        }

        _isDetached = true;
        if (_visibilityCallbackToken != 0)
        {
            DictionaryPage.UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _visibilityCallbackToken = 0;
        }

        InvalidatePendingRefresh();
        _isDictionaryMassEdit = false;
        _showSelectedWordsOnly = false;
        _selectedWordIds.Clear();
        _isReconcilingDictionarySelection = true;
        try
        {
            if (DictionaryList is not null)
            {
                if (DictionaryList.SelectionMode != ListViewSelectionMode.None)
                {
                    DictionaryList.SelectedItems.Clear();
                }

                DictionaryList.SelectionMode = ListViewSelectionMode.None;
            }
        }
        finally
        {
            _isReconcilingDictionarySelection = false;
        }

        _dictionaryRowCache = null;
        _dictionaryRows.Clear();
        ClosePackDetail();
        _packCards.Clear();
        VocabularyPacksList.Children.Clear();
    }

    internal void ApplyWords(IReadOnlyList<CustomWordEntry> allWords, bool isPageVisible)
    {
        if (_isDetached || Host.IsClosing)
        {
            return;
        }

        _latestWords = allWords;
        PruneSelectedWordIds(allWords);
        _dictionaryViewDirty = true;
        if (isPageVisible)
        {
            ScheduleRefresh(allWords, debounce: false);
            return;
        }

        InvalidatePendingRefresh();
        var wordUnit = allWords.Count == 1 ? "WORD" : "WORDS";
        WordCountText.Text = $"{allWords.Count} {wordUnit}";
        UpdateSelectionUi(allWords.Count);
    }

    internal void FlushPendingRefresh(IReadOnlyList<CustomWordEntry> allWords)
    {
        if (IsInactive)
        {
            return;
        }

        _latestWords = allWords;
        PruneSelectedWordIds(allWords);
        if (_dictionaryViewDirty)
        {
            ScheduleRefresh(allWords, debounce: false);
        }
    }

    internal CustomWordEntry[] GetSelectedWords() =>
        DictionaryList.SelectionMode == ListViewSelectionMode.None
            ? Array.Empty<CustomWordEntry>()
            : ResolveSelectedWords(
                DictionaryList.SelectedItems
                    .Select(item => item is DictionaryWordRow row ? row.Entry : item as CustomWordEntry)
                    .OfType<CustomWordEntry>()
                    .ToArray());

    private CustomWordEntry[] ResolveSelectedWords(CustomWordEntry[] visibleSelected)
    {
        if (!_isDictionaryMassEdit)
        {
            return visibleSelected;
        }

        if (_selectedWordIds.Count == 0)
        {
            return Array.Empty<CustomWordEntry>();
        }

        var source = _latestWords.Count > 0 ? _latestWords : Host.CurrentCustomWords;
        return DictionarySelectionPresentation.FilterSelectedWords(source, _selectedWordIds);
    }

    private void PruneSelectedWordIds(IReadOnlyList<CustomWordEntry> allWords)
    {
        if (_selectedWordIds.Count == 0)
        {
            return;
        }

        var pruned = DictionarySelectionPresentation.PruneSelectedIds(_selectedWordIds, allWords);
        _selectedWordIds.Clear();
        foreach (var id in pruned)
        {
            _selectedWordIds.Add(id);
        }

        if (_selectedWordIds.Count == 0)
        {
            _showSelectedWordsOnly = false;
        }
    }

    internal void UpdateSelectionUi(int totalWordCount)
    {
        if (IsInactive)
        {
            return;
        }

        if (RemoveWordButton is not null
            && SelectAllWordsButton is not null
            && WordSelectionCountText is not null
            && DictionaryList is not null
            && ExportWordsButton is not null)
        {
            var visibleSelected = DictionaryList.SelectionMode == ListViewSelectionMode.None
                ? 0
                : DictionaryList.SelectedItems.Count;
            var query = DictionarySearchBox?.Text?.Trim() ?? string.Empty;
            var narrowed = DictionarySelectionPresentation.IsNarrowed(_wordFilterCategory, query);
            var totalSelected = _isDictionaryMassEdit ? _selectedWordIds.Count : visibleSelected;
            var state = DictionarySelectionPresentation.Describe(
                totalSelected,
                Math.Min(visibleSelected, totalSelected),
                _dictionaryRows.Count,
                totalWordCount,
                narrowed,
                _showSelectedWordsOnly);

            if (_showSelectedWordsOnly && !state.IsShowSelectedActive)
            {
                _showSelectedWordsOnly = false;
            }

            RemoveWordButton.IsEnabled = state.CanDeleteSelected;
            SelectAllWordsButton.IsEnabled = state.CanSelectAll;
            SelectAllWordsButton.Content = state.SelectAllButtonText;

            if (ShowSelectedWordsButton is not null)
            {
                ShowSelectedWordsButton.Visibility = state.ShowSelectedToggleVisible
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                if (Application.Current.Resources[
                    state.IsShowSelectedActive ? "BrandQuietActiveButtonStyle" : "BrandQuietButtonStyle"] is Style toggleStyle)
                {
                    ShowSelectedWordsButton.Style = toggleStyle;
                }
            }

            ApplySearchAndFilterAvailability(state.AreSearchAndFiltersEnabled, state.SearchAndFiltersOpacity);

            MainWindow.SetLiveRegion(
                WordSelectionCountText,
                state.SelectionSummaryText,
                state.ShowSelectionSummary ? Visibility.Visible : Visibility.Collapsed);

            ExportWordsButton.IsEnabled = Host.CurrentUserWordCount > 0;
        }
    }

    private void ApplySearchAndFilterAvailability(bool enabled, double opacity)
    {
        if (DictionarySearchBox is not null)
        {
            DictionarySearchBox.IsEnabled = enabled;
            DictionarySearchBox.Opacity = opacity;
        }

        if (DictionarySearchClearButton is not null)
        {
            DictionarySearchClearButton.IsEnabled = enabled;
            DictionarySearchClearButton.Opacity = opacity;
        }

        if (WordFilterChipsContainer is not null)
        {
            WordFilterChipsContainer.Opacity = opacity;
        }

        Button?[] chips =
        [
            WordFilterAllChip,
            WordFilterGeneralChip,
            WordFilterPersonChip,
            WordFilterBrandChip,
            WordFilterAcronymChip,
            WordFilterDomainChip,
            WordFilterAutoLearnedChip,
        ];
        foreach (var chip in chips)
        {
            if (chip is not null)
            {
                chip.IsEnabled = enabled;
            }
        }
    }

    private void AddWordButton_Click(object sender, RoutedEventArgs e) => Host.AddWordButton_Click(sender, e);

    private void DictionaryEnabledToggle_Toggled(object sender, RoutedEventArgs e) => Host.DictionaryEnabledToggle_Toggled(sender, e);

    private void DictionarySearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (DictionarySearchClearButton is not null)
        {
            DictionarySearchClearButton.Visibility = string.IsNullOrWhiteSpace(DictionarySearchBox?.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if (_showSelectedWordsOnly)
        {
            return;
        }

        ScheduleRefresh(Host.CurrentCustomWords, debounce: true);
    }

    private void DictionarySearchClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (DictionarySearchBox is not null)
        {
            DictionarySearchBox.Text = string.Empty;
            DictionarySearchBox.Focus(FocusState.Programmatic);
        }
    }

    private void ClearDictionaryFiltersButton_Click(object sender, RoutedEventArgs e)
    {
        SelectWordFilterCategory("all", refreshList: false);
        if (DictionarySearchBox is not null && !string.IsNullOrEmpty(DictionarySearchBox.Text))
        {
            DictionarySearchBox.Text = string.Empty;
        }
        else
        {
            ScheduleRefresh(Host.CurrentCustomWords, debounce: false);
        }

        DictionarySearchBox?.Focus(FocusState.Programmatic);
    }

    private void DictionaryTab_Click(object sender, RoutedEventArgs e) => Host.DictionaryTab_Click(sender, e);

    private void EditWordRowButton_Click(object sender, RoutedEventArgs e) => Host.EditWordRowButton_Click(sender, e);

    private void ExportWordsButton_Click(object sender, RoutedEventArgs e) => Host.ExportWordsButton_Click(sender, e);

    private void FocusAddWordButton_Click(object sender, RoutedEventArgs e) => Host.FocusAddWordButton_Click(sender, e);

    private void ForgetLearnMemoryButton_Click(object sender, RoutedEventArgs e) => Host.ForgetLearnMemoryButton_Click(sender, e);

    private void GoToQuickAddKeybindButton_Click(object sender, RoutedEventArgs e) => Host.GoToQuickAddKeybindButton_Click(sender, e);

    private void GoToQuickAddTabButton_Click(object sender, RoutedEventArgs e) => Host.SelectDictionaryTab("quick-add");

    private void HelpFaqFilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        var topic = tag switch
        {
            "self-learning" => DictionaryHelpTopic.SelfLearning,
            "adding-words" => DictionaryHelpTopic.AddingWords,
            "general" => DictionaryHelpTopic.General,
            _ => DictionaryHelpTopic.All,
        };

        var active = (Style)Application.Current.Resources["BrandTabStripActiveButtonStyle"];
        var normal = (Style)Application.Current.Resources["BrandTabStripButtonStyle"];
        HelpFaqFilterAllChip.Style = topic == DictionaryHelpTopic.All ? active : normal;
        HelpFaqFilterSelfLearningChip.Style = topic == DictionaryHelpTopic.SelfLearning ? active : normal;
        HelpFaqFilterAddingWordsChip.Style = topic == DictionaryHelpTopic.AddingWords ? active : normal;
        HelpFaqFilterGeneralChip.Style = topic == DictionaryHelpTopic.General ? active : normal;
        PopulateHelpFaq(topic);
    }

    private void PopulateHelpFaq(DictionaryHelpTopic topic)
    {
        if (HelpFaqItemsHost is null)
        {
            return;
        }

        HelpFaqItemsHost.Children.Clear();
        var cardStyle = (Style)Application.Current.Resources["BrandSettingsCardStyle"];
        var titleStyle = (Style)Application.Current.Resources["BrandRowLabelStyle"];
        var answerStyle = (Style)Application.Current.Resources["BrandHelperStyle"];
        var spacing = MainWindow.LayoutDouble("BrandSpacingS");

        foreach (var question in DictionaryHelpCatalog.Filter(topic))
        {
            var chevron = new FontIcon
            {
                Glyph = "\uE70D",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var promptText = new TextBlock
            {
                Text = question.Prompt,
                Style = titleStyle,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var headerGrid = new Grid { ColumnSpacing = spacing };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.Children.Add(promptText);
            Grid.SetColumn(chevron, 1);
            headerGrid.Children.Add(chevron);

            var answerText = new TextBlock
            {
                Text = question.Answer,
                Style = answerStyle,
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed,
            };

            var toggleButton = new Button
            {
                Content = headerGrid,
                Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
            };
            AutomationProperties.SetName(toggleButton, question.Prompt);
            toggleButton.Click += (_, _) =>
            {
                var expand = answerText.Visibility != Visibility.Visible;
                answerText.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
                chevron.Glyph = expand ? "\uE70E" : "\uE70D";
            };

            var cardBody = new StackPanel { Spacing = spacing };
            cardBody.Children.Add(toggleButton);
            cardBody.Children.Add(answerText);

            HelpFaqItemsHost.Children.Add(new Border
            {
                Style = cardStyle,
                Padding = new Thickness(14, 12, 14, 12),
                Child = cardBody,
            });
        }
    }

    private void ImportWordsButton_Click(object sender, RoutedEventArgs e) => Host.ImportWordsButton_Click(sender, e);

    private void ListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsInactive)
        {
            return;
        }

        if (!_isReconcilingDictionarySelection && _isDictionaryMassEdit && DictionaryList.SelectionMode == ListViewSelectionMode.Multiple)
        {
            foreach (var added in e.AddedItems)
            {
                if (ExtractWordId(added) is { } id)
                {
                    _selectedWordIds.Add(id);
                }
            }

            foreach (var removed in e.RemovedItems)
            {
                if (ExtractWordId(removed) is { } id)
                {
                    _selectedWordIds.Remove(id);
                }
            }

            if (_showSelectedWordsOnly)
            {
                if (_selectedWordIds.Count == 0)
                {
                    _showSelectedWordsOnly = false;
                }

                Host.ListSelectionChanged(sender, e);
                if (e.AddedItems.Count > 0 || e.RemovedItems.Count > 0 || !_showSelectedWordsOnly)
                {
                    ScheduleRefresh(Host.CurrentCustomWords, debounce: false);
                }

                return;
            }
        }

        Host.ListSelectionChanged(sender, e);
    }

    private static string? ExtractWordId(object? item) =>
        item is DictionaryWordRow row ? row.Entry.Id : (item as CustomWordEntry)?.Id;

    private void ManageBlockedWordsButton_Click(object sender, RoutedEventArgs e) => Host.ManageBlockedWordsButton_Click(sender, e);

    private void ShowSelectedWordsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isDictionaryMassEdit)
        {
            return;
        }

        _showSelectedWordsOnly = !_showSelectedWordsOnly && _selectedWordIds.Count > 0;
        ScheduleRefresh(Host.CurrentCustomWords, debounce: false);
    }

    private void MassEditWordsToggle_Click(object sender, RoutedEventArgs e)
    {
        _isDictionaryMassEdit = !_isDictionaryMassEdit;
        _showSelectedWordsOnly = false;
        _selectedWordIds.Clear();
        _isReconcilingDictionarySelection = true;
        try
        {
            if (DictionaryList.SelectionMode != ListViewSelectionMode.None)
            {
                DictionaryList.SelectedItems.Clear();
            }

            DictionaryList.SelectionMode = _isDictionaryMassEdit
                ? ListViewSelectionMode.Multiple
                : ListViewSelectionMode.None;
        }
        finally
        {
            _isReconcilingDictionarySelection = false;
        }

        DictionaryMassEditBar.Visibility = _isDictionaryMassEdit ? Visibility.Visible : Visibility.Collapsed;
        MassEditWordsToggle.Style = (Style)Application.Current.Resources[
            _isDictionaryMassEdit ? "BrandQuietActiveButtonStyle" : "BrandQuietButtonStyle"];
        ScheduleRefresh(Host.CurrentCustomWords, debounce: false);
    }

    private void OpenAddWordDialogButton_Click(object sender, RoutedEventArgs e) => Host.OpenAddWordDialogButton_Click(sender, e);

    private void PasteWordsButton_Click(object sender, RoutedEventArgs e) => Host.PasteWordsButton_Click(sender, e);

    private void QuickAddSaveKindButton_Click(object sender, RoutedEventArgs e) => Host.QuickAddSaveKindButton_Click(sender, e);

    private void QuickAddStepsGrid_SizeChanged(object sender, SizeChangedEventArgs e) => Host.QuickAddStepsGrid_SizeChanged(sender, e);

    private void RemoveWordButton_Click(object sender, RoutedEventArgs e) => Host.RemoveWordButton_Click(sender, e);

    private void ReplacementBox_TextChanged(object sender, TextChangedEventArgs e) => Host.ReplacementBox_TextChanged(sender, e);

    private void SpokenFormBox_TextChanged(object sender, TextChangedEventArgs e) => Host.SpokenFormBox_TextChanged(sender, e);

    /// <summary>Selects every word, or clears the selection when they are all already chosen.</summary>
    private void SelectAllWordsButton_Click(object sender, RoutedEventArgs e)
    {
        if (DictionaryList.SelectionMode != ListViewSelectionMode.Multiple)
        {
            return;
        }

        var shownCount = DictionaryList.Items.Count;
        if (DictionaryList.SelectedItems.Count == shownCount && shownCount > 0)
        {
            foreach (var row in _dictionaryRows)
            {
                _selectedWordIds.Remove(row.Entry.Id);
            }

            _isReconcilingDictionarySelection = true;
            try
            {
                DictionaryList.SelectedItems.Clear();
            }
            finally
            {
                _isReconcilingDictionarySelection = false;
            }

            if (_showSelectedWordsOnly)
            {
                _showSelectedWordsOnly = _selectedWordIds.Count > 0;
                ScheduleRefresh(Host.CurrentCustomWords, debounce: false);
                return;
            }

            UpdateSelectionUi(Host.CurrentCustomWords.Count);
            return;
        }

        foreach (var row in _dictionaryRows)
        {
            _selectedWordIds.Add(row.Entry.Id);
        }

        _isReconcilingDictionarySelection = true;
        try
        {
            DictionaryList.SelectAll();
        }
        finally
        {
            _isReconcilingDictionarySelection = false;
        }

        UpdateSelectionUi(Host.CurrentCustomWords.Count);
    }

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);

    private void SettingsTabStrip_SizeChanged(object sender, SizeChangedEventArgs e) => Host.SettingsTabStrip_SizeChanged(sender, e);

    private void SuggestAliasesButton_Click(object sender, RoutedEventArgs e) => Host.SuggestAliasesButton_Click(sender, e);

    private void TurnOnDictionaryFromPausedBanner_Click(object sender, RoutedEventArgs e) => Host.TurnOnDictionaryFromPausedBanner_Click(sender, e);

    private void WordFilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            SelectWordFilterCategory(tag, refreshList: true);
        }
    }

    private void SelectWordFilterCategory(string tag, bool refreshList)
    {
        _wordFilterCategory = tag;
        var active = (Style)Application.Current.Resources["BrandTabStripActiveButtonStyle"];
        var normal = (Style)Application.Current.Resources["BrandTabStripButtonStyle"];
        WordFilterAllChip.Style = tag == "all" ? active : normal;
        WordFilterGeneralChip.Style = tag == "general" ? active : normal;
        WordFilterPersonChip.Style = tag == "person" ? active : normal;
        WordFilterBrandChip.Style = tag == "brand" ? active : normal;
        WordFilterAcronymChip.Style = tag == "acronym" ? active : normal;
        WordFilterDomainChip.Style = tag == "domain" ? active : normal;
        WordFilterAutoLearnedChip.Style = tag == "auto-learned" ? active : normal;
        if (refreshList && !_showSelectedWordsOnly)
        {
            ScheduleRefresh(Host.CurrentCustomWords, debounce: false);
        }
    }

    private void WordFilterChipsContainer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (WordFilterChipsPrimaryRow is null || WordFilterChipsOverflowRow is null || e.NewSize.Width <= 0)
        {
            return;
        }

        Button[] allChips =
        [
            WordFilterAllChip,
            WordFilterGeneralChip,
            WordFilterPersonChip,
            WordFilterBrandChip,
            WordFilterAcronymChip,
            WordFilterDomainChip,
            WordFilterAutoLearnedChip,
        ];
        if (allChips.Any(c => c is null))
        {
            return;
        }

        if (_wordFilterChipWidths is null || _wordFilterChipWidths.Length != allChips.Length)
        {
            _wordFilterChipWidths = new double[allChips.Length];
            for (var i = 0; i < allChips.Length; i++)
            {
                if (allChips[i].DesiredSize.Width <= 0)
                {
                    allChips[i].Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                }

                _wordFilterChipWidths[i] = Math.Max(64, allChips[i].DesiredSize.Width);
            }
        }

        var available = e.NewSize.Width;
        var spacing = MainWindow.LayoutDouble("BrandSpacingXs");
        var usedWidth = 0.0;
        var splitIndex = allChips.Length;
        for (var i = 0; i < allChips.Length; i++)
        {
            var chipWidth = _wordFilterChipWidths[i];
            var nextWidth = i == 0 ? chipWidth : usedWidth + spacing + chipWidth;
            if (nextWidth <= available)
            {
                usedWidth = nextWidth;
            }
            else
            {
                splitIndex = i;
                break;
            }
        }

        if (splitIndex == _lastWordFilterChipSplitIndex &&
            WordFilterChipsPrimaryRow.Children.Count == splitIndex &&
            WordFilterChipsOverflowRow.Children.Count == allChips.Length - splitIndex)
        {
            return;
        }

        _lastWordFilterChipSplitIndex = splitIndex;
        WordFilterChipsPrimaryRow.Children.Clear();
        WordFilterChipsOverflowRow.Children.Clear();
        for (var i = 0; i < allChips.Length; i++)
        {
            if (i < splitIndex)
            {
                WordFilterChipsPrimaryRow.Children.Add(allChips[i]);
            }
            else
            {
                WordFilterChipsOverflowRow.Children.Add(allChips[i]);
            }
        }

        WordFilterChipsOverflowRow.Visibility = WordFilterChipsOverflowRow.Children.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void WordListHeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e) => Host.WordListHeaderGrid_SizeChanged(sender, e);

    private void WordsFromAnotherAppButton_Click(object sender, RoutedEventArgs e) => Host.WordsFromAnotherAppButton_Click(sender, e);

    private void InvalidatePendingRefresh()
    {
        _dictionaryRefreshGeneration++;
        _dictionaryRefreshCts?.Cancel();
        _dictionaryRefreshCts?.Dispose();
        _dictionaryRefreshCts = null;
    }

    private void ScheduleRefresh(IReadOnlyList<CustomWordEntry> allWords, bool debounce)
    {
        if (IsInactive)
        {
            return;
        }

        _latestWords = allWords;
        PruneSelectedWordIds(allWords);
        InvalidatePendingRefresh();
        var cts = new CancellationTokenSource();
        _dictionaryRefreshCts = cts;
        var generation = _dictionaryRefreshGeneration;
        var cachedSnapshot = _dictionaryRowCache;
        var category = _wordFilterCategory;
        var query = DictionarySearchBox?.Text?.Trim() ?? string.Empty;
        var showSelectedOnly = _showSelectedWordsOnly && _selectedWordIds.Count > 0;
        var selectedIds = showSelectedOnly
            ? new HashSet<string>(_selectedWordIds, StringComparer.Ordinal)
            : null;

        if (!debounce && allWords.Count < 128)
        {
            var build = BuildFilteredDictionaryRows(allWords, category, query, showSelectedOnly, selectedIds, cachedSnapshot);
            _dictionaryRowCache = build.NextCache;
            ApplyFilteredDictionaryRows(build.Rows, allWords.Count);
            return;
        }

        _ = RefreshDictionaryAsync(allWords, category, query, showSelectedOnly, selectedIds, cachedSnapshot, debounce, generation, cts.Token);
    }

    private async Task RefreshDictionaryAsync(
        IReadOnlyList<CustomWordEntry> allWords,
        string category,
        string query,
        bool showSelectedOnly,
        HashSet<string>? selectedIds,
        (IReadOnlyList<CustomWordEntry> Source, DictionaryWordRow[] Rows)? cachedSnapshot,
        bool debounce,
        int generation,
        CancellationToken cancellationToken)
    {
        try
        {
            if (debounce)
            {
                await Task.Delay(150, cancellationToken).ConfigureAwait(true);
            }

            if (cancellationToken.IsCancellationRequested
                || generation != _dictionaryRefreshGeneration
                || _visibilityCallbackToken == 0
                || Host.IsClosing)
            {
                return;
            }

            var build = await Task.Run(
                () => BuildFilteredDictionaryRows(allWords, category, query, showSelectedOnly, selectedIds, cachedSnapshot),
                cancellationToken).ConfigureAwait(true);

            if (cancellationToken.IsCancellationRequested
                || generation != _dictionaryRefreshGeneration
                || _visibilityCallbackToken == 0
                || Host.IsClosing)
            {
                return;
            }

            _dictionaryRowCache = build.NextCache;
            ApplyFilteredDictionaryRows(build.Rows, allWords.Count);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static (DictionaryWordRow[] Rows, (IReadOnlyList<CustomWordEntry> Source, DictionaryWordRow[] Rows) NextCache) BuildFilteredDictionaryRows(
        IReadOnlyList<CustomWordEntry> allWords,
        string category,
        string query,
        bool showSelectedOnly,
        HashSet<string>? selectedIds,
        (IReadOnlyList<CustomWordEntry> Source, DictionaryWordRow[] Rows)? cachedSnapshot)
    {
        DictionaryWordRow[] allRows;
        (IReadOnlyList<CustomWordEntry> Source, DictionaryWordRow[] Rows) nextCache;
        if (cachedSnapshot is { Source: var cachedSource } && ReferenceEquals(cachedSource, allWords))
        {
            allRows = cachedSnapshot.Value.Rows;
            nextCache = cachedSnapshot.Value;
        }
        else
        {
            var sorted = allWords
                .OrderBy(entry => entry.Replacement, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(entry => entry.Id, StringComparer.Ordinal)
                .ToArray();
            allRows = new DictionaryWordRow[sorted.Length];
            for (var i = 0; i < sorted.Length; i++)
            {
                allRows[i] = new DictionaryWordRow(sorted[i]);
            }

            nextCache = (allWords, allRows);
        }

        if (showSelectedOnly && selectedIds is not null)
        {
            var selectedRows = new List<DictionaryWordRow>(selectedIds.Count);
            for (var i = 0; i < allRows.Length; i++)
            {
                if (selectedIds.Contains(allRows[i].Entry.Id))
                {
                    selectedRows.Add(allRows[i]);
                }
            }

            return (selectedRows.ToArray(), nextCache);
        }

        var noCategoryFilter = string.IsNullOrWhiteSpace(category) ||
            string.Equals(category, "all", StringComparison.OrdinalIgnoreCase);
        if (noCategoryFilter && string.IsNullOrEmpty(query))
        {
            return (allRows, nextCache);
        }

        var matching = VocabularyPresenter.FilterWords(allWords, category, query);
        if (matching.Count == 0)
        {
            return ([], nextCache);
        }

        if (matching.Count == allRows.Length)
        {
            return (allRows, nextCache);
        }

        var matchingSet = new HashSet<CustomWordEntry>(matching, ReferenceEqualityComparer.Instance);
        var result = new List<DictionaryWordRow>(matching.Count);
        for (var i = 0; i < allRows.Length; i++)
        {
            if (matchingSet.Contains(allRows[i].Entry))
            {
                result.Add(allRows[i]);
            }
        }

        return (result.ToArray(), nextCache);
    }

    private void ApplyFilteredDictionaryRows(DictionaryWordRow[] rows, int totalCount)
    {
        if (IsInactive)
        {
            return;
        }

        _dictionaryViewDirty = false;
        if (DictionaryList is not null)
        {
            _isReconcilingDictionarySelection = true;
            try
            {
                _dictionaryRows.Reconcile(rows, static (left, right) => ReferenceEquals(left, right) || Equals(left.Entry, right.Entry));
                if (DictionaryList.SelectionMode == ListViewSelectionMode.Multiple)
                {
                    SyncListViewSelectionFromSelectedIds();
                }
            }
            finally
            {
                _isReconcilingDictionarySelection = false;
            }

            var hasRows = rows.Length > 0;
            var noMatch = !hasRows && totalCount > 0;
            DictionaryList.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;
            if (DictionaryEmptyState is not null)
            {
                DictionaryEmptyState.Visibility = !hasRows && !noMatch ? Visibility.Visible : Visibility.Collapsed;
            }
            if (DictionaryNoMatchState is not null)
            {
                DictionaryNoMatchState.Visibility = noMatch ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        if (WordCountText is not null)
        {
            var wordUnit = totalCount == 1 ? "WORD" : "WORDS";
            WordCountText.Text = rows.Length == totalCount
                ? $"{totalCount} {wordUnit}"
                : $"Showing {rows.Length} of {totalCount} {wordUnit}";
        }

        UpdateSelectionUi(totalCount);
    }

    private void SyncListViewSelectionFromSelectedIds()
    {
        if (DictionaryList.SelectionMode != ListViewSelectionMode.Multiple)
        {
            return;
        }

        var desiredSet = _selectedWordIds;
        var currentSelected = DictionaryList.SelectedItems;
        for (var i = currentSelected.Count - 1; i >= 0; i--)
        {
            var id = ExtractWordId(currentSelected[i]);
            if (id is null || !desiredSet.Contains(id))
            {
                currentSelected.RemoveAt(i);
            }
        }

        if (desiredSet.Count == 0)
        {
            return;
        }

        var currentlySelectedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var selected in currentSelected)
        {
            if (ExtractWordId(selected) is { } id)
            {
                currentlySelectedIds.Add(id);
            }
        }

        foreach (var row in _dictionaryRows)
        {
            if (desiredSet.Contains(row.Entry.Id) && !currentlySelectedIds.Contains(row.Entry.Id))
            {
                currentSelected.Add(row);
            }
        }
    }

    internal void ApplyVocabularyPacks(
        IReadOnlyList<string> enabledPackIds,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>> packOverrides)
    {
        _enabledPackIds = enabledPackIds ?? Array.Empty<string>();
        _packOverrides = packOverrides ?? VocabularyPacks.EmptyOverrides;

        EnsurePackListCardsBuilt();
        SyncPackListCards();
        if (_openPackId is not null)
        {
            RefreshOpenPackDetail();
        }
    }

    internal void ClosePackDetail()
    {
        _openPackId = null;
        _packWordFilter = "all";
        _packAliasDrafts.Clear();
        _packRowItemsByCanonical.Clear();
        _packWordRows.Clear();

        if (PackSearchBox is not null && !string.IsNullOrEmpty(PackSearchBox.Text))
        {
            PackSearchBox.Text = string.Empty;
        }

        if (PackSearchClearButton is not null)
        {
            PackSearchClearButton.Visibility = Visibility.Collapsed;
        }

        ClearPackDetailError();
        if (PackDetailPanel is not null)
        {
            PackDetailPanel.Visibility = Visibility.Collapsed;
        }

        if (PackListScrollViewer is not null)
        {
            PackListScrollViewer.Visibility = Visibility.Visible;
        }
    }

    private void OpenPackDetail(VocabularyPack pack)
    {
        ClearPackListError();
        ClearPackDetailError();
        _openPackId = pack.Id;
        _packWordFilter = "all";
        _packAliasDrafts.Clear();
        _packRowItemsByCanonical.Clear();
        _packWordRows.Clear();

        PackSearchBox.Text = string.Empty;
        PackSearchBox.PlaceholderText = $"Search {pack.Name.ToLowerInvariant()} words or mishearings";
        AutomationProperties.SetName(PackSearchBox, $"Search {pack.Name} words or mishearings");
        PackSearchClearButton.Visibility = Visibility.Collapsed;

        PackListScrollViewer.Visibility = Visibility.Collapsed;
        PackDetailPanel.Visibility = Visibility.Visible;
        RefreshOpenPackDetail();
    }

    private void EnsurePackListCardsBuilt()
    {
        if (VocabularyPacksList.Children.Count == VocabularyPacks.All.Count
            && _packCards.Count == VocabularyPacks.All.Count)
        {
            return;
        }

        VocabularyPacksList.Children.Clear();
        _packCards.Clear();
        foreach (var pack in VocabularyPacks.All)
        {
            var card = BuildVocabularyPackCard(pack);
            VocabularyPacksList.Children.Add(card.Root);
            _packCards[pack.Id] = card;
        }
    }

    private void SyncPackListCards()
    {
        var enabledSet = new HashSet<string>(_enabledPackIds, StringComparer.OrdinalIgnoreCase);

        _syncingVocabularyPacks = true;
        try
        {
            foreach (var pack in VocabularyPacks.All)
            {
                if (!_packCards.TryGetValue(pack.Id, out var controls))
                {
                    continue;
                }

                controls.Toggle.IsOn = enabledSet.Contains(pack.Id);
                var editedCount = VocabularyPacks.CountEditedWords(pack, _packOverrides);
                controls.EditedBadge.Visibility = editedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                controls.EditedBadgeText.Text = $"{editedCount} edited";
            }
        }
        finally
        {
            _syncingVocabularyPacks = false;
        }
    }

    private PackCardControls BuildVocabularyPackCard(VocabularyPack pack)
    {
        var icon = new FontIcon
        {
            Glyph = pack.IconGlyph,
            Style = (Style)Application.Current.Resources["BrandSectionEyebrowGlyphStyle"],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var iconTile = new Border
        {
            Width = 36,
            Height = 36,
            Margin = new Thickness(0, 2, 0, 0),
            Style = (Style)Application.Current.Resources["BrandIconTileStyle"],
            VerticalAlignment = VerticalAlignment.Top,
            Child = icon,
        };

        var titleText = new TextBlock
        {
            Text = pack.Name,
            Style = (Style)Application.Current.Resources["BrandRowLabelStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        var editedBadgeText = new TextBlock
        {
            Style = (Style)Application.Current.Resources["BrandWarningChipTextStyle"],
            Text = "0 edited",
        };
        var editedBadge = new Border
        {
            Style = (Style)Application.Current.Resources["BrandWarningChipStyle"],
            Padding = new Thickness(8, 2, 8, 2),
            Visibility = Visibility.Collapsed,
            Child = editedBadgeText,
        };
        var titleCluster = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleText, editedBadge },
        };

        var seeAllButton = new Button
        {
            Content = "View words",
            Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
            Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(seeAllButton, $"View words in {pack.Name}");
        seeAllButton.Click += (_, _) => OpenPackDetail(pack);

        var toggle = new ToggleSwitch
        {
            Style = (Style)Application.Current.Resources["BrandToggleSwitchStyle"],
            OnContent = string.Empty,
            OffContent = string.Empty,
            MinWidth = 0,
            Tag = pack.Id,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetLabeledBy(toggle, titleText);
        AutomationProperties.SetHelpText(toggle, pack.Description);
        toggle.Toggled += async (_, _) =>
        {
            if (_syncingVocabularyPacks)
            {
                return;
            }

            var enabled = toggle.IsOn;
            var saveResult = await Host.SetVocabularyPackEnabledAsync(pack.Id, enabled).ConfigureAwait(true);
            if (_visibilityCallbackToken == 0)
            {
                return;
            }

            if (!saveResult.Saved)
            {
                _syncingVocabularyPacks = true;
                try
                {
                    toggle.IsOn = !enabled;
                }
                finally
                {
                    _syncingVocabularyPacks = false;
                }

                if (saveResult.Refusal != SettingsSaveRefusal.Closing)
                {
                    ShowPackListError(PackSaveErrorMessage);
                }

                return;
            }

            ClearPackListError();
        };

        var headerRow = new Grid { ColumnSpacing = 8 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(titleCluster);
        Grid.SetColumn(seeAllButton, 1);
        headerRow.Children.Add(seeAllButton);
        Grid.SetColumn(toggle, 2);
        headerRow.Children.Add(toggle);

        var descText = new TextBlock
        {
            Text = pack.Description,
            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
        };
        var summaryText = new TextBlock
        {
            Text = VocabularyPacks.FormatSummary(pack),
            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
        };

        var bodyStack = new StackPanel
        {
            Spacing = 4,
            Children = { headerRow, descText, summaryText },
        };

        var cardGrid = new Grid { ColumnSpacing = 12 };
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cardGrid.Children.Add(iconTile);
        Grid.SetColumn(bodyStack, 1);
        cardGrid.Children.Add(bodyStack);

        var root = new Border
        {
            Padding = new Thickness(14, 12, 14, 12),
            Style = (Style)Application.Current.Resources["BrandSettingsCardStyle"],
            Child = cardGrid,
        };
        return new PackCardControls(root, toggle, editedBadge, editedBadgeText);
    }

    private void RefreshOpenPackDetail(bool scrollToTop = false)
    {
        if (_openPackId is null || VocabularyPacks.FindById(_openPackId) is not { } pack)
        {
            ClosePackDetail();
            return;
        }

        var states = VocabularyPacks.GetPackWordStates(pack, _packOverrides);
        var editedCount = states.Count(state => state.IsEdited);
        var isPackEnabled = _enabledPackIds.Contains(pack.Id, StringComparer.OrdinalIgnoreCase);

        if (editedCount == 0 && string.Equals(_packWordFilter, "edited", StringComparison.Ordinal))
        {
            _packWordFilter = "all";
        }

        PackDetailTitleText.Text = pack.Name;
        var wordNoun = states.Count == 1 ? "word" : "words";
        PackDetailSubtitleText.Text = editedCount > 0
            ? $"{states.Count} {wordNoun} \u00B7 {editedCount} edited"
            : $"{states.Count} {wordNoun}";
        PackDetailRestoreAllButton.Visibility = editedCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        _syncingVocabularyPacks = true;
        try
        {
            PackDetailToggle.IsOn = isPackEnabled;
        }
        finally
        {
            _syncingVocabularyPacks = false;
        }

        PackFilterChipsPanel.Visibility = editedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        PackFilterEditedChip.Content = $"Edited ({editedCount})";
        SyncPackFilterChipStyles();

        var query = PackSearchBox.Text?.Trim() ?? string.Empty;
        var filtered = new List<PackWordRowItem>(states.Count);
        foreach (var state in states)
        {
            if (string.Equals(_packWordFilter, "edited", StringComparison.Ordinal) && !state.IsEdited)
            {
                continue;
            }

            if (query.Length > 0 && !MatchesPackWordQuery(state, query))
            {
                continue;
            }

            if (!_packRowItemsByCanonical.TryGetValue(state.Canonical, out var rowItem))
            {
                rowItem = new PackWordRowItem(state, _packWordCallbacks);
                _packRowItemsByCanonical[state.Canonical] = rowItem;
            }
            else
            {
                rowItem.UpdateState(state);
            }

            filtered.Add(rowItem);
        }

        _packWordRows.Reconcile(
            filtered,
            static (left, right) => string.Equals(left.Canonical, right.Canonical, StringComparison.Ordinal));

        var totalShown = filtered.Count;
        PackWordsCountText.Text = query.Length == 0 && string.Equals(_packWordFilter, "all", StringComparison.Ordinal)
            ? $"{states.Count} {wordNoun}"
            : $"Showing {totalShown} of {states.Count} {wordNoun}";

        var isEmpty = totalShown == 0;
        PackWordsList.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
        PackWordsEmptyState.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        PackWordsEmptyText.Text = isEmpty
            ? (query.Length > 0
                ? $"No words match \u201C{query}\u201D."
                : "No edited words in this pack.")
            : string.Empty;

        if (scrollToTop && _packWordRows.Count > 0)
        {
            PackWordsList.ScrollIntoView(_packWordRows[0], ScrollIntoViewAlignment.Leading);
        }
    }

    private static bool MatchesPackWordQuery(VocabularyPackWordState state, string query)
    {
        if (state.Canonical.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        for (var i = 0; i < state.Aliases.Count; i++)
        {
            if (state.Aliases[i].Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void SyncPackFilterChipStyles()
    {
        var active = (Style)Application.Current.Resources["BrandTabStripActiveButtonStyle"];
        var normal = (Style)Application.Current.Resources["BrandTabStripButtonStyle"];
        var isEdited = string.Equals(_packWordFilter, "edited", StringComparison.Ordinal);
        PackFilterAllChip.Style = isEdited ? normal : active;
        PackFilterEditedChip.Style = isEdited ? active : normal;
    }

    private void PackDetailBackButton_Click(object sender, RoutedEventArgs e) => ClosePackDetail();

    private void PackDetailHeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (PackDetailActionsPanel is null || e.NewSize.Width <= 0)
        {
            return;
        }

        var narrow = e.NewSize.Width < 460;
        if (narrow)
        {
            Grid.SetRow(PackDetailActionsPanel, 1);
            Grid.SetColumn(PackDetailActionsPanel, 0);
            Grid.SetColumnSpan(PackDetailActionsPanel, 3);
            PackDetailActionsPanel.HorizontalAlignment = HorizontalAlignment.Left;
            PackDetailActionsPanel.Margin = new Thickness(0, 6, 0, 0);
        }
        else
        {
            Grid.SetRow(PackDetailActionsPanel, 0);
            Grid.SetColumn(PackDetailActionsPanel, 2);
            Grid.SetColumnSpan(PackDetailActionsPanel, 1);
            PackDetailActionsPanel.HorizontalAlignment = HorizontalAlignment.Right;
            PackDetailActionsPanel.Margin = new Thickness(0);
        }
    }

    private async void PackDetailToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingVocabularyPacks || _openPackId is not { } packId)
        {
            return;
        }

        var enabled = PackDetailToggle.IsOn;
        var saveResult = await Host.SetVocabularyPackEnabledAsync(packId, enabled).ConfigureAwait(true);
        if (_visibilityCallbackToken == 0 || !string.Equals(_openPackId, packId, StringComparison.Ordinal))
        {
            return;
        }

        if (!saveResult.Saved)
        {
            _syncingVocabularyPacks = true;
            try
            {
                PackDetailToggle.IsOn = !enabled;
            }
            finally
            {
                _syncingVocabularyPacks = false;
            }

            if (saveResult.Refusal != SettingsSaveRefusal.Closing)
            {
                ShowPackDetailError(PackSaveErrorMessage);
            }

            return;
        }

        ClearPackDetailError();
    }

    private async void PackDetailRestoreAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_openPackId is not { } packId || VocabularyPacks.FindById(packId) is not { } pack)
        {
            return;
        }

        var editedCount = VocabularyPacks.CountEditedWords(pack, _packOverrides);
        if (editedCount == 0)
        {
            return;
        }

        if (editedCount > 1 && !await Host.ConfirmRestoreVocabularyPackAsync(pack.Name, editedCount).ConfigureAwait(true))
        {
            return;
        }

        if (_visibilityCallbackToken == 0 || !string.Equals(_openPackId, packId, StringComparison.Ordinal))
        {
            return;
        }

        var saveResult = await Host.RestoreVocabularyPackAsync(pack.Id).ConfigureAwait(true);
        if (_visibilityCallbackToken == 0 || !string.Equals(_openPackId, packId, StringComparison.Ordinal))
        {
            return;
        }

        if (!saveResult.Saved)
        {
            if (saveResult.Refusal != SettingsSaveRefusal.Closing)
            {
                ShowPackDetailError(PackSaveErrorMessage);
            }

            return;
        }

        _packAliasDrafts.Clear();
        ClearPackDetailError();
    }

    private void PackSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (PackSearchClearButton is not null)
        {
            PackSearchClearButton.Visibility = string.IsNullOrWhiteSpace(PackSearchBox?.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if (_openPackId is not null)
        {
            RefreshOpenPackDetail(scrollToTop: true);
        }
    }

    private void PackSearchClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (PackSearchBox is not null)
        {
            PackSearchBox.Text = string.Empty;
            PackSearchBox.Focus(FocusState.Programmatic);
        }

        if (string.Equals(_packWordFilter, "edited", StringComparison.Ordinal))
        {
            _packWordFilter = "all";
            RefreshOpenPackDetail(scrollToTop: true);
        }
    }

    private void PackFilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            _packWordFilter = tag;
            RefreshOpenPackDetail(scrollToTop: true);
        }
    }

    private void DismissPackListErrorButton_Click(object sender, RoutedEventArgs e) => ClearPackListError();

    private void DismissPackDetailErrorButton_Click(object sender, RoutedEventArgs e) => ClearPackDetailError();

    private void ShowPackListError(string message)
    {
        PackListErrorBanner.Visibility = Visibility.Visible;
        MainWindow.SetLiveRegion(PackListErrorText, message, Visibility.Visible);
    }

    private void ClearPackListError()
    {
        if (PackListErrorBanner is not null)
        {
            PackListErrorBanner.Visibility = Visibility.Collapsed;
        }

        if (PackListErrorText is not null)
        {
            MainWindow.SetLiveRegion(PackListErrorText, string.Empty, Visibility.Collapsed);
        }
    }

    private void ShowPackDetailError(string message)
    {
        PackDetailErrorBanner.Visibility = Visibility.Visible;
        MainWindow.SetLiveRegion(PackDetailErrorText, message, Visibility.Visible);
    }

    private void ClearPackDetailError()
    {
        if (PackDetailErrorBanner is not null)
        {
            PackDetailErrorBanner.Visibility = Visibility.Collapsed;
        }

        if (PackDetailErrorText is not null)
        {
            MainWindow.SetLiveRegion(PackDetailErrorText, string.Empty, Visibility.Collapsed);
        }
    }

    private async Task<bool> HandlePackWordEnabledAsync(string canonical, bool isEnabled)
    {
        if (_openPackId is not { } packId)
        {
            return false;
        }

        var result = await Host.SetVocabularyPackWordEnabledAsync(packId, canonical, isEnabled).ConfigureAwait(true);
        if (_visibilityCallbackToken == 0 || !string.Equals(_openPackId, packId, StringComparison.Ordinal))
        {
            return result.Saved;
        }

        if (!result.Saved)
        {
            if (result.Refusal != SettingsSaveRefusal.Closing)
            {
                ShowPackDetailError(PackSaveErrorMessage);
            }

            return false;
        }

        ClearPackDetailError();
        return true;
    }

    private async Task<bool> HandlePackWordAliasesAsync(string canonical, IReadOnlyList<string> aliases)
    {
        if (_openPackId is not { } packId)
        {
            return false;
        }

        var result = await Host.SetVocabularyPackWordAliasesAsync(packId, canonical, aliases).ConfigureAwait(true);
        if (_visibilityCallbackToken == 0 || !string.Equals(_openPackId, packId, StringComparison.Ordinal))
        {
            return result.Saved;
        }

        if (!result.Saved)
        {
            if (result.Refusal != SettingsSaveRefusal.Closing)
            {
                ShowPackDetailError(PackSaveErrorMessage);
            }

            return false;
        }

        ClearPackDetailError();
        return true;
    }

    private async Task<bool> HandlePackWordRestoreAsync(string canonical)
    {
        if (_openPackId is not { } packId)
        {
            return false;
        }

        var result = await Host.RestoreVocabularyPackWordAsync(packId, canonical).ConfigureAwait(true);
        if (_visibilityCallbackToken == 0 || !string.Equals(_openPackId, packId, StringComparison.Ordinal))
        {
            return result.Saved;
        }

        if (!result.Saved)
        {
            if (result.Refusal != SettingsSaveRefusal.Closing)
            {
                ShowPackDetailError(PackSaveErrorMessage);
            }

            return false;
        }

        ClearPackDetailError();
        return true;
    }

    private string GetPackAliasDraft(string canonical) =>
        _packAliasDrafts.TryGetValue(canonical, out var draft) ? draft : string.Empty;

    private void SetPackAliasDraft(string canonical, string draft)
    {
        if (string.IsNullOrEmpty(draft))
        {
            _packAliasDrafts.Remove(canonical);
        }
        else
        {
            _packAliasDrafts[canonical] = draft;
        }
    }

    private sealed record PackCardControls(
        Border Root,
        ToggleSwitch Toggle,
        Border EditedBadge,
        TextBlock EditedBadgeText);
}
