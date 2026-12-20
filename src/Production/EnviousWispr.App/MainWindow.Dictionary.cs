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
    private CancellationTokenSource? _aliasSuggestionsCts;
    private int _aliasSuggestionsGeneration;
    private QuickAddSaveKind? _quickAddPreferredKind;

    internal void ReplacementBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        InvalidateAliasSuggestions(clearSurface: true);
        RefreshQuickAddSaveKindUi();
    }

    internal void SpokenFormBox_TextChanged(object sender, TextChangedEventArgs e) =>
        RefreshQuickAddSaveKindUi();

    internal void QuickAddSaveKindButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        _quickAddPreferredKind = tag == "self-learning"
            ? QuickAddSaveKind.SelfLearning
            : QuickAddSaveKind.HardSwap;
        RefreshQuickAddSaveKindUi();
        RefreshSuggestedAliasChipLabels();
    }

    private QuickAddSaveDecision EvaluateQuickAddSave(string spokenForm, string replacement)
    {
        var dictOn = DictionaryEnabledToggle?.IsOn ?? (_settings?.Preferences?.Dictation?.WordCorrectionEnabled ?? true);
        var fixOn = FixLearnedWordsToggle?.IsOn ?? (_settings?.Preferences?.Dictation?.FixLearnedWordsEnabled ?? true);
        var cleanSpoken = spokenForm.Trim();
        var cleanReplacement = replacement.Trim();
        var pairKey = cleanSpoken.Length > 0 && cleanReplacement.Length > 0
            ? CorrectionPairKey.Make(cleanSpoken, cleanReplacement)
            : string.Empty;
        var blocked = false;
        if (!string.IsNullOrEmpty(pairKey) && QueryBlockedLearnPairs?.Invoke() is { } blockedPairs)
        {
            foreach (var pair in blockedPairs)
            {
                if (string.Equals(pair.Key, pairKey, StringComparison.Ordinal))
                {
                    blocked = true;
                    break;
                }
            }
        }
        var existingTarget = cleanReplacement.Length > 0
            ? CurrentCustomWords.FirstOrDefault(w =>
                string.Equals(w.Replacement, cleanReplacement, StringComparison.OrdinalIgnoreCase))
            : null;
        var createdFromEdits = dictOn && fixOn && (existingTarget?.LearnedAt.HasValue == true);
        return QuickAddSavePolicy.Evaluate(
            cleanSpoken,
            cleanReplacement,
            dictOn,
            fixOn,
            blocked,
            createdFromEdits,
            _quickAddPreferredKind);
    }

    private void RefreshQuickAddSaveKindUi()
    {
        if (QuickAddSaveKindSelfLearningButton is null ||
            QuickAddSaveKindHardSwapButton is null ||
            QuickAddSaveKindHintText is null ||
            QuickAddSaveKindNoticeText is null)
        {
            return;
        }

        var spoken = SpokenFormBox?.Text ?? string.Empty;
        var replacement = ReplacementBox?.Text ?? string.Empty;
        var decision = EvaluateQuickAddSave(spoken, replacement);

        var active = (Style)Application.Current.Resources["BrandSegmentedActiveButtonStyle"];
        var normal = (Style)Application.Current.Resources["BrandSegmentedButtonStyle"];

        QuickAddSaveKindSelfLearningButton.IsEnabled = decision.SelfLearningEnabled;
        QuickAddSaveKindHardSwapButton.IsEnabled = decision.HardSwapEnabled;
        QuickAddSaveKindSelfLearningButton.Style =
            decision.DisplayedKind == QuickAddSaveKind.SelfLearning ? active : normal;
        QuickAddSaveKindHardSwapButton.Style =
            decision.DisplayedKind == QuickAddSaveKind.HardSwap ? active : normal;
        QuickAddSaveKindHintText.Text = decision.Hint;

        if (!string.IsNullOrWhiteSpace(decision.RestrictionNotice))
        {
            QuickAddSaveKindNoticeText.Text = decision.RestrictionNotice;
            QuickAddSaveKindNoticeText.Visibility = Visibility.Visible;
        }
        else
        {
            QuickAddSaveKindNoticeText.Text = string.Empty;
            QuickAddSaveKindNoticeText.Visibility = Visibility.Collapsed;
        }
    }

    private void InvalidateAliasSuggestions(bool clearSurface)
    {
        _aliasSuggestionsGeneration++;
        var previous = Interlocked.Exchange(ref _aliasSuggestionsCts, null);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (!clearSurface || !IsDictionaryPageLoaded)
        {
            return;
        }

        if (SuggestAliasesButton is not null)
        {
            SuggestAliasesButton.IsEnabled = true;
        }

        if (SuggestedAliasesPanel is not null)
        {
            SuggestedAliasesPanel.Children.Clear();
        }

        if (SuggestedAliasesScroller is not null)
        {
            SuggestedAliasesScroller.Visibility = Visibility.Collapsed;
        }

        if (SuggestAliasesStatusText is not null)
        {
            SetLiveRegion(SuggestAliasesStatusText, string.Empty, Visibility.Collapsed);
        }
    }

    /// <summary>
    /// Asks what speech recognition is likely to hear instead of the word being taught.
    /// </summary>
    /// <remarks>
    /// THE WORD IT ASKS ABOUT IS THE ONE ON THE RIGHT, NOT THE LEFT. The left field is what the
    /// recogniser produces and the right one is what should be written instead, so the thing the
    /// model is being asked about is the CORRECT spelling, and every answer is a candidate for the
    /// left field. Getting this the wrong way round would ask a model for mishearings of a
    /// mishearing, which is both useless and completely plausible on screen.
    ///
    /// The aliases already pointing at this same word are sent along, so the model does not spend
    /// its five answers on ones the user already has.
    /// </remarks>
    internal async void SuggestAliasesButton_Click(object sender, RoutedEventArgs e)
    {
        var term = ReplacementBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(term))
        {
            ShowMessage(
                "Type the word first",
                "Put the correct spelling in the Write field, and this will suggest what speech "
                    + "recognition might hear instead.",
                InfoBarSeverity.Informational);
            return;
        }

        var existing = _settings.UserData.EffectiveCustomWords()
            .Where(entry => string.Equals(entry.Replacement, term, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.SpokenForm)
            .ToArray();

        InvalidateAliasSuggestions(clearSurface: false);
        var cts = new CancellationTokenSource();
        _aliasSuggestionsCts = cts;
        var generation = _aliasSuggestionsGeneration;

        SuggestAliasesButton.IsEnabled = false;
        SuggestedAliasesPanel.Children.Clear();
        SuggestedAliasesScroller.Visibility = Visibility.Collapsed;
        SetLiveRegion(SuggestAliasesStatusText, "Asking...", Visibility.Visible);

        try
        {
            MishearingAdvice advice;
            try
            {
                advice = await _mishearingAdvisor.SuggestAsync(term, existing, cts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                if (generation == _aliasSuggestionsGeneration && !_shuttingDownProductWindows && IsDictionaryPageLoaded)
                {
                    if (SuggestAliasesButton is not null)
                    {
                        SuggestAliasesButton.IsEnabled = true;
                    }

                    if (SuggestAliasesStatusText is not null)
                    {
                        SetLiveRegion(SuggestAliasesStatusText, string.Empty, Visibility.Collapsed);
                    }
                }
                return;
            }
            catch (Exception)
            {
                advice = MishearingAdvice.None(MishearingAdviceStatus.Failed);
            }

            if (generation != _aliasSuggestionsGeneration
                || cts.IsCancellationRequested
                || _shuttingDownProductWindows
                || !IsDictionaryPageLoaded
                || SuggestAliasesButton is null
                || SuggestedAliasesPanel is null
                || SuggestedAliasesScroller is null
                || SuggestAliasesStatusText is null
                || !string.Equals(term, ReplacementBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                if (generation == _aliasSuggestionsGeneration && IsDictionaryPageLoaded && SuggestAliasesButton is not null)
                {
                    SuggestAliasesButton.IsEnabled = true;
                }
                return;
            }

            RenderAliasSuggestions(term, advice);
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _aliasSuggestionsCts, null, cts), cts))
            {
                // Cleared active slot so late cancellations become no-ops before Dispose.
            }
            cts.Dispose();
        }
    }

    /// <summary>Shows what came back, or says why nothing did.</summary>
    /// <remarks>
    /// EVERY OUTCOME GETS ITS OWN SENTENCE, because the user's next move differs in each. "The
    /// model had no ideas" means try a different word; "it did not answer" means check the
    /// connection and press again; "this option cannot do this" means change the polish choice.
    /// Collapsing them into one empty list is what makes a feature feel broken.
    ///
    /// A SUGGESTION IS A BUTTON, NOT A ROW THAT HAS ALREADY BEEN ADDED. Nothing reaches the user's
    /// word list until they click one. A wrong alias added quietly is a correction that fires on
    /// words they never said, and nothing on screen would connect it back to a suggestion.
    /// </remarks>
    private void RenderAliasSuggestions(string term, MishearingAdvice advice)
    {
        ArgumentNullException.ThrowIfNull(advice);

        SuggestAliasesButton.IsEnabled = true;
        SuggestedAliasesPanel.Children.Clear();
        // Shown by the SetLiveRegion call below, which sets text and visibility together.

        if (advice.Status != MishearingAdviceStatus.Suggested)
        {
            SuggestedAliasesScroller.Visibility = Visibility.Collapsed;
            SetLiveText(
                SuggestAliasesStatusText,
                advice.Status switch
                {
                    MishearingAdviceStatus.NothingUsable =>
                        "No likely mishearings came back for that word. Add one yourself when you hear it.",
                    MishearingAdviceStatus.NotSupported =>
                        "The polish option you have chosen cannot answer this. Pick the built-in model, "
                            + "Ollama, or a cloud provider to use suggestions.",
                    _ => "The suggestion did not come back. Check your polish settings and try again.",
                });
            return;
        }

        SetLiveText(SuggestAliasesStatusText, "Click one to add it. Nothing is saved until you do.");
        foreach (var suggestion in advice.Suggestions)
        {
            var candidate = suggestion;
            var chipDecision = EvaluateQuickAddSave(candidate, term);
            var modeLabel = chipDecision.EffectiveKind == QuickAddSaveKind.SelfLearning
                ? QuickAddSavePolicy.SelfLearningLabel
                : QuickAddSavePolicy.HardSwapLabel;
            var button = new Button
            {
                Content = $"{candidate} ({modeLabel})",
                Tag = candidate,
                Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
            };
            ToolTipService.SetToolTip(
                button,
                $"Adds \"{candidate}\" as a {modeLabel} mishearing for \"{term}\".");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                button, $"Add {candidate} as a {modeLabel} mishearing of {term}");
            button.Click += async (_, _) => await AddSuggestedAliasAsync(candidate, term)
                .ConfigureAwait(true);
            SuggestedAliasesPanel.Children.Add(button);
        }

        SuggestedAliasesScroller.Visibility = Visibility.Visible;
    }

    private void RefreshSuggestedAliasChipLabels()
    {
        if (SuggestedAliasesPanel is null || ReplacementBox is null)
        {
            return;
        }

        var term = ReplacementBox.Text.Trim();
        if (term.Length == 0)
        {
            return;
        }

        foreach (var button in SuggestedAliasesPanel.Children.OfType<Button>())
        {
            if (button.Tag is not string candidate)
            {
                continue;
            }

            var chipDecision = EvaluateQuickAddSave(candidate, term);
            var modeLabel = chipDecision.EffectiveKind == QuickAddSaveKind.SelfLearning
                ? QuickAddSavePolicy.SelfLearningLabel
                : QuickAddSavePolicy.HardSwapLabel;
            button.Content = $"{candidate} ({modeLabel})";
            ToolTipService.SetToolTip(
                button,
                $"Adds \"{candidate}\" as a {modeLabel} mishearing for \"{term}\".");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                button, $"Add {candidate} as a {modeLabel} mishearing of {term}");
        }
    }

    /// <summary>Saves one accepted suggestion, and takes it off the screen.</summary>
    /// <remarks>
    /// The chip is removed once it is saved, so the panel shows only what is still on offer. Leaving
    /// an accepted one in place invites a second click that would do nothing visible, which reads as
    /// the button being broken.
    /// </remarks>
    private async Task AddSuggestedAliasAsync(string spokenForm, string replacement)
    {
        if (!await SaveCustomWordFromPickerAsync(spokenForm, replacement).ConfigureAwait(true))
        {
            // THE CHIP STAYS WHEN THE SAVE DID NOT. Removing it says the suggestion was taken, and
            // the panel then shows a shorter list of offers than the user actually still has - so
            // the one thing they could do about the failure disappears along with the failure.
            return;
        }

        ResetMatchStrictness();

        var accepted = SuggestedAliasesPanel.Children
            .OfType<Button>()
            .FirstOrDefault(button => Equals(button.Tag, spokenForm) || Equals(button.Content, spokenForm));
        if (accepted is not null)
        {
            SuggestedAliasesPanel.Children.Remove(accepted);
        }

        if (SuggestedAliasesPanel.Children.Count == 0)
        {
            SuggestedAliasesScroller.Visibility = Visibility.Collapsed;
            SetLiveText(SuggestAliasesStatusText, "All of them added.");
        }
    }

    internal async void AddWordButton_Click(object sender, RoutedEventArgs e)
    {
        var spoken = SpokenFormBox.Text.Trim();
        var replacement = ReplacementBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(spoken) || string.IsNullOrWhiteSpace(replacement))
        {
            ShowMessage("Both fields are required", "Enter the spoken form and the exact replacement.", InfoBarSeverity.Warning);
            return;
        }

        // CLEARED ONLY IF IT WAS SAVED. Emptying the boxes after a refused save throws away what
        // the person typed and leaves them looking at an error with nothing to retry.
        if (!await SaveCustomWordFromPickerAsync(spoken, replacement).ConfigureAwait(true))
        {
            return;
        }

        SpokenFormBox.Text = string.Empty;
        ReplacementBox.Text = string.Empty;
        ResetMatchStrictness();
    }

    /// <summary>Saves one word under whatever the picker currently says, replacing any twin.</summary>
    /// <remarks>
    /// ONE DOOR, BECAUSE THERE ARE TWO WAYS TO ADD A WORD. Suggested mishearings are accepted by
    /// their own button, and building the entry separately there meant a person could set Loose,
    /// press a suggestion, and get a word under the ordinary rule with the picker still saying Loose
    /// in front of them. Reading the picker inside the one method that saves is what makes the
    /// second path unable to forget - and it is what a gate can check, because it is the only place
    /// in the app allowed to build one of these.
    /// </remarks>
    private async Task<bool> SaveCustomWordFromPickerAsync(string spokenForm, string replacement)
    {
        var word = new CustomWordEntry(
            spokenForm,
            replacement,
            WordStrictnessComboBox.SelectedValue as MatchStrictness? ?? MatchStrictness.Default);
        var decision = EvaluateQuickAddSave(spokenForm, replacement);
        var saved = await CommitVocabularyAsync(
            _session.Vocabulary.SaveQuickAddWordAsync(word, decision.EffectiveKind, DateTimeOffset.UtcNow),
            "Dictionary saved").ConfigureAwait(true);
        if (saved)
        {
            _quickAddPreferredKind = null;
            RefreshQuickAddSaveKindUi();
        }

        return saved;
    }

    /// <summary>Puts the picker back to the ordinary rule after a word is saved.</summary>
    /// <remarks>
    /// A picker that keeps its last answer means the second word somebody adds is silently strict
    /// because the first one was, and the only sign of it is a column they have no reason to be
    /// watching.
    /// </remarks>
    private void ResetMatchStrictness() =>
        WordStrictnessComboBox.SelectedItem = WordStrictnessComboBox.Items
            .OfType<ComboBoxItem>()
            .First(item => item.Tag is MatchStrictness.Default or (int)MatchStrictness.Default);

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
            ShowMessage("Select a word first", "Choose the dictionary rows you want to remove.", InfoBarSeverity.Informational);
            return;
        }

        if (selected.Length > 1 && !await ConfirmAsync(
            $"Remove {selected.Length} words?",
            "They are deleted from this PC. Nothing else changes, and you can add them again.",
            "Remove them").ConfigureAwait(true))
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
                "Nothing was removed",
                "Those words changed while this was saving. Select them again to remove them.",
                InfoBarSeverity.Warning);
            return;
        }

        ShowMessage(
            removedCount == 1 ? "Dictionary entry removed" : $"{removedCount} dictionary entries removed",
            removedCount < selected.Length
                ? $"{selected.Length - removedCount} of them changed while this was saving and were left alone."
                : "The change was saved locally.",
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
            $"Restore {packName}?",
            $"This resets all {editedCount} edited words in {packName} back to their shipped defaults.",
            "Restore all");

    private async Task<SettingsSaveResult> CommitVocabularyPackMutationAsync(Task<SettingsSaveResult> mutation)
    {
        var result = await mutation.ConfigureAwait(true);
        if (!result.Saved)
        {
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

        string text;
        try
        {
            text = await File.ReadAllTextAsync(file.Path).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowMessage(
                "That file could not be read",
                "Windows would not open it. Nothing was changed.",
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
            committed.Additions.Count == 0 ? "No new words to add" : "Words imported",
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
                "The clipboard could not be read",
                "Another app may be using it. Copy the list again and retry. Nothing was changed.",
                InfoBarSeverity.Error);
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            ShowMessage(
                "There is no text on the clipboard",
                "Copy a list of word pairs first. Each line needs a spoken form and a replacement, "
                    + "separated by a comma, a tab, or an equals sign.",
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
            "Corrections replaced",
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
                "No personal words to export",
                "Built-in words are already included automatically. Add or edit a word first to export your own list.",
                InfoBarSeverity.Informational);
            return;
        }

        var picker = new FileSavePicker
        {
            SuggestedFileName = "EnviousWispr-words",
            DefaultFileExtension = ".csv",
        };
        picker.FileTypeChoices.Add("Word list", [".csv"]);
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
                "That file could not be written",
                "Windows would not save it. Your words are unchanged.",
                InfoBarSeverity.Error);
            return;
        }

        ShowMessage(
            "Words exported",
            "Your word list was saved. You can edit it and import it back.",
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
            parts.Add($"{plan.Additions.Count} added");
        }

        if (already > 0)
        {
            parts.Add($"{already} you already had");
        }

        if (plan.ConflictCount > 0)
        {
            parts.Add($"{plan.ConflictCount} left alone because you already correct them differently");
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
            var lineWord = plan.UnreadableCount == 1 ? "line" : "lines";
            parts.Add(
                $"{plan.UnreadableCount} {lineWord} could not be read. Each needs a spoken form "
                + "and a replacement, separated by a comma, a tab, or an equals sign");
        }

        return parts.Count == 0
            ? "That file had no word pairs in it."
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
        string message = "The change was saved locally.",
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
        ShowMessage(title, message, InfoBarSeverity.Success);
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
        var active = (Style)Application.Current.Resources["BrandTopTabActiveButtonStyle"];
        var normal = (Style)Application.Current.Resources["BrandTopTabButtonStyle"];
        DictTabYourWords.Style = tabKey == "your-words" ? active : normal;
        DictTabPacks.Style = tabKey == "packs" ? active : normal;
        DictTabLearnFrom.Style = tabKey == "learn-from" ? active : normal;
        DictTabQuickAdd.Style = tabKey == "quick-add" ? active : normal;
        if (DictTabHelp is not null)
        {
            DictTabHelp.Style = tabKey == "help" ? active : normal;
        }

        DictPanelYourWords.Visibility = tabKey == "your-words" ? Visibility.Visible : Visibility.Collapsed;
        DictPanelPacks.Visibility = tabKey == "packs" ? Visibility.Visible : Visibility.Collapsed;
        DictPanelLearnFrom.Visibility = tabKey == "learn-from" ? Visibility.Visible : Visibility.Collapsed;
        DictPanelQuickAdd.Visibility = tabKey == "quick-add" ? Visibility.Visible : Visibility.Collapsed;
        if (DictPanelHelp is not null)
        {
            DictPanelHelp.Visibility = tabKey == "help" ? Visibility.Visible : Visibility.Collapsed;
        }

        _dictionaryPageView?.ClosePackDetail();

        if (DictionaryTabStrip is not null)
        {
            ApplyResponsiveTabStripLayout(DictionaryTabStrip);
        }
    }

    private void ShutdownUserDataUi()
    {
        InvalidateAliasSuggestions(clearSurface: false);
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

    internal void DictionaryEnabledToggle_Toggled(object sender, RoutedEventArgs e) =>
        HandleWordCorrectionToggleChanged(DictionaryEnabledToggle);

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
                ? "Turn on Enable Dictionary above to use learned words."
                : "Turn on Enable Dictionary above and Fix words it learned below to apply learned words again.";
        }

        if (FixLearnedWordsToggle is not null)
        {
            FixLearnedWordsToggle.IsEnabled = dictOn;
        }

        if (FixLearnedWordsStatusText is not null)
        {
            FixLearnedWordsStatusText.Text = !fixOn
                ? "Off"
                : !dictOn
                    ? "Paused (Enable Dictionary is off)"
                    : "Active";
        }
    }

    public void RefreshLearnMemoryUi()
    {
        if (LearnFromEditsStatusText is not null)
        {
            var isOn = LearnFromEditsToggle?.IsOn ?? (_settings?.Preferences?.Dictation?.LearnFromEditsEnabled ?? true);
            LearnFromEditsStatusText.Text = isOn ? "Available" : "Off";
        }

        RefreshDictionaryPausedUi();
        RefreshQuickAddSaveKindUi();

        if (LearnMemoryRow is null || LearnMemorySummaryText is null)
        {
            return;
        }

        var state = QueryLearnMemoryState?.Invoke() ?? (HasStoredMemory: false, BlockedCount: 0);
        LearnMemoryRow.Visibility = state.HasStoredMemory ? Visibility.Visible : Visibility.Collapsed;
        LearnMemorySummaryText.Text = $"Learning memory: {state.BlockedCount} blocked";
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
            PlaceholderText = "Search blocked words",
            MaxLength = 128,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(searchBox, "Search blocked words");

        var undoText = new TextBlock
        {
            Style = helperStyle,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var undoButton = new Button
        {
            Content = "Undo",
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
        var rowsScroll = new ScrollViewer
        {
            MaxHeight = 280,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Spacing = spacingS,
                Children = { emptyText, rowsHost },
            },
        };

        var statusNoteText = new TextBlock
        {
            Style = helperStyle,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var forgetAllButton = new Button
        {
            Content = "Reset learning memory...",
            Style = quietButtonStyle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var confirmForgetText = new TextBlock
        {
            Style = helperStyle,
            Text = "Reset all learning memory? Clears all blocks and past correction decisions, even outside this search. Words in Your Words stay saved.",
            TextWrapping = TextWrapping.Wrap,
        };
        var confirmCancelButton = new Button
        {
            Content = "Cancel",
            Style = quietButtonStyle,
        };
        var confirmResetButton = new Button
        {
            Content = "Reset memory",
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
                var displayText = CorrectionPairKey.TryParse(token.Key, out var h, out var f)
                    ? $"{h} \u2192 {f}"
                    : "fix";
                undoText.Text = $"Unblocked {displayText}.";
                undoBanner.Visibility = Visibility.Visible;
            }
            else
            {
                undoBanner.Visibility = Visibility.Collapsed;
            }

            if (filtered.Count == 0)
            {
                emptyText.Text = !string.IsNullOrEmpty(query)
                    ? $"No blocked words match \"{query}\"."
                    : state.HasStoredMemory
                        ? "No blocked words. Earlier correction decisions are still remembered."
                        : "No blocked words. Fixes you undo or remove twice appear here so EnviousWispr stops suggesting them.";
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
                        Content = "Unblock",
                        Style = quietButtonStyle,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                        removeBtn,
                        $"Unblock {pair.Heard}, fixed as {pair.Fixed}");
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
                            ? "Could not remove blocked pair. Try again."
                            : "That blocked pair was already removed.";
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
                ?? $"{allPairs.Count} {(allPairs.Count == 1 ? "pair" : "pairs")} blocked";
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
                transientNote = "Could not restore because learning memory changed.";
                RebuildRows();
                return;
            }

            if (RestoreBlockedLearnPair?.Invoke(token) == true)
            {
                activeUndoToken = null;
                transientNote = "Blocked pair restored.";
                RefreshLearnMemoryUi();
                RebuildRows();
            }
            else
            {
                transientNote = "Could not restore blocked pair. Try again.";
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
                transientNote = "Learning memory cleared.";
                RefreshLearnMemoryUi();
                RebuildRows();
            }
            else
            {
                transientNote = "Could not clear learning memory. Try again.";
                RebuildRows();
            }
        };

        searchBox.TextChanged += (_, _) => RebuildRows();

        RebuildRows();

        var dialogContent = new StackPanel
        {
            Spacing = spacingM,
            MinWidth = 440,
            Children =
            {
                new TextBlock
                {
                    Text = "Fixes you undo or delete twice are listed here so EnviousWispr will not learn them again automatically.",
                    Style = bodyStyle,
                    TextWrapping = TextWrapping.Wrap,
                },
                searchBox,
                undoBanner,
                rowsScroll,
                confirmForgetBanner,
                footerGrid,
            },
        };

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot ?? Content.XamlRoot,
            RequestedTheme = WindowRoot.ActualTheme,
            Title = "Blocked words",
            CloseButtonText = "Done",
            DefaultButton = ContentDialogButton.Close,
            Content = dialogContent,
        };

        await TryShowContentDialogAsync(dialog).ConfigureAwait(true);
    }

    internal async void ForgetLearnMemoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync(
                "Reset all learning memory?",
                "Clears all blocks and past correction decisions. Words in Your Words stay saved.",
                "Reset memory").ConfigureAwait(true))
        {
            return;
        }

        if (ForgetLearnMemory?.Invoke() == true)
        {
            RefreshLearnMemoryUi();
            ShowMessage("Learning memory cleared", "Previously blocked words can now be learned again.", InfoBarSeverity.Success);
        }
        else
        {
            ShowMessage("Couldn\u2019t forget. Try again.", "Learning memory could not be removed cleanly.", InfoBarSeverity.Warning);
        }
    }
}
