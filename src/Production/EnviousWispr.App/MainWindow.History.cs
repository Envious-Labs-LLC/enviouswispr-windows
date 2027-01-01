using System.Collections.ObjectModel;
using System.Globalization;
using EnviousWispr.App.Controls;
using EnviousWispr.App.Services;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.App;

/// <summary>Dictation history diary, search, filtering, re-polish, playback, and recovery card UI.</summary>
public sealed partial class MainWindow
{
    private readonly WindowsAudioPlaybackService _audioPlayback;
    private readonly HistoryAudioExportWorkflow _audioExportWorkflow = new();
    private readonly HistoryAudioExportWorkflow _subtitleExportWorkflow = new();

    private HistoryLoadStatus _historyLoadStatus = HistoryLoadStatus.Missing;
    private bool _isHistoryLoading = true;

    private bool _isRepolishing;

    public string? DictationRecordingsDirectory { get; set; }

    public IDictationAudioArchive? DictationAudioArchive { get; set; }

    public ITranscriptTimingStore? TranscriptTimingStore { get; set; }

    public event Action? RecoveryCleared;

    /// <summary>The person pressed Undo beside an Escape Recovery on Home.</summary>
    public event Action? RecoveryUndoRequested;

    /// <summary>The person asked for the selected History entry to be pasted into the app they were using.</summary>
    public event Action<Guid>? HistoryPasteRequested;

    public async Task NotifyHistoryChangedAsync()
    {
        RefreshRecordingsStorageUi();
        await ReloadHistoryAsync().ConfigureAwait(true);
    }

    private void InitializeHistoryUi()
    {
        if (HistoryList is not null)
        {
            HistoryList.ItemsSource = _historyRows;
        }

        _historyAnnounceDebounce.Tick += OnHistoryAnnounceDue;
        _historySearchDebounce.Interval = TimeSpan.FromMilliseconds(150);
        _historySearchDebounce.Tick += OnHistorySearchDebounceDue;
        UpdateHistorySearchScopeUi();
    }

    private void ShutdownHistoryUi()
    {
        _historyAnnounceDebounce.Stop();
        _historyAnnounceDebounce.Tick -= OnHistoryAnnounceDue;
        _historySearchDebounce.Stop();
        _historySearchDebounce.Tick -= OnHistorySearchDebounceDue;
        CancelActiveHistoryQuery();
        CancelWaveformLoads();
        _audioExportWorkflow.CancelAll();
        _subtitleExportWorkflow.CancelAll();
    }


    private void HistorySearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _historyVisibleLimit = HistoryDiaryPresentation.DefaultPageSize;
        var hasText = !string.IsNullOrEmpty(HistorySearchBox.Text);
        UpdateInlineClearHistorySearchState(hasText);

        if (!hasText)
        {
            _historySearchDebounce.Stop();
            _ = RefreshHistoryAsync(showLoadingState: false);
            return;
        }

        CancelActiveHistoryQuery();
        _historySearchDebounce.Stop();
        _historySearchDebounce.Start();
    }

    private void OnHistorySearchDebounceDue(object? sender, object e)
    {
        _historySearchDebounce.Stop();
        if (_shuttingDownProductWindows || _session.Closing)
        {
            return;
        }

        _ = RefreshHistoryAsync(showLoadingState: false);
    }

    private void ClearHistorySearchButton_Click(object sender, RoutedEventArgs e)
    {
        HistorySearchBox.Text = string.Empty;
        HistorySearchBox.Focus(FocusState.Programmatic);
    }

    private void ClearHistoryFiltersButton_Click(object sender, RoutedEventArgs e)
    {
        _historySearchDebounce.Stop();
        HistorySearchBox.Text = string.Empty;
        _historyDateRangeFilter = HistoryDateRangeFilter.AnyTime;
        _historyAppFilter = null;
        _historyVisibleLimit = HistoryDiaryPresentation.DefaultPageSize;
        if (HistoryDateFilterText is not null)
        {
            HistoryDateFilterText.Text = HistoryDiaryPresentation.DateRangeLabel(_historyDateRangeFilter);
        }
        if (HistoryAppFilterText is not null)
        {
            HistoryAppFilterText.Text = Loc.T("Any app");
        }

        UpdateHistoryFilterSegmentButtons();
        _ = RefreshHistoryAsync(showLoadingState: false);
    }

    private void HistoryDateFilterItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem item || item.Tag is not string tag)
        {
            return;
        }

        _historyDateRangeFilter = tag switch
        {
            "Today" => HistoryDateRangeFilter.Today,
            "Yesterday" => HistoryDateRangeFilter.Yesterday,
            "Last7Days" => HistoryDateRangeFilter.Last7Days,
            "Last30Days" => HistoryDateRangeFilter.Last30Days,
            _ => HistoryDateRangeFilter.AnyTime,
        };
        _historyVisibleLimit = HistoryDiaryPresentation.DefaultPageSize;
        if (HistoryDateFilterText is not null)
        {
            HistoryDateFilterText.Text = HistoryDiaryPresentation.DateRangeLabel(_historyDateRangeFilter);
        }

        UpdateHistoryFilterSegmentButtons();
        _ = RefreshHistoryAsync(showLoadingState: false);
    }

    private void HistorySelectToggleButton_Click(object sender, RoutedEventArgs e)
    {
        SetHistorySelectionMode(!_isHistorySelectionMode);
        UpdateHistoryFilterSegmentButtons();
        RefreshCardSelectionVisuals();
        UpdateHistorySelectionDependentButtons();
    }

    private void SetHistorySelectionMode(bool isSelectionMode)
    {
        _isHistorySelectionMode = isSelectionMode;
        if (!isSelectionMode)
        {
            _selectedHistoryIds.Clear();
            _lastBulkDeletionSummary = null;
        }

        if (HistorySelectionToolbar is not null)
        {
            HistorySelectionToolbar.Visibility = isSelectionMode ? Visibility.Visible : Visibility.Collapsed;
        }
        if (HistorySelectToggleText is not null)
        {
            HistorySelectToggleText.Text = isSelectionMode ? Loc.T("Done") : Loc.T("Select");
        }
        if (HistorySelectToggleButton is not null)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                HistorySelectToggleButton,
                isSelectionMode ? Loc.T("Done selecting dictations") : Loc.T("Select dictations"));
        }
    }

    private void HistoryHelpButton_Click(object sender, RoutedEventArgs e) => PopulateHistoryHelpItems();

    private void PopulateHistoryHelpItems()
    {
        if (HistoryHelpItemsControl is null)
        {
            return;
        }

        var retentionDays = _settings?.Preferences.History.RetentionDays ?? UserPreferences.Default.History.RetentionDays;
        if (_lastHelpRetentionDays == retentionDays && HistoryHelpItemsControl.ItemsSource is not null)
        {
            return;
        }

        _lastHelpRetentionDays = retentionDays;
        HistoryHelpItemsControl.ItemsSource = HistoryDiaryPresentation.HelpItems(retentionDays);
    }

    private async void SelectAllMatchingButton_Click(object sender, RoutedEventArgs e)
    {
        if (_historyMatchingCount == 0 || _isRepolishing || _isBulkDeletingHistory)
        {
            return;
        }

        var expectedQuery = HistorySearchBox.Text.Trim();
        var expectedKind = _historyKindFilter;
        var expectedDateRange = _historyDateRangeFilter;
        var expectedApp = _historyAppFilter;
        var expectedQueryVersion = Volatile.Read(ref _historyQueryVersion);
        var matchingIds = await _session.History.QueryMatchingIdsAsync(
            expectedQuery,
            expectedKind,
            expectedDateRange,
            DateTimeOffset.Now,
            TimeZoneInfo.Local,
            expectedApp).ConfigureAwait(true);
        if (_session.Closing
            || _shuttingDownProductWindows
            || matchingIds.Count == 0
            || !string.Equals(expectedQuery, HistorySearchBox?.Text.Trim() ?? string.Empty, StringComparison.Ordinal)
            || expectedKind != _historyKindFilter
            || expectedDateRange != _historyDateRangeFilter
            || !string.Equals(expectedApp, _historyAppFilter, StringComparison.Ordinal)
            || expectedQueryVersion != Volatile.Read(ref _historyQueryVersion))
        {
            return;
        }

        var allSelected = matchingIds.All(_selectedHistoryIds.Contains);
        _lastBulkDeletionSummary = null;
        if (allSelected)
        {
            foreach (var id in matchingIds)
            {
                _selectedHistoryIds.Remove(id);
            }
        }
        else
        {
            foreach (var id in matchingIds)
            {
                _selectedHistoryIds.Add(id);
            }
        }

        RefreshCardSelectionVisuals();
        UpdateHistorySelectionDependentButtons();
    }

    private void LoadMoreHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        _historyVisibleLimit += HistoryDiaryPresentation.DefaultPageSize;
        _ = RefreshHistoryAsync(showLoadingState: false);
    }

    private void CardSelectCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox checkBox || checkBox.DataContext is not HistoryItemViewModel card)
        {
            return;
        }

        _lastBulkDeletionSummary = null;
        if (!_selectedHistoryIds.Remove(card.Id))
        {
            _selectedHistoryIds.Add(card.Id);
        }

        card.SetSelectionState(_isHistorySelectionMode, _selectedHistoryIds.Contains(card.Id));
        UpdateHistorySelectionDependentButtons();
    }


    private async void DeleteSelectedHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepolishing || _isBulkDeletingHistory || _selectedHistoryIds.Count == 0)
        {
            return;
        }

        var idsToDelete = _selectedHistoryIds.ToArray();
        var count = idsToDelete.Length;
        var meetings = await _session.History.CountMeetingsAsync(idsToDelete).ConfigureAwait(true);
        var question = HistoryDeleteCopy.Selected(count, meetings);
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = question.Title,
            Content = question.Body,
            PrimaryButtonText = question.Confirm,
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary)
        {
            return;
        }

        _isBulkDeletingHistory = true;
        if (BulkDeleteHistoryProgress is not null)
        {
            BulkDeleteHistoryProgress.IsActive = true;
            BulkDeleteHistoryProgress.Visibility = Visibility.Visible;
        }
        UpdateHistorySelectionDependentButtons();

        try
        {
            if (_audioPlayback.CurrentState.ActiveEntryId is { } activeId && idsToDelete.Contains(activeId))
            {
                _audioPlayback.Stop(activeId);
            }

            var result = await _session.History.DeleteEntriesAsync(idsToDelete).ConfigureAwait(true);
            if (result.Closing || _session.Closing)
            {
                return;
            }

            if (result.Succeeded)
            {
                foreach (var id in idsToDelete)
                {
                    CleanupEntryUiState(id);
                }

                _lastBulkDeletionSummary = HistoryDeleteCopy.Deleted(count, meetings);
                await RefreshHistoryAsync(showLoadingState: false).ConfigureAwait(true);
            }
            else
            {
                ShowMessage(Loc.T("History could not be changed"), Loc.T("The private history file was left untouched."), InfoBarSeverity.Error);
            }
        }
        finally
        {
            _isBulkDeletingHistory = false;
            if (BulkDeleteHistoryProgress is not null)
            {
                BulkDeleteHistoryProgress.IsActive = false;
                BulkDeleteHistoryProgress.Visibility = Visibility.Collapsed;
            }
            UpdateHistorySelectionDependentButtons();
        }
    }

    private async void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepolishing || _isBulkDeletingHistory)
        {
            return;
        }

        var question = HistoryDeleteCopy.All(await _session.History.CountMeetingsAsync().ConfigureAwait(true));
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = question.Title,
            Content = question.Body,
            PrimaryButtonText = question.Confirm,
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary)
        {
            return;
        }

        _audioPlayback.Stop();
        var result = await _session.History.ClearEntriesAsync().ConfigureAwait(true);
        if (result.Closing || _session.Closing)
        {
            return;
        }

        if (result.Succeeded)
        {
            CancelWaveformLoads();
            _expandedTranscriptIds.Clear();
            _expandedWaveformIds.Clear();
            _showingEditsIds.Clear();
            _editsViewModes.Clear();
            _copyPrimaryResetVersions.Clear();
            _cardInlineNotices.Clear();
            _inlineNoticeVersions.Clear();
            _waveformCache.Clear();
            _waveformLoadInFlight.Clear();
            _activeHistoryCardId = null;
            _lastPasteRequestedEntryId = null;
            SetHistorySelectionMode(false);
            UpdateHistoryFilterSegmentButtons();
            await RefreshHistoryAsync(showLoadingState: false).ConfigureAwait(true);
        }
        else
        {
            ShowMessage(Loc.T("History could not be cleared"), Loc.T("The private history file was left untouched."), InfoBarSeverity.Error);
        }
    }

    private Task ReloadHistoryAsync() => RefreshHistoryAsync(showLoadingState: _renderedHistoryItems.Count == 0);

    private async Task RefreshHistoryAsync(bool showLoadingState)
    {
        if (_shuttingDownProductWindows || _session.Closing)
        {
            return;
        }

        CancelActiveHistoryQuery();
        var cts = new CancellationTokenSource();
        _historyQueryCts = cts;
        var version = Interlocked.Increment(ref _historyQueryVersion);

        if (showLoadingState)
        {
            BeginHistoryReload();
        }

        var query = HistorySearchBox?.Text.Trim() ?? string.Empty;
        var expectedKind = _historyKindFilter;
        var localNow = DateTimeOffset.Now;

        HistoryPageView pageView;
        Dictionary<Guid, string?> resolvedPaths;
        Dictionary<Guid, bool> resolvedTimingPresence;
        IReadOnlyList<Guid>? shownIdsForSelection = null;
        IReadOnlyList<string>? distinctApps = null;
        try
        {
            pageView = await _session.History
                .QueryPageAsync(
                    query,
                    _historyKindFilter,
                    _historyDateRangeFilter,
                    _historyVisibleLimit,
                    localNow,
                    TimeZoneInfo.Local,
                    _historyAppFilter,
                    cts.Token)
                .ConfigureAwait(true);

            if (pageView.Summary == HistorySummary.Closing
                || _session.Closing
                || _shuttingDownProductWindows
                || cts.IsCancellationRequested
                || version != _historyQueryVersion)
            {
                return;
            }

            // A TICK STAYS ONLY WHILE ITS ENTRY IS STILL SHOWN by this search, tab, date and app, so
            // "Delete selected" can never take an entry the person cannot see (#653).
            if (_isHistorySelectionMode)
            {
                shownIdsForSelection = await _session.History
                    .QueryMatchingIdsAsync(
                        query,
                        _historyKindFilter,
                        _historyDateRangeFilter,
                        localNow,
                        TimeZoneInfo.Local,
                        _historyAppFilter,
                        cts.Token)
                    .ConfigureAwait(true);
                if (_session.Closing
                    || _shuttingDownProductWindows
                    || cts.IsCancellationRequested
                    || version != _historyQueryVersion)
                {
                    return;
                }
            }

            if (expectedKind != HistoryKindFilter.TranscribeFile)
            {
                distinctApps = await _session.History
                    .QueryDistinctTargetAppsAsync(expectedKind, cts.Token)
                    .ConfigureAwait(true);
                if (_session.Closing
                    || _shuttingDownProductWindows
                    || cts.IsCancellationRequested
                    || version != _historyQueryVersion)
                {
                    return;
                }
            }

            var pageEntries = pageView.Entries;
            (resolvedPaths, resolvedTimingPresence) = await Task.Run(
                () => (ResolveRecordingPathsForPage(pageEntries), ResolveTimingAvailabilityForPage(pageEntries)),
                cts.Token).ConfigureAwait(true);
            await LoadMeetingLinesAsync(pageEntries, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _session.Closing || _shuttingDownProductWindows)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_historyQueryCts, cts))
            {
                _historyQueryCts = null;
            }

            cts.Dispose();
        }

        if (_session.Closing
            || _shuttingDownProductWindows
            || version != _historyQueryVersion)
        {
            return;
        }

        if (distinctApps is not null)
        {
            _cachedHistoryAppsByKind[expectedKind] = distinctApps;
        }

        ApplyHistoryPageView(pageView, query, localNow, resolvedPaths, resolvedTimingPresence, shownIdsForSelection);
    }

    private void CancelActiveHistoryQuery()
    {
        Interlocked.Increment(ref _historyQueryVersion);
        var active = _historyQueryCts;
        _historyQueryCts = null;
        if (active is null)
        {
            return;
        }

        try
        {
            active.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CancelWaveformLoads()
    {
        Interlocked.Increment(ref _waveformLoadGeneration);
        var active = _waveformLoadCts;
        _waveformLoadCts = null;
        if (active is null)
        {
            return;
        }

        try
        {
            active.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            active.Dispose();
        }
    }

    private Dictionary<Guid, string?> ResolveRecordingPathsForPage(IReadOnlyList<DictationHistoryEntry> entries)
    {
        var paths = new Dictionary<Guid, string?>(entries.Count);
        foreach (var entry in entries)
        {
            paths[entry.Id] = ResolveRecordingPath(entry);
        }

        return paths;
    }

    /// <summary>The loading transition every initial reload goes through.</summary>
    private void BeginHistoryReload()
    {
        _isHistoryLoading = true;
        UpdateHistoryListVisibility(HistorySearchBox?.Text.Trim() ?? string.Empty, itemCount: 0);
    }

    private Dictionary<Guid, bool> ResolveTimingAvailabilityForPage(IReadOnlyList<DictationHistoryEntry> entries)
    {
        var timingStore = TranscriptTimingStore;
        var map = new Dictionary<Guid, bool>(entries.Count);
        foreach (var entry in entries)
        {
            map[entry.Id] = timingStore is not null
                && HistoryPresenter.IsFileTranscription(entry)
                && timingStore.HasSidecar(entry.Id);
        }

        return map;
    }

    private void ApplyHistoryPageView(
        HistoryPageView view,
        string query,
        DateTimeOffset localNow,
        IReadOnlyDictionary<Guid, string?> resolvedRecordingPaths,
        IReadOnlyDictionary<Guid, bool> resolvedTimingAvailability,
        IReadOnlyList<Guid>? shownIdsForSelection = null)
    {
        if (view.Summary == HistorySummary.Closing || _session.Closing)
        {
            return;
        }

        _historyLoadStatus = view.Status;
        _historyTotalStoredCount = view.TotalStoredCount;
        _historyHasKeptDamagedFile = view.HasKeptDamagedFile;
        ShowHistoryRepairNotice(view.RepairNotice);
        _historyMatchingCount = view.TotalMatchingCount;
        _historyHasMore = view.HasMore;
        _historyRemainingCount = view.RemainingCount;

        if (shownIdsForSelection is not null)
        {
            var shown = new HashSet<Guid>(shownIdsForSelection);
            _selectedHistoryIds.RemoveWhere(id => !shown.Contains(id));
        }

        if (_historyTotalStoredCount == 0
            && _audioPlayback.CurrentState.ActiveEntryId is { } activePlaybackId)
        {
            _audioPlayback.Stop(activePlaybackId);
        }

        _isHistoryLoading = false;
        RenderHistoryPage(view.Entries, view.DayCounts, query, localNow, resolvedRecordingPaths, resolvedTimingAvailability);
    }

    private HistoryKindFilter _historyKindFilter = HistoryKindFilter.Dictation;
    private HistoryDateRangeFilter _historyDateRangeFilter = HistoryDateRangeFilter.AnyTime;
    private string? _historyAppFilter;
    private readonly Dictionary<HistoryKindFilter, IReadOnlyList<string>> _cachedHistoryAppsByKind = [];
    private bool _isHistorySelectionMode;
    private bool _isBulkDeletingHistory;
    private int _historyVisibleLimit = HistoryDiaryPresentation.DefaultPageSize;
    private int _historyTotalStoredCount;
    private bool _historyHasKeptDamagedFile;
    private int _historyMatchingCount;
    private bool _historyHasMore;
    private int _historyRemainingCount;
    private int _lastHelpRetentionDays = int.MinValue;
    private long _historyQueryVersion;
    private long _waveformLoadGeneration;
    private CancellationTokenSource? _historyQueryCts;
    private CancellationTokenSource? _waveformLoadCts;
    private Guid? _repolishingHistoryEntryId;
    private Guid? _activeHistoryCardId;
    private Guid? _lastPasteRequestedEntryId;
    private Guid? _activePlaybackCardId;
    private int _recoveryCopyResetVersion;
    private string? _lastBulkDeletionSummary;
    private HistoryPlaybackSnapshot _lastPlaybackSnapshot = new(null, false, 0, 0);
    private readonly DispatcherTimer _historySearchDebounce = new();
    private readonly HashSet<Guid> _selectedHistoryIds = [];
    private readonly HashSet<Guid> _expandedTranscriptIds = [];
    private readonly HashSet<Guid> _expandedWaveformIds = [];
    private readonly HashSet<Guid> _showingEditsIds = [];
    private readonly Dictionary<Guid, HistoryEditsViewMode> _editsViewModes = [];
    private readonly HistoryDiffCache _historyDiffCache = new();
    private readonly Dictionary<Guid, int> _copyPrimaryResetVersions = [];
    private readonly Dictionary<Guid, string> _cardInlineNotices = [];
    private readonly Dictionary<Guid, int> _inlineNoticeVersions = [];
    private readonly Dictionary<Guid, (string FileName, IReadOnlyList<float> Peaks, long DurationMs)> _waveformCache = [];
    private readonly HashSet<Guid> _waveformLoadInFlight = [];
    private readonly ObservableCollection<object> _historyRows = [];
    private readonly Dictionary<Guid, HistoryItemViewModel> _renderedItemsById = [];
    private List<HistoryItemViewModel> _renderedHistoryItems = [];

    private void HistoryFilterButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        _historySearchDebounce.Stop();
        var newKind = tag switch
        {
            "TranscribeFile" => HistoryKindFilter.TranscribeFile,
            "Meeting" => HistoryKindFilter.Meeting,
            _ => HistoryKindFilter.Dictation,
        };
        if (_historyKindFilter != newKind)
        {
            _historyKindFilter = newKind;
            _historyAppFilter = null;
            if (HistoryAppFilterText is not null)
            {
                HistoryAppFilterText.Text = Loc.T("Any app");
            }
        }
        _historyVisibleLimit = HistoryDiaryPresentation.DefaultPageSize;

        UpdateHistoryFilterSegmentButtons();
        _ = RefreshHistoryAsync(showLoadingState: false);
    }

    private void UpdateHistoryFilterSegmentButtons()
    {
        UpdateHistorySearchScopeUi();
        var activeTab = Application.Current.Resources["BrandTabStripActiveButtonStyle"] as Style;
        var normalTab = Application.Current.Resources["BrandTabStripButtonStyle"] as Style;
        if (activeTab is not null && normalTab is not null)
        {
            ApplyChosenState(HistoryFilterDictationButton, _historyKindFilter == HistoryKindFilter.Dictation, activeTab, normalTab);
            ApplyChosenState(HistoryFilterTranscribeButton, _historyKindFilter == HistoryKindFilter.TranscribeFile, activeTab, normalTab);
            if (HistoryFilterMeetingButton is not null)
            {
                ApplyChosenState(HistoryFilterMeetingButton, _historyKindFilter == HistoryKindFilter.Meeting, activeTab, normalTab);
            }
        }

        if (HistoryRecordMeetingButton is not null)
        {
            HistoryRecordMeetingButton.Visibility = _historyKindFilter == HistoryKindFilter.Meeting
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        UpdateHistoryHeaderBarLayout();

        if (HistoryAppFilterButton is not null)
        {
            HistoryAppFilterButton.Visibility = _historyKindFilter != HistoryKindFilter.TranscribeFile
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        // A filter button says what it is set to, not only that it is one. Every change of either runs this (#660).
        if (HistoryDateFilterButton is not null && HistoryDateFilterText is not null)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HistoryDateFilterButton, Loc.Format("Filter by date: {0}", HistoryDateFilterText.Text));
        }
        if (HistoryAppFilterButton is not null && HistoryAppFilterText is not null)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HistoryAppFilterButton, Loc.Format("Filter by app: {0}", HistoryAppFilterText.Text));
        }

        var activeQuiet = Application.Current.Resources["BrandQuietActiveButtonStyle"] as Style;
        var normalQuiet = Application.Current.Resources["BrandQuietButtonStyle"] as Style;
        if (activeQuiet is not null && normalQuiet is not null)
        {
            if (HistoryDateFilterButton is not null)
            {
                HistoryDateFilterButton.Style = _historyDateRangeFilter != HistoryDateRangeFilter.AnyTime ? activeQuiet : normalQuiet;
            }
            if (HistoryAppFilterButton is not null)
            {
                HistoryAppFilterButton.Style = !string.IsNullOrWhiteSpace(_historyAppFilter) ? activeQuiet : normalQuiet;
            }
            if (HistorySelectToggleButton is not null)
            {
                HistorySelectToggleButton.Style = _isHistorySelectionMode ? activeQuiet : normalQuiet;
            }
        }
    }

    private void RenderHistoryPage(
        IReadOnlyList<DictationHistoryEntry> pageEntries,
        IReadOnlyDictionary<DateOnly, int> fullDayCounts,
        string query,
        DateTimeOffset now,
        IReadOnlyDictionary<Guid, string?> resolvedRecordingPaths,
        IReadOnlyDictionary<Guid, bool> resolvedTimingAvailability)
    {
        var dayGroups = HistoryDiaryPresentation.GroupByDay(pageEntries, now);
        var renderedCards = new List<HistoryItemViewModel>(pageEntries.Count);
        var nextRenderedById = new Dictionary<Guid, HistoryItemViewModel>(pageEntries.Count);
        var nextRows = new List<object>(pageEntries.Count + dayGroups.Count);
        var missingWaveforms = new List<(Guid EntryId, string FileName, string Path)>();
        var busy = _isRepolishing || _isBulkDeletingHistory;
        var polishReadiness = GetCurrentPolishReadiness();

        foreach (var group in dayGroups)
        {
            var totalDayCount = fullDayCounts.TryGetValue(group.Header.Day, out var dayCount)
                ? dayCount
                : group.Entries.Count;
            nextRows.Add(new HistoryDayHeaderViewModel(group.Header, totalDayCount));

            foreach (var entry in group.Entries)
            {
                var recordingPath = resolvedRecordingPaths.GetValueOrDefault(entry.Id);
                var hasRecording = recordingPath is not null;
                var hasTimingSidecar = resolvedTimingAvailability.GetValueOrDefault(entry.Id);
                IReadOnlyList<float>? cachedPeaks = null;
                var durationMs = entry.AudioDurationMs ?? 0;

                if (hasRecording && entry.AudioFileName is { } fileName)
                {
                    if (_waveformCache.TryGetValue(entry.Id, out var cached)
                        && string.Equals(cached.FileName, fileName, StringComparison.Ordinal))
                    {
                        cachedPeaks = cached.Peaks;
                        if (cached.DurationMs > 0)
                        {
                            durationMs = cached.DurationMs;
                        }
                    }
                    else if (_waveformLoadInFlight.Add(entry.Id))
                    {
                        missingWaveforms.Add((entry.Id, fileName, recordingPath!));
                    }
                }

                var isShowingEdits = _showingEditsIds.Contains(entry.Id);
                var meetingLines = ShownMeetingLines(entry);
                var summaryLine = ShownSummaryLine(entry);
                var diffResult = isShowingEdits && HistoryDiaryPresentation.CanCompareEdits(entry)
                    ? _historyDiffCache.GetOrCompute(
                        meetingLines?.OriginalText ?? entry.OriginalText,
                        meetingLines?.Text ?? entry.Text)
                    : HistoryDiffResult.Empty;
                var editsViewMode = _editsViewModes.GetValueOrDefault(entry.Id, HistoryEditsViewMode.MarkedUp);
                var isSelected = _selectedHistoryIds.Contains(entry.Id);
                var isExpanded = _expandedTranscriptIds.Contains(entry.Id);
                var isWaveformExpanded = _expandedWaveformIds.Contains(entry.Id);
                var isCopied = _copyPrimaryResetVersions.ContainsKey(entry.Id);
                var inlineNotice = _cardInlineNotices.GetValueOrDefault(entry.Id);

                HistoryItemViewModel vm;
                // A card with its rename field open stays: a new one would take the field from under the typing.
                if (_renderedItemsById.TryGetValue(entry.Id, out var existing)
                    && (existing.IsRenaming
                        || (Equals(existing.Entry, entry)
                            && Equals(existing.MeetingShown, meetingLines)
                            && existing.SummaryLine == summaryLine
                            && existing.HasAudioRecording == hasRecording
                            && existing.HasTimingSidecar == hasTimingSidecar)))
                {
                    vm = existing;
                    vm.SetSelectionState(_isHistorySelectionMode, isSelected);
                    vm.SetTranscriptExpanded(isExpanded);
                    vm.SetWaveformExpanded(isWaveformExpanded);
                    vm.SetShowingEdits(isShowingEdits, editsViewMode, diffResult);
                    vm.SetOperationState(
                        busy,
                        _repolishingHistoryEntryId == entry.Id,
                        isPrimaryPasteTarget: false,
                        _audioExportWorkflow.IsExporting(entry.Id),
                        _subtitleExportWorkflow.IsExporting(entry.Id));
                    vm.SetPolishReadiness(polishReadiness);
                    if (cachedPeaks is not null && !ReferenceEquals(existing.WaveformPeaks, cachedPeaks))
                    {
                        vm.SetWaveformData(cachedPeaks, durationMs);
                    }
                    vm.SetPlaybackSnapshot(_lastPlaybackSnapshot);
                    vm.SetCopiedPrimary(isCopied);
                    vm.SetInlineNotice(inlineNotice);
                }
                else
                {
                    vm = new HistoryItemViewModel(
                        entry,
                        isSelectionMode: _isHistorySelectionMode,
                        isSelected: isSelected,
                        isTranscriptExpanded: isExpanded,
                        isShowingEdits: isShowingEdits,
                        editsViewMode: editsViewMode,
                        diffResult: diffResult,
                        isGlobalBusy: busy,
                        isRepolishingThisCard: _repolishingHistoryEntryId == entry.Id,
                        isPrimaryPasteTarget: false,
                        polishReadiness: polishReadiness,
                        hasAudioRecording: hasRecording,
                        audioDurationMs: durationMs,
                        waveformPeaks: cachedPeaks,
                        playbackSnapshot: _lastPlaybackSnapshot,
                        isCopiedPrimary: isCopied,
                        inlineNotice: inlineNotice,
                        isExportingAudio: _audioExportWorkflow.IsExporting(entry.Id),
                        hasTimingSidecar: hasTimingSidecar,
                        isExportingSubtitles: _subtitleExportWorkflow.IsExporting(entry.Id),
                        isWaveformExpanded: isWaveformExpanded,
                        titleEdit: _titleEdit,
                        meetingShown: meetingLines,
                        summaryLine: summaryLine);
                }

                var rerun = _rerunLines.GetValueOrDefault(entry.Id);
                vm.SetRerunLine(rerun.Text, rerun.Action);
                renderedCards.Add(vm);
                nextRenderedById[vm.Id] = vm;
                nextRows.Add(vm);
            }
        }

        _renderedHistoryItems = renderedCards;
        _renderedItemsById.Clear();
        foreach (var kv in nextRenderedById)
        {
            _renderedItemsById[kv.Key] = kv.Value;
        }

        ReconcileHistoryRows(nextRows);
        if (_titleEdit.MeetingId is { } renaming && !renderedCards.Any(card => card.MeetingId == renaming))
        {
            DropMeetingTitleEdit(); // filtered or searched away
        }

        if (HistoryCountText is not null)
        {
            HistoryCountText.Text = HistoryDiaryPresentation.FormatItemCount(_historyMatchingCount);
        }
        if (HistoryLoadMoreContainer is not null && LoadMoreHistoryButton is not null)
        {
            HistoryLoadMoreContainer.Visibility = _historyHasMore ? Visibility.Visible : Visibility.Collapsed;
            if (_historyHasMore)
            {
                LoadMoreHistoryButton.Content = Loc.Format("Show older dictations ({0} more)", _historyRemainingCount);
            }
        }
        if (ResetHistoryFiltersBarButton is not null)
        {
            var hasAnyFilter = !string.IsNullOrWhiteSpace(query)
                || _historyDateRangeFilter != HistoryDateRangeFilter.AnyTime
                || !string.IsNullOrWhiteSpace(_historyAppFilter);
            ResetHistoryFiltersBarButton.Visibility = hasAnyFilter ? Visibility.Visible : Visibility.Collapsed;
            (ResetHistoryFiltersBarButton.Parent as UIElement)?.InvalidateMeasure(); // Else it is not drawn (#798).
        }

        UpdateHistoryListVisibility(query, renderedCards.Count);
        UpdateHistorySelectionDependentButtons();
        UpdateHistoryStatusCards();
        ScheduleMissingWaveformLoads(missingWaveforms);
    }

}
