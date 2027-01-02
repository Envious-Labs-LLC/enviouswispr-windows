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
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.App;

/// <summary>Dictation history diary, search, filtering, re-polish, playback, and recovery card UI.</summary>
public sealed partial class MainWindow
{
    private void SetCardInlineNotice(Guid entryId, string message)
    {
        _cardInlineNotices[entryId] = message;
        var version = _inlineNoticeVersions.TryGetValue(entryId, out var prev) ? prev + 1 : 1;
        _inlineNoticeVersions[entryId] = version;
        if (_renderedItemsById.TryGetValue(entryId, out var card))
        {
            card.SetInlineNotice(message);
        }
        _ = ClearInlineNoticeAfterDelayAsync(entryId, version);
    }

    private void ClearCardInlineNotice(Guid entryId)
    {
        _cardInlineNotices.Remove(entryId);
        _inlineNoticeVersions.Remove(entryId);
        if (_renderedItemsById.TryGetValue(entryId, out var card))
        {
            card.SetInlineNotice(null);
        }
    }

    private async Task ClearInlineNoticeAfterDelayAsync(Guid entryId, int expectedVersion)
    {
        await Task.Delay(5000).ConfigureAwait(true);
        if (_shuttingDownProductWindows
            || !_inlineNoticeVersions.TryGetValue(entryId, out var current)
            || current != expectedVersion)
        {
            return;
        }

        ClearCardInlineNotice(entryId);
    }

    private static HistoryItemViewModel? ResolveCardDataContext(object sender) =>
        sender is FrameworkElement element
            ? element.DataContext as HistoryItemViewModel ?? element.Tag as HistoryItemViewModel
            : null;

    private void CardBorder_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        SetCardHoverOutline(sender, isHovered: true);
    }

    private void CardBorder_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        SetCardHoverOutline(sender, isHovered: false);
    }

    private void CardBorder_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        SetCardHoverOutline(sender, isHovered: false);
    }

    private static void SetCardHoverOutline(object sender, bool isHovered)
    {
        if (sender is not FrameworkElement element)
        {
            return;
        }

        var outline = (element.Parent as FrameworkElement)?.FindName("CardHoverOutline") as UIElement
            ?? element.FindName("CardHoverOutline") as UIElement;
        if (outline is not null)
        {
            outline.Opacity = isHovered ? 0.45 : 0.0;
        }
    }

    private void CardShowEditsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveCardDataContext(sender) is not { } card)
        {
            return;
        }

        var followSwap = FollowButtonSwap(sender);
        if (_showingEditsIds.Remove(card.Id))
        {
            card.SetShowingEdits(false);
            followSwap();
            return;
        }

        _showingEditsIds.Add(card.Id);
        _editsViewModes[card.Id] = HistoryEditsViewMode.MarkedUp;
        var diffResult = card.HasPolishEdits
            ? _historyDiffCache.GetOrCompute(card.OriginalText, card.Text)
            : HistoryDiffResult.Empty;
        card.SetShowingEdits(true, HistoryEditsViewMode.MarkedUp, diffResult);
        followSwap();
    }

    /// <summary>
    /// Call before a press that swaps the pressed button for another, run the result after: focus goes to the button
    /// now standing there, the one with the same words, else the only one shown (#798).
    /// </summary>
    private static Action FollowButtonSwap(object sender)
    {
        if (sender is not Button { XamlRoot: { } root } pressed ||
            !ReferenceEquals(FocusManager.GetFocusedElement(root), pressed))
        {
            return static () => { };
        }

        return () =>
        {
            if (pressed.Visibility == Visibility.Visible || pressed.Parent is not Panel panel)
            {
                return;
            }

            // Only just shown, so it takes the focus after this layout.
            panel.UpdateLayout();
            var shown = panel.Children.OfType<Button>().Where(button => button.Visibility == Visibility.Visible).ToList();
            (shown.FirstOrDefault(button => Equals(button.Content, pressed.Content)) ?? shown.FirstOrDefault())
                ?.Focus(FocusState.Programmatic);
        };
    }

    private void CardShowPolished_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveCardDataContext(sender) is not { } card)
        {
            return;
        }

        var followSwap = FollowButtonSwap(sender);
        _editsViewModes[card.Id] = HistoryEditsViewMode.Polished;
        card.SetEditsViewMode(HistoryEditsViewMode.Polished);
        followSwap();
    }

    private void CardShowMarkedUp_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveCardDataContext(sender) is not { } card)
        {
            return;
        }

        var followSwap = FollowButtonSwap(sender);
        _editsViewModes[card.Id] = HistoryEditsViewMode.MarkedUp;
        card.SetEditsViewMode(HistoryEditsViewMode.MarkedUp);
        followSwap();
    }

    private void CardShowOriginal_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveCardDataContext(sender) is not { } card)
        {
            return;
        }

        var followSwap = FollowButtonSwap(sender);
        _editsViewModes[card.Id] = HistoryEditsViewMode.Original;
        card.SetEditsViewMode(HistoryEditsViewMode.Original);
        followSwap();
    }

    private void CardShowMoreToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveCardDataContext(sender) is not { } card)
        {
            return;
        }

        if (!_expandedTranscriptIds.Remove(card.Id))
        {
            _expandedTranscriptIds.Add(card.Id);
        }

        card.SetTranscriptExpanded(_expandedTranscriptIds.Contains(card.Id));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "WinUI XAML generated event connector attaches this handler via an instance reference.")]
    private void CardTranscriptText_IsTextTrimmedChanged(RichTextBlock sender, IsTextTrimmedChangedEventArgs args)
    {
        if (sender.IsTextTrimmed && sender.DataContext is HistoryItemViewModel card)
        {
            card.MarkHasOverflow();
        }
    }

    private void CardPasteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepolishing || _isBulkDeletingHistory
            || ResolveCardDataContext(sender) is not { } card)
        {
            return;
        }

        _activeHistoryCardId = card.Id;
        _lastPasteRequestedEntryId = card.Id;
        ClearCardInlineNotice(card.Id);
        UpdateHistorySelectionDependentButtons();
        HistoryPasteRequested?.Invoke(card.Id);
    }

    private async void CardCopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepolishing || _isBulkDeletingHistory
            || ResolveCardDataContext(sender) is not { } card)
        {
            return;
        }

        var id = card.Id;
        var text = card.DisplayedCopyText;
        _activeHistoryCardId = id;
        if (!await TryCopyFromCardAsync(id, text).ConfigureAwait(true))
        {
            return;
        }

        // The card's other view can be up by now: its words were not copied, so it does not say "Copied".
        if (_renderedItemsById.TryGetValue(id, out var current)
            && !string.Equals(current.DisplayedCopyText, text, StringComparison.Ordinal))
        {
            return;
        }

        var version = ++_copyPrimaryResetSequence;
        _copyPrimaryResetVersions[id] = version;
        if (_renderedItemsById.TryGetValue(id, out var shown))
        {
            shown.SetCopiedPrimary(true);
            AnnounceCopied(HistoryList);
        }

        _ = ResetPrimaryCopyBadgeAfterDelayAsync(id, version);
    }

    private async void CardCopyOriginalMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepolishing || _isBulkDeletingHistory
            || ResolveCardDataContext(sender) is not { } card
            || string.IsNullOrWhiteSpace(card.OriginalText))
        {
            return;
        }

        var id = card.Id;
        _activeHistoryCardId = id;
        if (await TryCopyFromCardAsync(id, card.OriginalText).ConfigureAwait(true))
        {
            SetCardInlineNotice(id, OriginalCopiedNotice);
        }
    }

    private async void CardSaveAsTextMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepolishing || _isBulkDeletingHistory
            || ResolveCardDataContext(sender) is not { } card)
        {
            return;
        }

        var file = await WindowsHistoryExportService.PickSaveFileAsync(
            this,
            HistoryExportNaming.SuggestBaseFileName(card.ExportEntry),
            ".txt",
            Loc.T("Text"));
        if (file is null)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(file.Path, card.DisplayedCopyText).ConfigureAwait(true);
            SetCardInlineNotice(card.Id, Loc.T("Saved transcript to text file."));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowMessage(Loc.T("Not saved"), Loc.T("The transcript could not be written there. Choose another place."), InfoBarSeverity.Error);
        }
    }

    private async void CardSaveAudioMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepolishing || _isBulkDeletingHistory
            || ResolveCardDataContext(sender) is not { } card
            || !card.HasAudioRecording)
        {
            return;
        }

        var archive = ResolveDictationAudioArchive();
        if (archive is null || archive.ResolveExistingPath(card.Entry.AudioFileName) is null)
        {
            card.MarkRecordingMissing();
            SetCardInlineNotice(card.Id, Loc.T("Recording is no longer available on this PC."));
            ShowMessage(Loc.T("Recording unavailable"), Loc.T("This dictation’s local audio recording is no longer available on this PC."), InfoBarSeverity.Warning);
            return;
        }

        if (!_audioExportWorkflow.TryBeginExport(card.Id, out var exportClaim) || exportClaim is null)
        {
            return;
        }

        try
        {
            UpdateHistorySelectionDependentButtons();
            var result = await WindowsHistoryExportService.ExportCardAudioWithPickerAsync(
                this,
                card.Entry,
                archive,
                (id, ct) => _session.History.GetEntryAsync(id, ct),
                exportClaim.Token).ConfigureAwait(true);

            if (result.SourceMissingFromArchive)
            {
                card.MarkRecordingMissing();
            }

            if (result.Outcome == HistoryAudioExportOutcome.Succeeded)
            {
                SetCardInlineNotice(card.Id, Loc.T("Saved audio recording."));
            }
            else if (result.Outcome != HistoryAudioExportOutcome.Cancelled)
            {
                var title = result.ErrorTitle ?? Loc.T("Audio could not be saved");
                var message = result.ErrorMessage ?? Loc.T("Windows could not save that audio recording. Choose another folder and try again.");
                ShowMessage(title, message, InfoBarSeverity.Error);
                SetCardInlineNotice(card.Id, message);
            }
        }
        finally
        {
            exportClaim.Dispose();
            UpdateHistorySelectionDependentButtons();
        }
    }

    private void CardShowInExplorerMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveCardDataContext(sender) is not { } card)
        {
            return;
        }

        var check = HistorySourceRevealHelper.VerifyOriginalFile(card.Entry.SourceFilePath);
        if (!check.Succeeded || check.ResolvedPath is null)
        {
            var title = check.ErrorTitle ?? Loc.T("Original file unavailable");
            var message = check.ErrorMessage ?? Loc.T("The original audio file could not be found on disk.");
            ShowMessage(title, message, InfoBarSeverity.Warning);
            SetCardInlineNotice(card.Id, message);
            return;
        }

        if (!WindowsHistoryExportService.TryRevealInExplorer(check.ResolvedPath))
        {
            ShowMessage(Loc.T("Could not open Explorer"), Loc.T("Windows Explorer could not open that file location."), InfoBarSeverity.Warning);
        }
    }

    private void CardExportSrtMenuItem_Click(object sender, RoutedEventArgs e) =>
        _ = ExportCardSubtitlesAsync(sender, PostProcessing.SubtitleFormat.Srt);

    private void CardExportVttMenuItem_Click(object sender, RoutedEventArgs e) =>
        _ = ExportCardSubtitlesAsync(sender, PostProcessing.SubtitleFormat.Vtt);

    private IDictationAudioArchive? ResolveDictationAudioArchive() =>
        DictationAudioArchive ??
        (!string.IsNullOrWhiteSpace(DictationRecordingsDirectory)
            ? new LocalDictationAudioArchive(DictationRecordingsDirectory)
            : null);

    private void CardPlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBulkDeletingHistory
            || _dictationActive
            || IsSpeechEngineBusy?.Invoke() == true
            || sender is not FrameworkElement element
            || element.DataContext is not HistoryItemViewModel card)
        {
            return;
        }

        var path = ResolveRecordingPath(card.Entry);
        if (path is null)
        {
            card.MarkRecordingMissing();
            SetCardInlineNotice(card.Id, Loc.T("Recording is no longer available on this PC."));
            return;
        }

        _activeHistoryCardId = card.Id;
        ClearCardInlineNotice(card.Id);
        _expandedWaveformIds.Add(card.Id);
        card.SetWaveformExpanded(true);
        _audioPlayback.TogglePlayPause(card.Id, path, card.AudioDurationMs);
    }

    private void CardToggleWaveformButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveCardDataContext(sender) is not { } card || !card.HasAudioRecording)
        {
            return;
        }

        if (_expandedWaveformIds.Remove(card.Id))
        {
            if (!card.IsPlaybackActive)
            {
                card.SetWaveformExpanded(false);
            }
        }
        else
        {
            _expandedWaveformIds.Add(card.Id);
            card.SetWaveformExpanded(true);
        }
    }

    private void CardWaveform_SeekRequested(HistoryWaveformScrubber sender, double fraction)
    {
        if (_isBulkDeletingHistory
            || _dictationActive
            || IsSpeechEngineBusy?.Invoke() == true
            || sender.DataContext is not HistoryItemViewModel card
            || !card.CanTogglePlayback)
        {
            return;
        }

        var path = ResolveRecordingPath(card.Entry);
        if (path is null)
        {
            card.MarkRecordingMissing();
            SetCardInlineNotice(card.Id, Loc.T("Recording is no longer available on this PC."));
            return;
        }

        _activeHistoryCardId = card.Id;
        ClearCardInlineNotice(card.Id);
        _audioPlayback.SeekFraction(card.Id, path, fraction, card.AudioDurationMs);
    }

    private void OnAudioPlaybackStateChanged(HistoryPlaybackSnapshot snapshot)
    {
        if (snapshot.IsPlaying)
        {
            _filePlayer?.Pause();
        }

        var previousId = _activePlaybackCardId;
        var nextId = snapshot.ActiveEntryId;
        _lastPlaybackSnapshot = snapshot;
        _activePlaybackCardId = nextId;

        if (previousId is { } prev && prev != nextId && _renderedItemsById.TryGetValue(prev, out var prevCard))
        {
            prevCard.SetPlaybackSnapshot(snapshot);
        }

        if (nextId is { } next && _renderedItemsById.TryGetValue(next, out var nextCard))
        {
            nextCard.SetPlaybackSnapshot(snapshot);
        }

        UpdateMeetingPlaybackUi(snapshot);
    }

    private void OnAudioPlaybackFailed(Guid entryId, string message) => SetCardInlineNotice(entryId, message);

    private async void CardDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepolishing || _isBulkDeletingHistory
            || ResolveCardDataContext(sender) is not { } selected)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            RequestedTheme = WindowRoot.ActualTheme,
            Title = Loc.T("Delete dictation?"),
            Content = Loc.T("This permanently removes this dictation and its saved audio recording from local history."),
            PrimaryButtonText = Loc.T("Delete dictation"),
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (selected.IsMeeting)
        {
            // Removing a meeting's card removes the meeting, so it asks what the meeting page asks.
            dialog.Title = HistoryDeleteCopy.Meeting.Title;
            dialog.Content = HistoryDeleteCopy.Meeting.Body;
            dialog.PrimaryButtonText = HistoryDeleteCopy.Meeting.Confirm;
        }

        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary)
        {
            return;
        }

        _audioPlayback.Stop(selected.Id);
        var result = await _session.History.DeleteEntryAsync(selected.Id).ConfigureAwait(true);
        if (result.Closing || _session.Closing)
        {
            return;
        }

        if (result.Succeeded)
        {
            CleanupEntryUiState(selected.Id);
            await RefreshHistoryAsync(showLoadingState: false).ConfigureAwait(true);
        }
        else
        {
            ShowMessage(Loc.T("History could not be changed"), Loc.T("The private history file was left untouched."), InfoBarSeverity.Error);
        }
    }

    private async void CardKeepButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepolishing || _isBulkDeletingHistory
            || sender is not FrameworkElement element
            || element.DataContext is not HistoryItemViewModel selected)
        {
            return;
        }

        var result = await _session.History.KeepEntryAsync(selected.Id).ConfigureAwait(true);
        if (result.Closing || _session.Closing)
        {
            return;
        }

        if (result.Succeeded)
        {
            await RefreshHistoryAsync(showLoadingState: false).ConfigureAwait(true);
            ShowMessage(Loc.T("History entry kept"), Loc.T("Its 24-hour Escape Recovery expiry was removed."), InfoBarSeverity.Success);
        }
        else
        {
            ShowMessage(Loc.T("History could not be changed"), Loc.T("The private history file was left untouched."), InfoBarSeverity.Error);
        }
    }

    private void RefreshCardSelectionVisuals()
    {
        foreach (var item in _renderedHistoryItems)
        {
            item.SetSelectionState(_isHistorySelectionMode, _selectedHistoryIds.Contains(item.Id));
        }
    }

    private void UpdateHistorySelectionDependentButtons()
    {
        if (HistoryList is null || ClearHistoryButton is null)
        {
            return;
        }

        var busy = _isRepolishing || _isBulkDeletingHistory;
        var activePasteId = _activeHistoryCardId is { } tracked
            && _renderedItemsById.ContainsKey(tracked)
            ? tracked
            : _renderedHistoryItems.FirstOrDefault()?.Id;
        foreach (var item in _renderedHistoryItems)
        {
            item.SetOperationState(
                busy,
                _repolishingHistoryEntryId == item.Id,
                item.Id == activePasteId,
                _audioExportWorkflow.IsExporting(item.Id),
                _subtitleExportWorkflow.IsExporting(item.Id));
        }

        // A set-aside damaged file still holds what was dictated, so there is something to delete.
        var canDeleteAll = (_historyTotalStoredCount > 0 || _historyHasKeptDamagedFile) && !busy;
        ClearHistoryButton.IsEnabled = canDeleteAll;
        if (HistoryMoreDeleteAllItem is not null)
        {
            HistoryMoreDeleteAllItem.IsEnabled = canDeleteAll;
        }
        if (DeleteSelectedHistoryButton is not null)
        {
            DeleteSelectedHistoryButton.IsEnabled = _selectedHistoryIds.Count > 0 && !busy;
        }
        if (HistorySelectAllButton is not null)
        {
            // The same rule the click uses: every entry the search and filters match is ticked.
            var allSelected = _historyMatchingCount > 0 && _selectedHistoryIds.Count == _historyMatchingCount;
            HistorySelectAllButton.IsEnabled = _historyMatchingCount > 0 && !busy;
            HistorySelectAllButton.Content = allSelected ? Loc.T("Deselect all matching") : Loc.T("Select all matching");
        }
        if (HistorySelectionCountText is not null)
        {
            HistorySelectionCountText.Text = HistoryDiaryPresentation.FormatSelectionCount(_selectedHistoryIds.Count);
        }
        if (HistorySelectionDetailText is not null)
        {
            HistorySelectionDetailText.Text = !string.IsNullOrWhiteSpace(_lastBulkDeletionSummary)
                ? _lastBulkDeletionSummary
                : Loc.T("Tick cards below, or use Select all matching.");
        }
    }

    internal HistoryPolishReadiness GetCurrentPolishReadiness()
    {
        if (_settings is null)
        {
            return HistoryPlaybackPresentation.DescribePolishReadiness(
                PolishProvider.None,
                modelId: null,
                isEgOneReady: false,
                isOllamaEndpointValid: false,
                hasCloudCredential: false,
                isCloudKeyRejected: false);
        }

        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        var modelId = provider == PolishProvider.S1Mini
            ? EnviousWispr.Core.Polish.EgOneModelCatalog.S1MiniId
            : provider == PolishProvider.EgOne
            ? ResolveSelectedEgOneModelId()
            : (!string.IsNullOrWhiteSpace(_selectedPolishModelId)
                ? _selectedPolishModelId
                : _settings.Preferences.Polish.ModelId);
        var normalizedEgId = EnviousWispr.Core.Polish.EgOneModelCatalog.NormalizeOrDefault(modelId);
        var isEgOneReady = provider.IsBuiltInLocal()
            && _egOneServerExecutableExists
            && _egOneModelStates.TryGetValue(normalizedEgId, out var egState)
            && egState.IsInstalled;
        var ollamaEndpoint = OllamaEndpointTextBox is not null && !string.IsNullOrWhiteSpace(OllamaEndpointTextBox.Text)
            ? OllamaEndpointTextBox.Text
            : _settings.Preferences.Polish.OllamaEndpoint;
        var isOllamaEndpointValid = provider == PolishProvider.Ollama
            && OllamaEndpointPolicy.TryNormalize(ollamaEndpoint, out _);
        var hasCloudCredential = IsCloudProvider(provider)
            && _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
        var isCloudKeyRejected = IsCloudProvider(provider)
            && !(provider == PolishProvider.OpenAI && _openAiAuthMode == OpenAiAuthMode.ChatGptPlan)
            && _cloudKeyRejectedProvider == provider;
        var isCloudModelUnavailable = IsCloudProvider(provider)
            && _cloudUnavailableModel is { } unavailable
            && unavailable.Provider == provider
            && string.Equals(unavailable.ModelId, modelId, StringComparison.OrdinalIgnoreCase);
        var (chatGptSession, _, chatGptStorageUnreadable) = GetChatGptAuthState();

        return HistoryPlaybackPresentation.DescribePolishReadiness(
            provider,
            modelId,
            isEgOneReady,
            isOllamaEndpointValid,
            hasCloudCredential,
            isCloudKeyRejected,
            isCloudModelUnavailable,
            provider == PolishProvider.OpenAI ? _openAiAuthMode : OpenAiAuthMode.ApiKey,
            chatGptSession,
            chatGptStorageUnreadable);
    }

    private void UpdateHistoryPolishState()
    {
        UpdateHistoryStatusCards();
        RefreshTranscribeFilePage();
        UpdateSidebarNavigationVisuals();
        var readiness = GetCurrentPolishReadiness();
        foreach (var item in _renderedHistoryItems)
        {
            item.SetPolishReadiness(readiness);
        }
    }

    private void UpdateHistoryListVisibility(string query, int itemCount)
    {
        var hasItems = itemCount > 0;
        var hasQuery = !string.IsNullOrWhiteSpace(query);
        var hasDateFilter = _historyDateRangeFilter != HistoryDateRangeFilter.AnyTime;
        var hasAppFilter = !string.IsNullOrWhiteSpace(_historyAppFilter);
        var hasFilters = hasQuery || hasDateFilter;
        hasFilters |= hasAppFilter;
        var showFilteredEmpty = !hasItems && (_historyTotalStoredCount > 0 && hasFilters || hasQuery);
        var historyUnavailable = _historyLoadStatus is HistoryLoadStatus.Invalid or HistoryLoadStatus.Unavailable;
        ShowCard(HistoryLoadingState, _isHistoryLoading);
        ShowCard(HistoryList, !_isHistoryLoading && hasItems);
        ShowCard(HistoryEmptyState, !_isHistoryLoading && !hasItems && !showFilteredEmpty && !historyUnavailable);
        ShowCard(HistorySearchEmptyState, !_isHistoryLoading && showFilteredEmpty && !historyUnavailable);

        ShowCard(HistoryUnavailableState, !_isHistoryLoading && !hasItems && historyUnavailable);

        if (!_isHistoryLoading && !hasItems && !historyUnavailable)
        {
            if (showFilteredEmpty)
            {
                UpdateFilteredEmptyHistoryPresentation(query, hasQuery);
            }
            else
            {
                UpdateTabEmptyHistoryPresentation();
            }
        }

        if (!hasItems && historyUnavailable)
        {
            HistoryUnavailableDescription.Text = _historyLoadStatus == HistoryLoadStatus.Invalid
                ? Loc.T("The local history file is invalid. It was left untouched for recovery.")
                : Loc.T("Windows could not open the private history file. It was left untouched.");
        }

        var normalisedQuery = query.Trim().ToLowerInvariant();
        var filterKey = $"{(int)_historyKindFilter}:{(int)_historyDateRangeFilter}:{_historyAppFilter ?? string.Empty}";
        var terminal = _isHistoryLoading
            ? null
            : historyUnavailable ? "unavailable"
            : hasItems ? $"loaded:{itemCount}:{normalisedQuery}:{filterKey}"
            : showFilteredEmpty ? $"no-matches:{normalisedQuery}:{filterKey}"
            : "empty";

        _pendingHistoryAnnouncement = terminal;
        if (hasQuery && terminal is not null)
        {
            _historyAnnounceDebounce.Stop();
            _historyAnnounceDebounce.Start();
            return;
        }

        _historyAnnounceDebounce.Stop();
        AnnounceHistoryStateIfChanged(terminal, historyUnavailable, hasItems, showFilteredEmpty, itemCount);
    }

    /// <summary>Announces the history outcome, if it is one nobody has been told yet.</summary>
    private void AnnounceHistoryStateIfChanged(
        string? terminal,
        bool historyUnavailable,
        bool hasItems,
        bool hasQuery,
        int itemCount)
    {
        if (terminal is null)
        {
            _lastAnnouncedHistoryState = null;
        }
        else if (!string.Equals(terminal, _lastAnnouncedHistoryState, StringComparison.Ordinal))
        {
            var announced = historyUnavailable
                ? AnnounceLiveRegion(HistoryUnavailableTitle)
                : hasItems
                    ? AnnounceHistoryCount(itemCount)
                    : hasQuery
                        ? AnnounceLiveRegion(HistorySearchEmptyTitle)
                        : AnnounceLiveRegion(HistoryEmptyTitle);

            if (announced)
            {
                _lastAnnouncedHistoryState = terminal;
            }
        }
    }

    /// <summary>Announces the history outcome when the page becomes visible.</summary>
    private void OnHistoryAnnounceDue(object? sender, object e)
    {
        _historyAnnounceDebounce.Stop();
        AnnounceHistoryOnPageShown();
    }

    /// <summary>Says whatever history result is still waiting, if anything can hear it now.</summary>
    public void AnnouncePendingHistoryState() => AnnounceHistoryOnPageShown();

    private void AnnounceHistoryOnPageShown()
    {
        if (_isHistoryLoading || _pendingHistoryAnnouncement is null || !AppWindow.IsVisible)
        {
            return;
        }

        var hasFilteredEmpty = HistorySearchEmptyState.Visibility == Visibility.Visible;
        AnnounceHistoryStateIfChanged(
            _pendingHistoryAnnouncement,
            _historyLoadStatus is HistoryLoadStatus.Invalid or HistoryLoadStatus.Unavailable,
            HistoryList.Visibility == Visibility.Visible,
            hasFilteredEmpty,
            _renderedHistoryItems.Count);
    }

    /// <summary>The last history outcome a screen reader was told about.</summary>
    private string? _lastAnnouncedHistoryState;

    /// <summary>The outcome waiting to be announced, if the page or the typing is not ready.</summary>
    private string? _pendingHistoryAnnouncement;

    /// <summary>Holds a search result back until the typing stops.</summary>
    private readonly DispatcherTimer _historyAnnounceDebounce = new()
    {
        Interval = TimeSpan.FromMilliseconds(600),
    };

    /// <summary>Announces how many dictations the list is showing.</summary>
    private bool AnnounceHistoryCount(int itemCount)
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            HistoryList,
            Loc.Plural(itemCount, "Transcript history, {0} dictation.", "Transcript history, {0} dictations."));
        return AnnounceLiveRegion(HistoryList);
    }

    private string? ResolveRecordingPath(DictationHistoryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.AudioFileName)
            || string.IsNullOrWhiteSpace(DictationRecordingsDirectory)
            || Path.IsPathRooted(entry.AudioFileName)
            || !string.Equals(Path.GetFileName(entry.AudioFileName), entry.AudioFileName, StringComparison.Ordinal))
        {
            return null;
        }

        var root = Path.GetFullPath(DictationRecordingsDirectory);
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, entry.AudioFileName));
        return full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) && File.Exists(full)
            ? full
            : null;
    }

    private void ScheduleMissingWaveformLoads(List<(Guid EntryId, string FileName, string Path)> items)
    {
        if (items.Count == 0 || _shuttingDownProductWindows)
        {
            return;
        }

        _waveformLoadCts ??= new CancellationTokenSource();
        var token = _waveformLoadCts.Token;
        var generation = Volatile.Read(ref _waveformLoadGeneration);

        _ = Task.Run(() =>
        {
            foreach (var (entryId, fileName, path) in items)
            {
                if (_shuttingDownProductWindows || token.IsCancellationRequested || generation != Volatile.Read(ref _waveformLoadGeneration))
                {
                    return;
                }

                if (!WaveFile.TryAnalyzeFile(path, HistoryPlaybackPresentation.DefaultWaveformBarCount, out var peaks, out var durationMs))
                {
                    DispatcherQueue?.TryEnqueue(() => _waveformLoadInFlight.Remove(entryId));
                    continue;
                }

                var normalized = HistoryPlaybackPresentation.NormalizeOrFallbackPeaks(
                    peaks,
                    HistoryPlaybackPresentation.DefaultWaveformBarCount);
                DispatcherQueue?.TryEnqueue(() =>
                {
                    _waveformLoadInFlight.Remove(entryId);
                    if (_shuttingDownProductWindows
                        || token.IsCancellationRequested
                        || generation != Volatile.Read(ref _waveformLoadGeneration))
                    {
                        return;
                    }

                    _waveformCache[entryId] = (fileName, normalized, durationMs);
                    if (_renderedItemsById.TryGetValue(entryId, out var card)
                        && string.Equals(card.Entry.AudioFileName, fileName, StringComparison.Ordinal))
                    {
                        card.SetWaveformData(normalized, durationMs);
                    }
                });
            }
        }, token);
    }

    private void UpdateHistorySearchScopeUi()
    {
        if (HistorySearchBox is null)
        {
            return;
        }

        var prompt = HistoryDiaryPresentation.SearchPlaceholder(_historyKindFilter);
        HistorySearchBox.PlaceholderText = prompt;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HistorySearchBox, prompt);
    }

    private void UpdateInlineClearHistorySearchState(bool hasText)
    {
        if (InlineClearHistorySearchButton is null)
        {
            return;
        }

        InlineClearHistorySearchButton.Opacity = hasText ? 1.0 : 0.0;
        InlineClearHistorySearchButton.IsEnabled = hasText;
        InlineClearHistorySearchButton.IsHitTestVisible = hasText;
        InlineClearHistorySearchButton.IsTabStop = hasText;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(
            InlineClearHistorySearchButton,
            hasText
                ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Control
                : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
    }
}
