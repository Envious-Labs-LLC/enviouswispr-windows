using EnviousWispr.App.Controls;
using EnviousWispr.Core.Localization;
using System.Runtime.InteropServices;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing.Learning;
using EnviousWispr.Presentation;
using EnviousWispr.Services.UserData;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace EnviousWispr.App;

/// <summary>Dictionary word filtering, mass edit, alias suggestions, vocabulary packs, and word file/clipboard import and export.</summary>
public sealed partial class MainWindow
{
    private void HandleOpenQuickAdd(string? selection, string? message)
    {
        if (HeldForSetup())
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(selection))
        {
            var trimmedSelection = selection.Trim();
            OpenPage("dictionary", "your-words");
            _ = ShowWordEditorDialogAsync(
                existing: null,
                initialWord: trimmedSelection,
                initialAlias: trimmedSelection);
        }
        else
        {
            OpenPage("dictionary", "quick-add");
            ShowMessage(
                Loc.T("Add a word"),
                message ?? Loc.T("Highlight a word in another app and press the \"Add selected word to Dictionary\" shortcut, or choose Add word."),
                InfoBarSeverity.Warning);
        }
    }

    internal bool IsClosing => _session.Closing || _shuttingDownProductWindows;

    internal IReadOnlyList<CustomWordEntry> CurrentCustomWords =>
        _settings?.UserData?.EffectiveCustomWords() ?? (IReadOnlyList<CustomWordEntry>)Array.Empty<CustomWordEntry>();

    internal int CurrentUserWordCount => _settings?.UserData?.CustomWords.Count ?? 0;

    /// <summary>Removes every selected word, asking first when it is more than one.</summary>
    /// <remarks>
    /// ONE AT A TIME WAS THE WHOLE FEATURE, AND IT IS NOT ONE macOS HAS. Clearing a list of twenty
    /// imported words meant twenty selections and twenty presses, and the only thing stopping a
    /// person doing it in one go was the list refusing to hold more than one selection.
    ///
    /// THE CONFIRMATION IS FOR THE PLURAL CASE ONLY. Asking before removing a single word turns the
    /// ordinary action into two steps for no gain; asking before removing fifteen is the difference
    /// between a mistake somebody notices and one they have to rebuild by hand.
    /// </remarks>
    internal async void RemoveWordButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = _dictionaryPageView?.GetSelectedWords() ?? Array.Empty<CustomWordEntry>();
        if (selected.Length == 0)
        {
            ShowMessage(Loc.T("Select a word first"), Loc.T("Choose the dictionary rows you want to remove."), InfoBarSeverity.Informational);
            return;
        }

        if (selected.Length > 1 && !await ConfirmAsync(
            Loc.Format("Remove {0} words?", selected.Length),
            Loc.T("They are deleted from this PC. Nothing else changes, and you can add them again."),
            Loc.T("Remove them")).ConfigureAwait(true))
        {
            return;
        }

        // THE COUNT IS WHAT WAS REALLY REMOVED, NOT WHAT WAS SELECTED. Removal matches by identity,
        // so a row that another change replaced while this was waiting is no longer the row that was
        // chosen - it is left alone, correctly, and saying "removed" over the top of that tells
        // somebody a word is gone when it is still there.
        var removal = await CommitVocabularyAsync(_session.Vocabulary.RemoveWordsAndReportAsync(selected)).ConfigureAwait(true);
        if (!removal.Saved)
        {
            return;
        }

        var removedCount = removal.Value.Count;
        if (removedCount > 0)
        {
            WordsRemovedFromDictionary?.Invoke(removal.Value);
            RefreshLearnMemoryUi();
        }

        if (removedCount == 0)
        {
            ShowMessage(
                Loc.T("Nothing was removed"),
                Loc.T("Those words changed while this was saving. Select them again to remove them."),
                InfoBarSeverity.Warning);
            return;
        }

        ShowMessage(
            removedCount == 1 ? Loc.T("Dictionary entry removed") : Loc.Format("{0} dictionary entries removed", removedCount),
            removedCount < selected.Length
                ? Loc.Format("{0} of them changed while this was saving and were left alone.", selected.Length - removedCount)
                : Loc.T("The change was saved locally."),
            InfoBarSeverity.Success);
    }

    internal async void FocusAddWordButton_Click(object sender, RoutedEventArgs e) =>
        await OpenAddWordDialogAsync().ConfigureAwait(true);

    /// <summary>
    /// Reads a word list and reports what it found, without changing anything the user did not see.
    /// </summary>
    /// <remarks>
    /// The message names every outcome that occurred, including the ones that are NOT failures.
    /// A count of additions alone would let a file that was half unreadable report a clean import,
    /// which is the failure this whole feature is shaped to avoid.
    ///
    /// A conflict adds nothing. Overwriting a correction someone tuned by hand, silently, because
    /// a file they downloaded happened to disagree, is worse than importing nothing at all - so
    /// conflicts are reported and skipped rather than resolved on the user's behalf.
    /// </remarks>
    /// <summary>
    /// Offers the shipped word lists, one menu item each.
    /// </summary>
    /// <remarks>
    /// Built from the catalogue rather than declared in markup, so a pack added later appears
    /// without anyone remembering to add a row - the failure mode of a hand-written menu is that
    /// it is correct until it silently is not.
    ///
    /// Each item carries the pack's DESCRIPTION as its help text rather than its name twice, so a
    /// screen reader user hears what the list is for rather than a label they already heard.
    /// </remarks>
    private void RefreshVocabularyPacksPanel()
    {
        if (_dictionaryPageView is null || _settings is null)
        {
            return;
        }

        _dictionaryPageView.ApplyVocabularyPacks(
            _settings.UserData.EnabledVocabularyPackIds,
            _settings.UserData.VocabularyPackOverrides);
    }

    internal Task<SettingsSaveResult> SetVocabularyPackEnabledAsync(string packId, bool enabled) =>
        CommitVocabularyPackMutationAsync(_session.Vocabulary.SetVocabularyPackEnabledAsync(packId, enabled));

    internal Task<SettingsSaveResult> SetVocabularyPackWordEnabledAsync(string packId, string canonical, bool enabled) =>
        CommitVocabularyPackMutationAsync(_session.Vocabulary.SetVocabularyPackWordEnabledAsync(packId, canonical, enabled));

    internal Task<SettingsSaveResult> SetVocabularyPackWordAliasesAsync(
        string packId,
        string canonical,
        IReadOnlyList<string> aliases) =>
        CommitVocabularyPackMutationAsync(_session.Vocabulary.SetVocabularyPackWordAliasesAsync(packId, canonical, aliases));

    internal Task<SettingsSaveResult> RestoreVocabularyPackWordAsync(string packId, string canonical) =>
        CommitVocabularyPackMutationAsync(_session.Vocabulary.RestoreVocabularyPackWordAsync(packId, canonical));

    internal Task<SettingsSaveResult> RestoreVocabularyPackAsync(string packId) =>
        CommitVocabularyPackMutationAsync(_session.Vocabulary.RestoreVocabularyPackAsync(packId));

    internal Task<bool> ConfirmRestoreVocabularyPackAsync(string packName, int editedCount) =>
        ConfirmAsync(
            Loc.Format("Restore {0}?", packName),
            Loc.Format("This resets all {0} edited words in {1} back to their shipped defaults.", editedCount, packName),
            Loc.T("Restore all"));

    private async Task<SettingsSaveResult> CommitVocabularyPackMutationAsync(Task<SettingsSaveResult> mutation)
    {
        var result = await mutation.ConfigureAwait(true);
        if (!result.Saved)
        {
            // The page says the pack change was not saved; this adds why, once, on a start that cannot save.
            ExplainedNotSaved(result.Refusal);
            return result;
        }

        PublishSettings();
        ApplyUserDataRefresh(UserDataRefreshScope.VocabularyPacks);
        return result;
    }

    private Button BuildOfferButton(ImportConflictOffer offer)
    {
        var button = new Button { Content = offer.Label };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, offer.Label);
        button.Click += async (_, _) =>
        {
            if (await ReplaceConflictsAsync(offer.Replacements).ConfigureAwait(true))
            {
                return;
            }

            // THE OFFER COMES BACK WHEN THE SAVE DID NOT TAKE. The failure message clears the bar's
            // button along with the old sentence, so without this a refused replacement leaves the
            // user reading an error with the one thing that would retry it gone. An earlier draft
            // cleared the button BEFORE saving, which had the same end state and no way back.
            OperationInfoBar.ActionButton = BuildOfferButton(offer);
        };
        return button;
    }

    internal async void ImportWordsButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".csv");
        picker.FileTypeFilter.Add(".txt");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(file.Path).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowMessage(
                Loc.T("That file could not be read"),
                Loc.T("Windows would not open it. Nothing was changed."),
                InfoBarSeverity.Error);
            return;
        }

        // Read as the snippet import and the Mac read a file. Guessing an older code page would turn accented
        // letters into other letters and report success. Ref: #651.
        if (SnippetFileImport.Decode(bytes) is not { } text)
        {
            ShowMessage(
                Loc.T("That file couldn't be read."),
                Loc.T("Save it as CSV UTF-8 and import it again. Nothing was changed."),
                InfoBarSeverity.Error);
            return;
        }

        await ApplyWordListAsync(text).ConfigureAwait(true);
    }

    /// <summary>Reads one word list, adds what is new, and offers what it could not decide.</summary>
    /// <remarks>
    /// ONE PATH FOR EVERY WORD LIST, HOWEVER IT ARRIVED. A file and a paste are the same list with
    /// two ways in, and two copies of this would be two places for the conflict offer to be
    /// forgotten from.
    ///
    /// A CONFLICT IS OFFERED RATHER THAN DECIDED, AND THAT IS THE ROW THIS CLOSES. Until now a word
    /// the list corrected differently from the user's own was counted and left alone, which tells
    /// somebody their curated list was ignored and gives them nothing to do about it but retype
    /// words they already have written down. Silently overwriting a correction tuned by hand is
    /// worse, so neither is chosen for them: the message carries a button and they pick.
    /// </remarks>
    private async Task ApplyWordListAsync(string text)
    {
        // THE PLAN IS THE CONTROLLER'S, COMPUTED INSIDE THE GATE, and the message is chosen from
        // what came back.
        //
        // THE ITEMISED DESCRIPTION IS USED ON BOTH OUTCOMES. An earlier version fell back to the
        // generic save message the moment ONE word imported, so a hundred-line file with sixty good
        // rows and forty unreadable ones said "the change was saved locally" and the forty were
        // never mentioned.
        var outcome = await CommitVocabularyAsync(_session.VocabularyImport.ImportAsync(text)).ConfigureAwait(true);
        if (!outcome.Saved)
        {
            // The save refused and has already said why. Speaking again here would paint over that
            // with a success, and offering to replace corrections nothing imported would be worse.
            return;
        }

        var committed = outcome.Value;
        ShowMessage(
            committed.Additions.Count == 0 ? Loc.T("No new words to add") : Loc.T("Words imported"),
            DescribeImport(committed),
            committed.Additions.Count == 0 ? InfoBarSeverity.Informational : InfoBarSeverity.Success,
            ReplaceConflictsAction(committed));
    }

    /// <summary>Pastes a word list straight out of the clipboard.</summary>
    /// <remarks>
    /// THE SHORTEST ROUTE FROM SOMEBODY ELSE'S LIST INTO THIS ONE. macOS has the same path, and
    /// without it a person with a list in a spreadsheet or an email has to save a file first for no
    /// reason the app can explain.
    ///
    /// It reads the clipboard and does not touch it: the clipboard is somewhere a dictation product
    /// has to be a good citizen, and this app already guards it carefully on the delivery path.
    /// </remarks>
    internal async void PasteWordsButton_Click(object sender, RoutedEventArgs e)
    {
        string text;
        try
        {
            var clipboard = Clipboard.GetContent();
            text = clipboard.Contains(StandardDataFormats.Text)
                ? await clipboard.GetTextAsync()
                : string.Empty;
        }
        catch (Exception exception) when (
            exception is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Another app can hold the clipboard open, and Windows says so by failing the read.
            // UnauthorizedAccessException is the one that mattered: .NET maps E_ACCESSDENIED to it
            // rather than to COMException, so protected clipboard content escaped this handler -
            // and an async void handler that throws takes the process down with it.
            ShowMessage(
                Loc.T("The clipboard could not be read"),
                Loc.T("Another app may be using it. Copy the list again and retry. Nothing was changed."),
                InfoBarSeverity.Error);
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            ShowMessage(
                Loc.T("There is no text on the clipboard"),
                Loc.T("Copy a list of word pairs first. Each line needs a spoken form and a replacement, "
                    + "separated by a comma, a tab, or an equals sign."),
                InfoBarSeverity.Informational);
            return;
        }

        await ApplyWordListAsync(text).ConfigureAwait(true);
    }

    /// <summary>The offer to take the list's version of the words the user corrects differently.</summary>
    private static ImportConflictOffer? ReplaceConflictsAction(CustomWordImportPlan plan)
    {
        if (plan.Conflicts.Count == 0)
        {
            return null;
        }

        return new ImportConflictOffer(CustomWordImportCopy.ReplaceConflictsLabel(plan.Conflicts.Count), plan.Conflicts);
    }

    private Task<bool> ReplaceConflictsAsync(IReadOnlyList<CustomWordEntry> replacements)
    {
        return CommitVocabularyAsync(
            _session.VocabularyImport.ReplaceConflictsAsync(replacements),
            Loc.T("Corrections replaced"),
            CustomWordImportCopy.ConflictsReplaced(replacements.Count));
    }

    /// <summary>A button a message can carry, and what pressing it applies.</summary>
    private sealed record ImportConflictOffer(
        string Label, IReadOnlyList<CustomWordEntry> Replacements);

    internal async void ExportWordsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.UserData.CustomWords.Count == 0)
        {
            ShowMessage(
                Loc.T("No personal words to export"),
                Loc.T("Built-in words are already included automatically. Add or edit a word first to export your own list."),
                InfoBarSeverity.Informational);
            return;
        }

        var picker = new FileSavePicker
        {
            SuggestedFileName = "EnviousWispr-words",
            DefaultFileExtension = ".csv",
        };
        picker.FileTypeChoices.Add(Loc.T("Word list"), [".csv"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file is null || RefuseExportIntoDataFolder(file.Path))
        {
            return;
        }

        try
        {
            // A NEW FILE PUT AT THE CHOSEN NAME, never a write through it (ExportFileWriter).
            var customWords = _settings.UserData.CustomWords;
            var serialized = await Task.Run(() => CustomWordImport.Write(customWords)).ConfigureAwait(true);
            await EnviousWispr.Services.UserData.ExportFileWriter.WriteReplacingAsync(
                file.Path,
                serialized).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowMessage(
                Loc.T("That file could not be written"),
                Loc.T("Windows would not save it. Your words are unchanged."),
                InfoBarSeverity.Error);
            return;
        }

        ShowMessage(
            Loc.T("Words exported"),
            Loc.T("Your word list was saved. You can edit it and import it back."),
            InfoBarSeverity.Success);
    }

    /// <summary>
    /// Says what happened to EVERY line, not only the ones that worked.
    /// </summary>
    /// <remarks>
    /// Built by naming each outcome that occurred rather than by reporting a total. A file that is
    /// half unreadable and half duplicates would otherwise produce "0 words added", which reads as
    /// nothing to do rather than as a file that needs fixing.
    /// </remarks>
    private static string DescribeImport(CustomWordImportPlan plan)
    {
        var parts = new List<string>();
        var already = plan.Lines.Count(line => line.Outcome == ImportedWordOutcome.AlreadyPresent);
        if (plan.Additions.Count > 0)
        {
            parts.Add(Loc.Format("{0} added", plan.Additions.Count));
        }

        if (already > 0)
        {
            parts.Add(Loc.Format("{0} you already had", already));
        }

        if (plan.ConflictCount > 0)
        {
            parts.Add(Loc.Format("{0} left alone because you already correct them differently", plan.ConflictCount));
        }

        if (plan.UnreadableCount > 0)
        {
            // No trailing full stop: the join below adds one, and the first version produced
            // "separated by a comma..". And the list of separators is the parser's rather than a
            // remembered one - it accepts a tab and an equals sign too, and a user with a
            // tab-separated file was being told the wrong thing about a file it would have taken.
            // "1 lines could not be read" - the only clause in this message with a noun that has
            // to agree with its count. The others are correct at any number: "1 added", "1 you
            // already had", "1 left alone because you already correct them differently". Checked
            // rather than assumed, so this is one line rather than a pattern to sweep for.
            parts.Add(Loc.Plural(
                plan.UnreadableCount,
                "{0} line could not be read. Each needs a spoken form and a replacement, separated by a comma, a tab, or an equals sign",
                "{0} lines could not be read. Each needs a spoken form and a replacement, separated by a comma, a tab, or an equals sign"));
        }

        return parts.Count == 0
            ? Loc.T("That file had no word pairs in it.")
            : string.Join(". ", parts) + ".";
    }

    /// <summary>Saves the user's words and snippets, and says whether it worked.</summary>
    /// <remarks>
    /// IT RETURNS THE OUTCOME BECAUSE A CALLER THAT SPEAKS AFTER IT NEEDS TO KNOW. TrySaveAsync
    /// already shows an error of its own when the save is refused - the word ceiling, for one - and
    /// a caller that then showed its own success message would paint over that error with the
    /// opposite of the truth. Measured on the import path, where a refused save reported "Words
    /// imported" and offered to replace corrections that had not been imported.
    /// </remarks>
    /// <summary>Saves user data and returns what the change worked out while it held the gate.</summary>
    /// <remarks>
    /// AN IMPORT DECIDES WHAT TO ADD BY LOOKING AT WHAT IS ALREADY THERE, so that decision is a
    /// question about the CURRENT words and has to be answered inside the gate. Answered outside, the
    /// plan describes a list that may have changed - and saving its result then overwrites whatever
    /// changed it. The value comes back so the message describes what was actually stored.
    /// </remarks>
    /// <summary>Takes a vocabulary change's answer onto the page: the refusal said, or the settings published and the affected views refreshed.</summary>
    private async Task<SettingsSaveResult<T>> CommitVocabularyAsync<T>(
        Task<SettingsSaveResult<T>> change,
        UserDataRefreshScope scope = UserDataRefreshScope.Dictionary)
    {
        var result = await change.ConfigureAwait(true);
        if (!result.Saved)
        {
            ShowSettingsRefusal(result.Refusal!.Value);
            return result;
        }

        PublishSettings();
        ApplyUserDataRefresh(scope);
        return result;
    }

    /// <summary>The same, for a change with nothing to say beyond whether it worked, with the message a person sees.</summary>
    private async Task<bool> CommitVocabularyAsync(
        Task<SettingsSaveResult> change,
        string title,
        string? message = null,
        UserDataRefreshScope scope = UserDataRefreshScope.Dictionary)
    {
        var result = await change.ConfigureAwait(true);
        if (!result.Saved)
        {
            ShowSettingsRefusal(result.Refusal!.Value);
            return false;
        }

        PublishSettings();
        ApplyUserDataRefresh(scope);
        ShowMessage(title, message ?? Loc.T("The change was saved locally."), InfoBarSeverity.Success);
        return true;
    }

    internal void DictionaryTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            SelectDictionaryTab(tag);
        }
    }

    internal void SelectDictionaryTab(string tabKey)
    {
        var normalizedKey = string.Equals(tabKey, "words", StringComparison.Ordinal)
            ? "your-words"
            : tabKey;
        if (normalizedKey is not ("your-words" or "packs" or "learn-from" or "quick-add"))
        {
            normalizedKey = "your-words";
        }

        var active = (Style)Application.Current.Resources["BrandTopTabActiveButtonStyle"];
        var normal = (Style)Application.Current.Resources["BrandTopTabButtonStyle"];
        ApplyChosenState(DictTabYourWords, normalizedKey == "your-words", active, normal);
        ApplyChosenState(DictTabPacks, normalizedKey == "packs", active, normal);
        ApplyChosenState(DictTabLearnFrom, normalizedKey == "learn-from", active, normal);
        ApplyChosenState(DictTabQuickAdd, normalizedKey == "quick-add", active, normal);

        DictPanelYourWords.Visibility = normalizedKey == "your-words" ? Visibility.Visible : Visibility.Collapsed;
        DictPanelPacks.Visibility = normalizedKey == "packs" ? Visibility.Visible : Visibility.Collapsed;
        DictPanelLearnFrom.Visibility = normalizedKey == "learn-from" ? Visibility.Visible : Visibility.Collapsed;
        DictPanelQuickAdd.Visibility = normalizedKey == "quick-add" ? Visibility.Visible : Visibility.Collapsed;

        _dictionaryPageView?.ClosePackDetail();

        if (DictionaryTabStrip is not null)
        {
            ApplyResponsiveTabStripLayout(DictionaryTabStrip);
        }
    }

    private void ShutdownUserDataUi()
    {
        _snippetRefreshCts?.Cancel();
        _snippetRefreshCts?.Dispose();
        _snippetRefreshCts = null;
    }

    internal void QuickAddStepsGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyResponsiveThreeCardGridLayout(
            QuickAddStepsGrid,
            e.NewSize.Width,
            stackThreshold: 640,
            [QuickAddStep1Card, QuickAddStep2Card, QuickAddStep3Card]);

    internal void DictionaryEnabledToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings || _settings is null)
        {
            return;
        }

        RefreshLearnMemoryUi();
        _ = TriggerAutoSaveAsync();
    }

    internal void TurnOnDictionaryFromPausedBanner_Click(object sender, RoutedEventArgs e)
    {
        if (DictionaryEnabledToggle is not null && !DictionaryEnabledToggle.IsOn)
        {
            DictionaryEnabledToggle.IsOn = true;
        }
    }

    internal void RefreshDictionaryPausedUi()
    {
        var dictOn = DictionaryEnabledToggle?.IsOn ?? (_settings?.Preferences?.Dictation?.WordCorrectionEnabled ?? true);
        var fixOn = FixLearnedWordsToggle?.IsOn ?? (_settings?.Preferences?.Dictation?.FixLearnedWordsEnabled ?? true);

        if (DictPacksPausedBanner is not null)
        {
            DictPacksPausedBanner.Visibility = dictOn ? Visibility.Collapsed : Visibility.Visible;
        }

        if (DictLearnFromPausedBanner is not null)
        {
            DictLearnFromPausedBanner.Visibility = dictOn ? Visibility.Collapsed : Visibility.Visible;
        }

        if (DictLearnFromPausedText is not null)
        {
            DictLearnFromPausedText.Text = fixOn
                ? Loc.T("Turn on Enable Dictionary above to use learned words.")
                : Loc.T("Turn on Enable Dictionary above and Fix words it learned below to apply learned words again.");
        }

        if (FixLearnedWordsToggle is not null)
        {
            FixLearnedWordsToggle.IsEnabled = dictOn;
        }

        if (FixLearnedWordsStatusText is not null)
        {
            FixLearnedWordsStatusText.Text = !fixOn
                ? Loc.T("Off")
                : !dictOn
                    ? Loc.T("Paused (Enable Dictionary is off)")
                    : Loc.T("Active", "feature state");
        }
    }

    public void RefreshLearnMemoryUi()
    {
        if (LearnFromEditsStatusText is not null)
        {
            var isOn = LearnFromEditsToggle?.IsOn ?? (_settings?.Preferences?.Dictation?.LearnFromEditsEnabled ?? true);
            LearnFromEditsStatusText.Text = isOn ? Loc.T("Available") : Loc.T("Off");
        }

        RefreshDictionaryPausedUi();

        if (LearnMemoryRow is null || LearnMemorySummaryText is null)
        {
            return;
        }

        var state = QueryLearnMemoryState?.Invoke() ?? (HasStoredMemory: false, BlockedCount: 0);
        LearnMemoryRow.Visibility = state.HasStoredMemory ? Visibility.Visible : Visibility.Collapsed;
        LearnMemorySummaryText.Text = Loc.Format("Learning memory: {0} blocked", state.BlockedCount);
    }

    internal async void ManageBlockedWordsButton_Click(object sender, RoutedEventArgs e)
    {
        await ShowBlockedWordsDialogAsync().ConfigureAwait(true);
    }

    private async Task ShowBlockedWordsDialogAsync()
    {
        var spacingS = LayoutDouble("BrandSpacingS");
        var spacingM = LayoutDouble("BrandSpacingM");
        var bodyStyle = (Style)Application.Current.Resources["BrandBodyStyle"];
        var helperStyle = (Style)Application.Current.Resources["BrandHelperStyle"];
        var rowLabelStyle = (Style)Application.Current.Resources["BrandRowLabelStyle"];
        var cardStyle = (Style)Application.Current.Resources["BrandSettingsCardStyle"];
        var quietButtonStyle = (Style)Application.Current.Resources["BrandQuietButtonStyle"];
        var destructiveButtonStyle = (Style)Application.Current.Resources["BrandDestructiveButtonStyle"];

        var searchBox = new TextBox
        {
            PlaceholderText = Loc.T("Search blocked words"),
            MaxLength = 128,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(searchBox, Loc.T("Search blocked words"));

        var undoText = new TextBlock
        {
            Style = helperStyle,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var undoButton = new Button
        {
            Content = Loc.T("Undo"),
            Style = quietButtonStyle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var undoGrid = new Grid { ColumnSpacing = spacingS };
        undoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        undoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        undoGrid.Children.Add(undoText);
        Grid.SetColumn(undoButton, 1);
        undoGrid.Children.Add(undoButton);
        var undoBanner = new Border
        {
            Style = cardStyle,
            Padding = new Thickness(12, 8, 12, 8),
            Visibility = Visibility.Collapsed,
            Child = undoGrid,
        };

        var rowsHost = new StackPanel { Spacing = spacingS };
        var emptyText = new TextBlock
        {
            Style = helperStyle,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        var rows = new StackPanel
        {
            Spacing = spacingS,
            Children = { emptyText, rowsHost },
        };

        var statusNoteText = new TextBlock
        {
            Style = helperStyle,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var forgetAllButton = new Button
        {
            Content = Loc.T("Reset learning memory..."),
            Style = quietButtonStyle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var confirmForgetText = new TextBlock
        {
            Style = helperStyle,
            Text = Loc.T("Reset all learning memory? Clears all blocks and past correction decisions, even outside this search. Words in Your Words stay saved."),
            TextWrapping = TextWrapping.Wrap,
        };
        var confirmCancelButton = new Button
        {
            Content = Loc.T("Cancel"),
            Style = quietButtonStyle,
        };
        var confirmResetButton = new Button
        {
            Content = Loc.T("Reset memory"),
            Style = destructiveButtonStyle,
        };
        var confirmActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = spacingS,
            Children = { confirmCancelButton, confirmResetButton },
        };
        var confirmForgetBanner = new Border
        {
            Style = cardStyle,
            Padding = new Thickness(12, 10, 12, 10),
            Visibility = Visibility.Collapsed,
            Child = new StackPanel
            {
                Spacing = spacingS,
                Children = { confirmForgetText, confirmActions },
            },
        };

        var footerGrid = new Grid { ColumnSpacing = spacingS };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footerGrid.Children.Add(statusNoteText);
        Grid.SetColumn(forgetAllButton, 1);
        footerGrid.Children.Add(forgetAllButton);

        LearnUnblockToken? activeUndoToken = null;
        string? transientNote = null;

        void RebuildRows()
        {
            rowsHost.Children.Clear();
            var allPairs = QueryBlockedLearnPairs?.Invoke() ?? [];
            var state = QueryLearnMemoryState?.Invoke() ?? (HasStoredMemory: false, BlockedCount: allPairs.Count);
            var query = searchBox.Text.Trim();
            var filtered = string.IsNullOrEmpty(query)
                ? allPairs
                : allPairs
                    .Where(p => p.Heard.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                p.Fixed.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .ToArray();

            if (activeUndoToken is not null && IsBlockedLearnPairRestorable?.Invoke(activeUndoToken) != true)
            {
                activeUndoToken = null;
            }

            if (activeUndoToken is { } token)
            {
                undoText.Text = CorrectionPairKey.TryParse(token.Key, out var h, out var f)
                    ? Loc.Format("Unblocked {0}.", $"{h} \u2192 {f}")
                    : Loc.T("Unblocked fix.");
                undoBanner.Visibility = Visibility.Visible;
                // The list scrolls with the whole dialog, so a row far down would leave Undo above the view.
                undoBanner.StartBringIntoView();
            }
            else
            {
                undoBanner.Visibility = Visibility.Collapsed;
            }

            if (filtered.Count == 0)
            {
                emptyText.Text = !string.IsNullOrEmpty(query)
                    ? Loc.Format("No blocked words match \"{0}\".", query)
                    : state.HasStoredMemory
                        ? Loc.T("No blocked words. Earlier correction decisions are still remembered.")
                        : Loc.T("No blocked words. Fixes you undo or remove twice appear here so EnviousWispr stops suggesting them.");
                emptyText.Visibility = Visibility.Visible;
            }
            else
            {
                emptyText.Visibility = Visibility.Collapsed;
                foreach (var pair in filtered)
                {
                    var label = new TextBlock
                    {
                        Text = $"{pair.Heard} \u2192 {pair.Fixed}",
                        Style = rowLabelStyle,
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var removeBtn = new Button
                    {
                        Content = Loc.T("Unblock"),
                        Style = quietButtonStyle,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                        removeBtn,
                        Loc.Format("Unblock {0}, fixed as {1}", pair.Heard, pair.Fixed));
                    var capturedPair = pair;
                    removeBtn.Click += (_, _) =>
                    {
                        var tokenResult = RemoveBlockedLearnPair?.Invoke(capturedPair.Key);
                        if (tokenResult is not null)
                        {
                            activeUndoToken = tokenResult;
                            transientNote = null;
                            confirmForgetBanner.Visibility = Visibility.Collapsed;
                            RefreshLearnMemoryUi();
                            RebuildRows();
                            return;
                        }

                        var stillExists = false;
                        if (QueryBlockedLearnPairs?.Invoke() is { } currentBlocked)
                        {
                            foreach (var currentPair in currentBlocked)
                            {
                                if (string.Equals(currentPair.Key, capturedPair.Key, StringComparison.Ordinal))
                                {
                                    stillExists = true;
                                    break;
                                }
                            }
                        }

                        transientNote = stillExists
                            ? Loc.T("Could not remove blocked pair. Try again.")
                            : Loc.T("That blocked pair was already removed.");
                        RefreshLearnMemoryUi();
                        RebuildRows();
                    };

                    var rowGrid = new Grid { ColumnSpacing = spacingS };
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    rowGrid.Children.Add(label);
                    Grid.SetColumn(removeBtn, 1);
                    rowGrid.Children.Add(removeBtn);

                    rowsHost.Children.Add(new Border
                    {
                        Style = cardStyle,
                        Padding = new Thickness(12, 8, 12, 8),
                        Child = rowGrid,
                    });
                }
            }

            statusNoteText.Text = transientNote
                ?? Loc.Plural(allPairs.Count, "{0} pair blocked", "{0} pairs blocked");
            forgetAllButton.IsEnabled = state.HasStoredMemory || allPairs.Count > 0;
        }

        undoButton.Click += (_, _) =>
        {
            if (activeUndoToken is not { } token)
            {
                RebuildRows();
                return;
            }

            if (IsBlockedLearnPairRestorable?.Invoke(token) != true)
            {
                activeUndoToken = null;
                transientNote = Loc.T("Could not restore because learning memory changed.");
                RebuildRows();
                return;
            }

            if (RestoreBlockedLearnPair?.Invoke(token) == true)
            {
                activeUndoToken = null;
                transientNote = Loc.T("Blocked pair restored.");
                RefreshLearnMemoryUi();
                RebuildRows();
            }
            else
            {
                transientNote = Loc.T("Could not restore blocked pair. Try again.");
                RebuildRows();
            }
        };

        forgetAllButton.Click += (_, _) =>
        {
            confirmForgetBanner.Visibility = confirmForgetBanner.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
        };
        confirmCancelButton.Click += (_, _) =>
        {
            confirmForgetBanner.Visibility = Visibility.Collapsed;
        };
        confirmResetButton.Click += (_, _) =>
        {
            confirmForgetBanner.Visibility = Visibility.Collapsed;
            if (ForgetLearnMemory?.Invoke() == true)
            {
                activeUndoToken = null;
                transientNote = Loc.T("Learning memory cleared.");
                RefreshLearnMemoryUi();
                RebuildRows();
            }
            else
            {
                transientNote = Loc.T("Could not clear learning memory. Try again.");
                RebuildRows();
            }
        };

        searchBox.TextChanged += (_, _) => RebuildRows();

        RebuildRows();

        var dialogContent = new StackPanel
        {
            Spacing = spacingM,
            Children =
            {
                new TextBlock
                {
                    Text = Loc.T("Fixes you undo or delete twice are listed here so EnviousWispr will not learn them again automatically."),
                    Style = bodyStyle,
                    TextWrapping = TextWrapping.Wrap,
                },
                searchBox,
                undoBanner,
                rows,
                confirmForgetBanner,
                footerGrid,
            },
        };

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot ?? Content.XamlRoot,
            RequestedTheme = WindowRoot.ActualTheme,
            Title = Loc.T("Blocked words"),
            CloseButtonText = Loc.T("Done"),
            DefaultButton = ContentDialogButton.Close,
            Content = dialogContent,
        };
        BrandDialog.UseFullWidth(dialog);

        await TryShowContentDialogAsync(dialog).ConfigureAwait(true);
    }

    internal async void ForgetLearnMemoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync(
                Loc.T("Reset all learning memory?"),
                Loc.T("Clears all blocks and past correction decisions. Words in Your Words stay saved."),
                Loc.T("Reset memory")).ConfigureAwait(true))
        {
            return;
        }

        if (ForgetLearnMemory?.Invoke() == true)
        {
            RefreshLearnMemoryUi();
            ShowMessage(Loc.T("Learning memory cleared"), Loc.T("Previously blocked words can now be learned again."), InfoBarSeverity.Success);
        }
        else
        {
            ShowMessage(Loc.T("Couldn\u2019t forget. Try again."), Loc.T("Learning memory could not be removed cleanly."), InfoBarSeverity.Warning);
        }
    }
}
