using EnviousWispr.App.Controls;
using EnviousWispr.App.Services;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App;

/// <summary>Dictation history diary, search, filtering, re-polish, playback, and recovery card UI.</summary>
public sealed partial class MainWindow
{
    /// <param name="undoOffered">
    /// The text is an Escape Recovery whose one-shot Undo still stands: the card speaks macOS's words for it,
    /// the pill's title and the announcement that names both ways back, and shows the Undo button.
    /// </param>
    public void SetRecoveredText(RecoveryTextLoadResult result, bool undoOffered = false)
    {
        if (result.Status == RecoveryTextLoadStatus.Found && result.Record is not null)
        {
            RecoveryTextBox.Text = result.Record.Text;
            RecoveryCard.Visibility = Visibility.Visible;
            if (undoOffered)
            {
                RecoveryTitleText.Text = EscapeRecoveryCardTitle;
                RecoveryBodyText.Text = EscapeRecoveryUndoBody;
                UndoRecoveryButton.Visibility = Visibility.Visible;
                UndoRecoveryButton.IsEnabled = true;
                return;
            }

            ResetRecoveryCardWords();
            if (result.Record.HeldThisRun)
            {
                // Said just now, not found after a restart: the earlier-run words would be untrue (#646).
                RecoveryTitleText.Text = Loc.T("Dictation not pasted");
                RecoveryBodyText.Text = Loc.T("Copy it here. It will not be pasted automatically.");
                AutomationProperties.SetName(RecoveryCard, RecoveryTitleText.Text);
                return;
            }

            SetOnboardingReliabilityNotice(
                Loc.T("Interrupted dictation recovered"),
                Loc.T("Finish setup, then review or copy the private recovery text on History. It will not be pasted automatically."));
            return;
        }

        ClearRecoveredText();
        if (result.Status == RecoveryTextLoadStatus.Invalid)
        {
            SetOnboardingReliabilityNotice(
                Loc.T("Recovery data needs attention"),
                Loc.T("The encrypted recovery file is invalid. It was preserved and no text was exposed."));
            ShowMessage(
                Loc.T("Recovery data needs attention"),
                Loc.T("The encrypted recovery file is invalid. It was preserved and no text was exposed."),
                InfoBarSeverity.Warning);
        }
        else if (result.Status == RecoveryTextLoadStatus.Unavailable)
        {
            SetOnboardingReliabilityNotice(
                Loc.T("Recovery storage is unavailable"),
                Loc.T("Windows could not open the encrypted recovery file. Dictation remains available."));
            ShowMessage(
                Loc.T("Recovery storage is unavailable"),
                Loc.T("Windows could not open the encrypted recovery file. Dictation remains available."),
                InfoBarSeverity.Warning);
        }
    }

    /// <summary>Says a dictation was lost, and only when one actually was.</summary>
    /// <remarks>
    /// THIS REPLACES A BANNER THAT ACCUSED THE PRODUCT ON A NUMBER IT COULD NOT JUSTIFY. Home used
    /// to read "EnviousWispr did not close properly last time" plus "That has now happened N times
    /// in a row" whenever the previous run left no clean-exit flag. Nothing in this app can tell a
    /// fault from a closed laptop, a Restart chosen from the Start menu, a log off or Task Manager,
    /// so the tally was not evidence of anything, and on the test machine it reached nineteen with
    /// almost all of it a build script releasing a file lock.
    ///
    /// AND YET SOMETHING HAD TO STAY, WHICH IS THE HALF THAT NEARLY GOT LOST. Recovery text is
    /// written only after transcription finishes, so a stop DURING a dictation leaves nothing to
    /// restore and reads exactly like an idle restart. That is the one case where a person must be
    /// told, because their words are gone and only they can say them again. StartupNoticeDecision
    /// separates the two, and this is only ever raised for the second.
    ///
    /// NO COUNT, AND NO BLAME. It says what happened to their dictation and what they may have to
    /// do, which is the whole of what they can act on.
    /// </remarks>
    public void SetPossiblyLostDictationNotice()
    {
        var title = Loc.T("A dictation may not have finished");
        var message = Loc.T(
            "EnviousWispr stopped while a dictation was in progress, and there was nothing saved to "
            + "restore. You may need to say it again.");
        ShowMessage(title, message, InfoBarSeverity.Warning);
        SetOnboardingReliabilityNotice(title, message);
    }

    public void ClearRecoveredText()
    {
        RecoveryTextBox.Text = string.Empty;
        RecoveryCard.Visibility = Visibility.Collapsed;
        ResetRecoveryCardWords();
    }

    // macOS's words for an Escape Recovery: the pill's title, and its spoken offer after the title.
    private static string EscapeRecoveryCardTitle => Loc.T("Dictation cancelled");
    private static string EscapeRecoveryUndoBody => Loc.T("Press Undo to get it back, or find it in History.");

    /// <summary>The card's words for text found after an unfinished run, and no Undo.</summary>
    private void ResetRecoveryCardWords()
    {
        RecoveryTitleText.Text = Loc.T("Recovered unfinished dictation");
        RecoveryBodyText.Text =
            Loc.T("EnviousWispr found text that had not reached its destination before the previous run ended. "
            + "Review it here; it will never be pasted automatically.");
        AutomationProperties.SetName(RecoveryCard, RecoveryTitleText.Text);
        UndoRecoveryButton.Visibility = Visibility.Collapsed;
    }

    /// <summary>What a paste of a saved dictation came to, in this window, and whether Home's Undo still stands.</summary>
    /// <remarks>
    /// ONE-SHOT ON SCREEN AS WELL AS IN THE OWNER. The button goes the moment the offer is spent (used, or its
    /// copy moved on) and is live again only when a refusal left the offer standing. A landed paste says
    /// nothing here: the words arriving in front of the person say it, and Home's copy has already gone.
    /// </remarks>
    public void ShowSavedDictationPasteResult(
        SavedDictationPasteAction action,
        SavedDictationPasteOutcome? outcome,
        SessionHoldAttempt? refusal,
        bool undoStanding,
        bool clipboardNotRestored,
        string? copiedBecause)
    {
        var undo = action == SavedDictationPasteAction.Undo;
        if (RecoveryCard.Visibility == Visibility.Visible && UndoRecoveryButton.Visibility == Visibility.Visible)
        {
            UndoRecoveryButton.IsEnabled = undoStanding;
            if (!undoStanding)
            {
                UndoRecoveryButton.Visibility = Visibility.Collapsed;
                RecoveryBodyText.Text = Loc.T("Copy it from here, or find it in History.");
            }
        }

        if (refusal is not null)
        {
            SurfacePasteNotice(
                action,
                Loc.T("Could not paste right now"),
                SavedDictationPasteRefusalSentence(refusal),
                HistoryPasteNoticeTone.Informational);
            return;
        }

        // THE ONE LANDED PASTE THAT SAYS SOMETHING HERE (#242): the paste borrowed the clipboard and could not give
        // it back, so it may now hold these words instead of what the person had copied. A paste that failed with
        // the clipboard in that state says both.
        if (clipboardNotRestored)
        {
            if (outcome == SavedDictationPasteOutcome.Pasted)
            {
                ShowMessage(
                    Loc.T("Pasted, but your clipboard could not be restored"),
                    Loc.T("It may now hold this dictation instead of what you had copied."),
                    InfoBarSeverity.Warning);
            }
            else
            {
                ShowMessage(
                    Loc.T("Your dictation could not be pasted"),
                    Loc.T("Nothing was typed, and your clipboard could not be restored. Copy it from History instead."),
                    InfoBarSeverity.Error);
            }

            return;
        }

        switch (outcome)
        {
            case SavedDictationPasteOutcome.KeptOnClipboard:
                SurfacePasteNotice(
                    action,
                    Loc.T("Dictation placed on clipboard"),
                    // THE LIVE DICTATION'S SENTENCE FOR THE SAME REASON (#715). With none it is Undo's copy: no field to return to.
                    copiedBecause ?? Loc.T("Could not return to the previous app, so your words are on the clipboard instead."),
                    HistoryPasteNoticeTone.Warning);
                break;
            case SavedDictationPasteOutcome.MayHavePasted:
                SurfacePasteNotice(
                    action,
                    Loc.T("Paste could not be confirmed"),
                    undo
                        ? Loc.T("Could not confirm the paste. Check the app before trying again; the copy is still here.")
                        : Loc.T("Could not confirm the paste. Check the app before trying again."),
                    HistoryPasteNoticeTone.Warning);
                break;
            case SavedDictationPasteOutcome.NoLongerAvailable:
                SurfacePasteNotice(
                    action,
                    Loc.T("Dictation is no longer available"),
                    Loc.T("This dictation was deleted or expired, so nothing was pasted."),
                    HistoryPasteNoticeTone.Informational);
                break;
            case SavedDictationPasteOutcome.DictationInProgress or SavedDictationPasteOutcome.Busy:
                SurfacePasteNotice(
                    action,
                    Loc.T("Could not paste right now"),
                    Loc.T("EnviousWispr is busy with a dictation. Try again in a moment."),
                    HistoryPasteNoticeTone.Informational);
                break;
            case SavedDictationPasteOutcome.NoTarget:
                SurfacePasteNotice(
                    action,
                    Loc.T("No active target to paste into"),
                    undo
                        ? Loc.T("The app you were dictating into has closed. Copy the text from here instead.")
                        : Loc.T("Click into the app you want it in, then try Paste again."),
                    HistoryPasteNoticeTone.Warning);
                break;
            case SavedDictationPasteOutcome.Failed:
                SurfacePasteNotice(
                    action,
                    Loc.T("Dictation could not be pasted"),
                    Loc.T("Could not paste into that app. Copy the text instead."),
                    HistoryPasteNoticeTone.Error);
                break;
        }
    }

    private void SurfacePasteNotice(
        SavedDictationPasteAction action,
        string title,
        string sentence,
        HistoryPasteNoticeTone tone)
    {
        var isTargetCardRendered = _lastPasteRequestedEntryId is { } targetId
            && _renderedItemsById.ContainsKey(targetId);
        var plan = HistoryPlaybackPresentation.PlanSavedDictationPasteNotice(
            isUndoAction: action == SavedDictationPasteAction.Undo,
            isRecoveryCardVisible: RecoveryCard.Visibility == Visibility.Visible,
            lastPasteRequestedEntryId: _lastPasteRequestedEntryId,
            isTargetCardRendered: isTargetCardRendered,
            title: title,
            sentence: sentence,
            tone: tone);

        switch (plan.Target)
        {
            case HistoryPasteNoticeTarget.RecoveryCard:
                RecoveryBodyText.Text = plan.Sentence;
                break;

            case HistoryPasteNoticeTarget.CardInline when plan.TargetEntryId is { } entryId:
                SetCardInlineNotice(entryId, plan.Sentence);
                break;

            default:
                var severity = plan.Tone switch
                {
                    HistoryPasteNoticeTone.Error => InfoBarSeverity.Error,
                    HistoryPasteNoticeTone.Warning => InfoBarSeverity.Warning,
                    _ => InfoBarSeverity.Informational,
                };
                ShowMessage(plan.Title, plan.Sentence, severity);
                break;
        }
    }

    /// <summary>Why a paste could not start, in the words the other refusals use.</summary>
    private static string SavedDictationPasteRefusalSentence(SessionHoldAttempt refusal) => refusal switch
    {
        { Refusal: SessionHoldRefusal.Dictation } => Loc.T("A dictation is running. Try again when it finishes."),
        { HeldBy: SessionHolder.UpdateApply } => Loc.T("EnviousWispr is updating. Try again when it finishes."),
        { HeldBy: SessionHolder.LastDictationReuse } => Loc.T("EnviousWispr is pasting your last dictation. Try again in a moment."),
        { HeldBy: SessionHolder.FileTranscription } => Loc.T("A file is being transcribed. Try again when it finishes."),
        { HeldBy: SessionHolder.DataDeletion } => Loc.T("EnviousWispr is deleting your data and will close."),
        { HeldBy: SessionHolder.SpeechEngineSwitch } => Loc.T("EnviousWispr is updating its speech engine. Try again in a moment."),
        { HeldBy: SessionHolder.SavedDictationPaste } => Loc.T("EnviousWispr is pasting your dictation. Try again in a moment."),
        { HeldBy: SessionHolder.AppRelaunch } => Loc.T("EnviousWispr is relaunching. Try again when it is back."),
        _ => Loc.T("EnviousWispr is closing."),
    };

    private void UndoRecoveryButton_Click(object sender, RoutedEventArgs e)
    {
        // ONE PRESS: greyed at once, so a double click asks once. The owner's exchange is the guarantee;
        // this is the picture of it.
        UndoRecoveryButton.IsEnabled = false;
        RecoveryUndoRequested?.Invoke();
    }


    private bool _copyingRecovery;

    /// <remarks>
    /// COPYING IS DEALING WITH IT. Once the recovered words are on the clipboard and the encrypted
    /// copy has been removed, the card closes and the app forgets the pending recovery so no stale
    /// banner stays behind. If deletion fails, keep the card visible and pending so the user can
    /// review or retry removing it.
    /// </remarks>
    private async void CopyRecoveryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_copyingRecovery)
        {
            return;
        }

        var recovered = RecoveryTextBox.Text;
        if (string.IsNullOrWhiteSpace(recovered))
        {
            return;
        }

        _copyingRecovery = true;
        var recoveryCopyVersion = ++_recoveryCopyResetVersion;
        ResetRecoveryCopyButtonVisuals();
        ClearRecoveryCopyAnswer();
        try
        {
            var copied = await WindowsClipboardText.TryCopyAsync(recovered).ConfigureAwait(true);
            if (_session.Closing)
            {
                return;
            }

            if (!copied)
            {
                ShowRecoveryCopyAnswer(ClipboardBusyMessage);
                AnnounceClipboardBusy(RecoveryTextBox);
                return;
            }

            // A cancelled dictation can put other words on the card while the copy waits: those were not
            // copied, so they are not removed.
            if (!string.Equals(RecoveryTextBox.Text, recovered, StringComparison.Ordinal))
            {
                return;
            }

            if (CopyRecoveryIcon is not null)
            {
                CopyRecoveryIcon.Glyph = "\uE73E";
            }
            if (CopyRecoveryLabel is not null)
            {
                CopyRecoveryLabel.Text = Loc.T("Copied");
            }
            AnnounceCopied(RecoveryTextBox);

            var recoveryDeleted = await _session.History.DeleteRecoveryAsync().ConfigureAwait(true);
            if (_session.Closing)
            {
                return;
            }

            if (recoveryDeleted)
            {
                ClearRecoveredText();
                ClearOnboardingReliabilityNotice();
                RecoveryCleared?.Invoke();
                ResetRecoveryCopyButtonVisuals();
            }
            else
            {
                ShowRecoveryCopyAnswer(Loc.T("Copied to clipboard. The encrypted recovery file could not be removed yet."));
                _ = ResetRecoveryCopyButtonAfterDelayAsync(recoveryCopyVersion);
            }
        }
        finally
        {
            _copyingRecovery = false;
        }
    }

    private async Task ResetRecoveryCopyButtonAfterDelayAsync(int expectedVersion)
    {
        await Task.Delay(2000).ConfigureAwait(true);
        if (_shuttingDownProductWindows || _recoveryCopyResetVersion != expectedVersion)
        {
            return;
        }

        ResetRecoveryCopyButtonVisuals();
    }

    private void ResetRecoveryCopyButtonVisuals()
    {
        if (CopyRecoveryIcon is not null)
        {
            CopyRecoveryIcon.Glyph = "\uE8C8";
        }
        if (CopyRecoveryLabel is not null)
        {
            CopyRecoveryLabel.Text = Loc.T("Copy recovered text");
        }
    }

    private async void DeleteRecoveryButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(RecoveryTextBox.Text))
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = Loc.T("Delete the recovered dictation?"),
            Content = Loc.T("This permanently removes the encrypted recovery copy from this PC. It does not change history or clipboard contents."),
            PrimaryButtonText = Loc.T("Delete recovery copy"),
            PrimaryButtonStyle = (Style)Application.Current.Resources["BrandDestructiveButtonStyle"],
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary)
        {
            return;
        }

        var recoveryDeleted = await _session.History.DeleteRecoveryAsync().ConfigureAwait(true);
        if (_session.Closing)
        {
            return;
        }

        if (recoveryDeleted)
        {
            ClearRecoveredText();
            ClearOnboardingReliabilityNotice();
            RecoveryCleared?.Invoke();
            ShowMessage(
                Loc.T("Recovery copy deleted"),
                Loc.T("The encrypted local recovery copy was removed."),
                InfoBarSeverity.Success);
        }
        else
        {
            ShowMessage(
                Loc.T("Recovery copy could not be deleted"),
                Loc.T("Windows left the encrypted recovery file untouched."),
                InfoBarSeverity.Error);
        }
    }

    private void UpdateHistoryStatusCards()
    {
        if (HistoryDetailReadyHotkeyText is not null && _settings is not null)
        {
            HistoryDetailReadyHotkeyText.Text = Loc.Format("Keybind: {0}", HotkeyGestureText.Readable(_settings.Preferences.Dictation.PushToTalkGesture));
        }
    }

    private void CleanupEntryUiState(Guid entryId)
    {
        _selectedHistoryIds.Remove(entryId);
        _expandedTranscriptIds.Remove(entryId);
        _expandedWaveformIds.Remove(entryId);
        _showingEditsIds.Remove(entryId);
        _editsViewModes.Remove(entryId);
        _copyPrimaryResetVersions.Remove(entryId);
        _cardInlineNotices.Remove(entryId);
        _rerunLines.Remove(entryId);
        _rerunUndos.Forget(entryId);
        _inlineNoticeVersions.Remove(entryId);
        _waveformCache.Remove(entryId);
        _waveformLoadInFlight.Remove(entryId);
        if (_activeHistoryCardId == entryId)
        {
            _activeHistoryCardId = null;
        }
        if (_lastPasteRequestedEntryId == entryId)
        {
            _lastPasteRequestedEntryId = null;
        }
    }

    private void HistoryAppFilterFlyout_Opening(object sender, object e)
    {
        if (_shuttingDownProductWindows || _session.Closing || HistoryAppFilterFlyout is null)
        {
            return;
        }

        var kindAtOpen = _historyKindFilter;
        var cachedApps = _cachedHistoryAppsByKind.GetValueOrDefault(kindAtOpen) ?? [];
        PopulateHistoryAppFilterFlyoutItems(cachedApps);

        if (!_cachedHistoryAppsByKind.ContainsKey(kindAtOpen))
        {
            _ = RefreshHistoryAppFilterCacheAsync(kindAtOpen);
        }
    }

    private async Task RefreshHistoryAppFilterCacheAsync(HistoryKindFilter kindAtOpen)
    {
        IReadOnlyList<string> apps;
        try
        {
            apps = await _session.History.QueryDistinctTargetAppsAsync(kindAtOpen).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        _cachedHistoryAppsByKind[kindAtOpen] = apps;
        if (_shuttingDownProductWindows
            || _session.Closing
            || kindAtOpen != _historyKindFilter
            || HistoryAppFilterFlyout is not { IsOpen: true })
        {
            return;
        }

        PopulateHistoryAppFilterFlyoutItems(apps);
    }

    private void PopulateHistoryAppFilterFlyoutItems(IReadOnlyList<string> apps)
    {
        if (HistoryAppFilterFlyout is null)
        {
            return;
        }

        HistoryAppFilterFlyout.Items.Clear();
        var anyItem = new MenuFlyoutItem { Text = Loc.T("Any app"), Tag = string.Empty };
        if (string.IsNullOrWhiteSpace(_historyAppFilter))
        {
            anyItem.Icon = new FontIcon { Glyph = "\uE73E" };
        }

        anyItem.Click += HistoryAppFilterItem_Click;
        HistoryAppFilterFlyout.Items.Add(anyItem);

        if (apps.Count > 0)
        {
            HistoryAppFilterFlyout.Items.Add(new MenuFlyoutSeparator());
            foreach (var appName in apps)
            {
                var item = new MenuFlyoutItem
                {
                    Text = appName,
                    Tag = appName,
                };
                if (string.Equals(_historyAppFilter, appName, StringComparison.OrdinalIgnoreCase))
                {
                    item.Icon = new FontIcon { Glyph = "\uE73E" };
                }

                item.Click += HistoryAppFilterItem_Click;
                HistoryAppFilterFlyout.Items.Add(item);
            }
        }
    }

    private void HistoryAppFilterItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem item)
        {
            return;
        }

        var tag = item.Tag as string;
        _historyAppFilter = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim();
        _historyVisibleLimit = HistoryDiaryPresentation.DefaultPageSize;
        if (HistoryAppFilterText is not null)
        {
            HistoryAppFilterText.Text = _historyAppFilter ?? Loc.T("Any app");
        }

        UpdateHistoryFilterSegmentButtons();
        _ = RefreshHistoryAsync(showLoadingState: false);
    }

    private async Task ExportCardSubtitlesAsync(object sender, SubtitleFormat format)
    {
        if (_isRepolishing || _isBulkDeletingHistory
            || ResolveCardDataContext(sender) is not { } card
            || !card.HasTimingSidecar
            || !_subtitleExportWorkflow.TryBeginExport(card.Id, out var exportClaim) || exportClaim is null)
        {
            return;
        }

        try
        {
            UpdateHistorySelectionDependentButtons();
            var result = await WindowsHistoryExportService.ExportCardSubtitlesWithPickerAsync(
                this, card.Entry, TranscriptTimingStore, format, (id, ct) => _session.History.GetEntryAsync(id, ct), exportClaim.Token)
                .ConfigureAwait(true);

            if (result.Outcome == SubtitleSaveOutcome.Unavailable
                && result.UnavailableReason == SubtitleUnavailableReason.MissingOrInvalidTiming)
            {
                card.MarkTimingUnavailable();
            }

            if (result.Outcome == SubtitleSaveOutcome.Succeeded)
            {
                SetCardInlineNotice(card.Id, Loc.T("Saved subtitles."));
            }
            else if (result.Outcome != SubtitleSaveOutcome.Cancelled)
            {
                var message = result.ErrorMessage ?? Loc.T("Windows could not save the subtitle file. Choose another folder and try again.");
                ShowMessage(result.ErrorTitle ?? Loc.T("Subtitles could not be saved"), message, result.Outcome == SubtitleSaveOutcome.Unavailable ? InfoBarSeverity.Warning : InfoBarSeverity.Error);
                SetCardInlineNotice(card.Id, message);
            }
        }
        finally
        {
            exportClaim.Dispose();
            UpdateHistorySelectionDependentButtons();
        }
    }

    private void ReconcileHistoryRows(List<object> nextRows)
    {
        ReconcileHistoryRows(_historyRows, nextRows);
    }

    /// <summary>
    /// Incrementally reconciles history rows by stable identity (<see cref="HistoryItemViewModel.Id"/> or
    /// <see cref="HistoryDayHeaderViewModel.Day"/>) using O(1) prefix inserts/removals instead of rebuilding tail items.
    /// </summary>
    internal static void ReconcileHistoryRows(IList<object> currentRows, IReadOnlyList<object> nextRows)
    {
        HistoryDiaryPresentation.ReconcileRows(
            currentRows,
            nextRows,
            static row => row switch
            {
                HistoryItemViewModel item => (object)item.Id,
                HistoryDayHeaderViewModel header => header.Day,
                _ => row,
            },
            static (current, next) =>
                current is HistoryDayHeaderViewModel currentHeader
                && next is HistoryDayHeaderViewModel nextHeader
                && string.Equals(currentHeader.AccessibilityLabel, nextHeader.AccessibilityLabel, StringComparison.Ordinal));
    }

    private void ShowHistoryRepairNotice(HistoryRepairNotice notice)
    {
        var copy = HistoryRepairCopy.For(notice);
        if (copy is not null)
        {
            HistoryRepairNoticeBar.Title = copy.Title;
            HistoryRepairNoticeBar.Message = copy.Body;
        }

        HistoryRepairNoticeBar.Visibility = copy is null ? Visibility.Collapsed : Visibility.Visible;
        HistoryRepairNoticeBar.IsOpen = copy is not null;
    }

    private async void HistoryRepairNoticeBar_CloseButtonClick(InfoBar sender, object args)
    {
        sender.Visibility = Visibility.Collapsed;
        await _session.History.DismissRepairNoticeAsync().ConfigureAwait(true);
    }
}
