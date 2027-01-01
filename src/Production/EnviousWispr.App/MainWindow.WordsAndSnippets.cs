using EnviousWispr.App.Controls;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace EnviousWispr.App;

/// <summary>One row of the dictionary list carrying its underlying entry plus clean 2-line display fields.</summary>
public sealed class DictionaryWordRow
{
    public DictionaryWordRow(CustomWordEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Entry = entry;
        CategoryLabel = WordCategoryFormatting.DisplayName(entry.Category);
        AliasesText = entry.Aliases.Count > 0
            ? string.Join(", ", entry.Aliases)
            : Loc.T("No extra mishearings (matches canonical word)");
        StrictnessLabel = entry.Strictness switch
        {
            MatchStrictness.Loose => Loc.T("Loose"),
            MatchStrictness.Strict => Loc.T("Strict"),
            _ => Loc.T("Balanced"),
        };
    }

    public CustomWordEntry Entry { get; }

    public string Replacement => Entry.Replacement;

    /// <summary>The row's button says "Edit" on screen; its spoken name says which word (#660).</summary>
    public string EditName => Loc.Format("Edit {0}", Entry.Replacement);

    public string CategoryLabel { get; }

    public string AliasesText { get; }

    public string StrictnessLabel { get; }

    public Visibility NonDefaultStrictnessVisibility =>
        Entry.Strictness == MatchStrictness.Default ? Visibility.Collapsed : Visibility.Visible;

    public Visibility AutoLearnedVisibility =>
        Entry.IsAutoLearned ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>What a screen reader announces for this row, in the app's language.</summary>
    public override string ToString()
    {
        var spoken = Entry.Aliases.Count > 0 ? string.Join(", ", Entry.Aliases) : Entry.Replacement;
        return Entry.Strictness switch
        {
            MatchStrictness.Loose => Loc.Format("{0} becomes {1}, matched loosely", spoken, Entry.Replacement),
            MatchStrictness.Strict => Loc.Format("{0} becomes {1}, matched strictly", spoken, Entry.Replacement),
            _ => Loc.Format("{0} becomes {1}", spoken, Entry.Replacement),
        };
    }
}

/// <summary>In-place add/edit dialogs for Your Words, pack inspection, and Quick Add shortcut guidance.</summary>
public sealed partial class MainWindow
{
    internal async void OpenAddWordDialogButton_Click(object sender, RoutedEventArgs e) =>
        await OpenAddWordDialogAsync().ConfigureAwait(true);

    private async Task OpenAddWordDialogAsync() =>
        await ShowWordEditorDialogAsync(existing: null).ConfigureAwait(true);

    internal async void EditWordRowButton_Click(object sender, RoutedEventArgs e)
    {
        var existing = sender switch
        {
            Button { Tag: CustomWordEntry direct } => direct,
            Button { Tag: DictionaryWordRow row } => row.Entry,
            _ => null,
        };
        if (existing is null)
        {
            return;
        }

        await ShowWordEditorDialogAsync(existing).ConfigureAwait(true);
    }

    private async Task ShowWordEditorDialogAsync(
        CustomWordEntry? existing,
        string? initialWord = null,
        string? initialAlias = null)
    {
        var headerTemplate = (DataTemplate)Application.Current.Resources["BrandControlHeaderTemplate"];
        var replacementBox = new TextBox
        {
            Header = Loc.T("Word"),
            HeaderTemplate = headerTemplate,
            MaxLength = 256,
            PlaceholderText = Loc.T("e.g., EnviousWispr, Kubernetes"),
            Text = existing?.Replacement ?? initialWord ?? string.Empty,
        };

        var categoryBox = new ComboBox
        {
            Header = Loc.T("Category"),
            HeaderTemplate = headerTemplate,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedValuePath = "Tag",
        };
        foreach (var cat in WordCategoryFormatting.All)
        {
            categoryBox.Items.Add(new ComboBoxItem { Content = WordCategoryFormatting.DisplayName(cat), Tag = cat });
        }

        var categoryManuallyChosen = existing is not null;
        var initialCategory = existing?.Category ?? WordCategoryFormatting.Classify(replacementBox.Text);
        categoryBox.SelectedItem = categoryBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag is WordCategory c && c == initialCategory)
            ?? categoryBox.Items.OfType<ComboBoxItem>().FirstOrDefault();
        categoryBox.SelectionChanged += (_, _) =>
        {
            if (categoryBox.FocusState != FocusState.Unfocused)
            {
                categoryManuallyChosen = true;
            }
        };

        // 3-way segmented strictness picker (Balanced, Loose, Strict) matching macOS CustomWordEditSheet
        var selectedStrictness = existing?.Strictness ?? MatchStrictness.Default;
        var strictnessCaption = new TextBlock
        {
            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
        };
        var strictnessGrid = new Grid { ColumnSpacing = 4 };
        strictnessGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        strictnessGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        strictnessGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var strictnessChoices = new (MatchStrictness Value, string Label, string Caption)[]
        {
            (MatchStrictness.Default, Loc.T("Balanced"), Loc.T("Matches exact aliases and close phonetic variants.")),
            (MatchStrictness.Loose, Loc.T("Loose"), Loc.T("Catches broader misspellings from noisy dictation.")),
            (MatchStrictness.Strict, Loc.T("Strict"), Loc.T("Only fixes when the speech closely matches your alias.")),
        };
        var strictnessButtons = new List<(MatchStrictness Value, Button Button, string Caption)>(3);

        void SyncStrictnessButtons()
        {
            var activeStyle = (Style)Application.Current.Resources["BrandSegmentedActiveButtonStyle"];
            var normalStyle = (Style)Application.Current.Resources["BrandSegmentedButtonStyle"];
            foreach (var (value, button, caption) in strictnessButtons)
            {
                var isSelected = value == selectedStrictness;
                ApplyChosenState(button, isSelected, activeStyle, normalStyle);
                if (isSelected)
                {
                    strictnessCaption.Text = caption;
                }
            }
        }

        for (var i = 0; i < strictnessChoices.Length; i++)
        {
            var choice = strictnessChoices[i];
            var btn = new Button
            {
                Content = choice.Label,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(btn, Loc.Format("Match strictness: {0}", choice.Label));
            btn.Click += (_, _) =>
            {
                selectedStrictness = choice.Value;
                SyncStrictnessButtons();
            };
            Grid.SetColumn(btn, i);
            strictnessGrid.Children.Add(btn);
            strictnessButtons.Add((choice.Value, btn, choice.Caption));
        }

        SyncStrictnessButtons();

        var strictnessSection = Stack(
            Text(Loc.T("Match strictness"), "BrandRowLabelStyle"),
            strictnessGrid,
            strictnessCaption);

        // Multi-alias chips + inline input + offline & optional AI-polish suggestions
        var pendingQuickAddAlias = existing is null && !string.IsNullOrWhiteSpace(initialAlias)
            ? initialAlias.Trim()
            : null;
        var quickAddAliasInjected = false;
        var aliases = new List<string>(existing?.Aliases ?? Array.Empty<string>());
        var aiSuggestions = new List<string>();
        var aliasInputBox = new TextBox
        {
            MaxLength = 256,
            PlaceholderText = Loc.T("+ Add mishearing (e.g., envy wisper)"),
        };
        var addAliasButton = new Button
        {
            Content = Loc.T("Add"),
            Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        var aliasChipsHost = new StackPanel { Spacing = 6 };
        var suggestionChipsHost = new StackPanel { Spacing = 6 };
        var suggestionsHeader = Text(Loc.T("Suggestions"), "BrandHelperStyle");
        var suggestMoreButton = new Button
        {
            Content = Loc.T("Ask AI polish for more"),
            Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var polishSuggestionStatus = new TextBlock
        {
            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        void RebuildAliasChips()
        {
            aliasChipsHost.Children.Clear();
            if (aliases.Count == 0)
            {
                aliasChipsHost.Children.Add(Text(
                    Loc.T("No extra mishearings added yet. The canonical word itself is still protected."),
                    "BrandHelperStyle"));
                return;
            }

            foreach (var row in WrapChips(aliases, alias =>
            {
                var chip = new Button
                {
                    Content = $"{alias}  \u2715",
                    Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
                    Padding = new Thickness(10, 4, 10, 4),
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, Loc.Format("Remove mishearing {0}", alias));
                var captured = alias;
                chip.Click += (_, _) =>
                {
                    aliases.RemoveAll(item => string.Equals(item, captured, StringComparison.OrdinalIgnoreCase));
                    if (pendingQuickAddAlias is not null &&
                        string.Equals(captured, pendingQuickAddAlias, StringComparison.OrdinalIgnoreCase))
                    {
                        pendingQuickAddAlias = null;
                    }
                    RebuildAliasChips();
                    RebuildSuggestionChips();
                };
                return chip;
            }))
            {
                aliasChipsHost.Children.Add(row);
            }
        }

        void RebuildSuggestionChips()
        {
            suggestionChipsHost.Children.Clear();
            var offline = OfflineAliasSuggester.Suggest(replacementBox.Text, aliases, maxCount: 6);
            var combined = offline
                .Concat(aiSuggestions)
                .Where(s => !string.IsNullOrWhiteSpace(s) &&
                            !aliases.Contains(s.Trim(), StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToArray();

            suggestionsHeader.Visibility = combined.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            suggestionChipsHost.Visibility = combined.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var row in WrapChips(combined, suggestion =>
            {
                var chip = new Button
                {
                    Content = $"+ {suggestion}",
                    Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
                    Padding = new Thickness(10, 4, 10, 4),
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, Loc.Format("Add suggested mishearing {0}", suggestion));
                var captured = suggestion;
                chip.Click += (_, _) =>
                {
                    if (!aliases.Contains(captured, StringComparer.OrdinalIgnoreCase))
                    {
                        aliases.Add(captured);
                        RebuildAliasChips();
                        RebuildSuggestionChips();
                    }
                };
                return chip;
            }))
            {
                suggestionChipsHost.Children.Add(row);
            }
        }

        void CommitTypedAlias()
        {
            var typed = aliasInputBox.Text.Trim();
            if (typed.Length == 0)
            {
                aliasInputBox.Focus(FocusState.Programmatic);
                return;
            }

            if (!aliases.Contains(typed, StringComparer.OrdinalIgnoreCase))
            {
                aliases.Add(typed);
            }

            aliasInputBox.Text = string.Empty;
            RebuildAliasChips();
            RebuildSuggestionChips();
            aliasInputBox.Focus(FocusState.Programmatic);
        }

        addAliasButton.Click += (_, _) => CommitTypedAlias();
        aliasInputBox.KeyDown += (_, keyArgs) =>
        {
            if (keyArgs.Key == VirtualKey.Enter)
            {
                keyArgs.Handled = true;
                CommitTypedAlias();
            }
        };

        var aliasEntryGrid = new Grid { ColumnSpacing = 8 };
        aliasEntryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        aliasEntryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        aliasEntryGrid.Children.Add(aliasInputBox);
        Grid.SetColumn(addAliasButton, 1);
        aliasEntryGrid.Children.Add(addAliasButton);

        CancellationTokenSource? activeSuggestionCts = null;
        var suggestionGeneration = 0;
        var isDialogOpen = true;

        void EndSuggestionSession()
        {
            isDialogOpen = false;
            suggestionGeneration++;
            var previous = Interlocked.Exchange(ref activeSuggestionCts, null);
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
        }

        replacementBox.TextChanged += (_, _) =>
        {
            suggestionGeneration++;
            var previous = Interlocked.Exchange(ref activeSuggestionCts, null);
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

            if (!categoryManuallyChosen)
            {
                var inferred = WordCategoryFormatting.Classify(replacementBox.Text);
                categoryBox.SelectedItem = categoryBox.Items
                    .OfType<ComboBoxItem>()
                    .FirstOrDefault(item => item.Tag is WordCategory c && c == inferred)
                    ?? categoryBox.SelectedItem;
            }

            if (pendingQuickAddAlias is not null)
            {
                var editedCanonical = replacementBox.Text.Trim();
                var divergesFromCaptured = !string.IsNullOrWhiteSpace(editedCanonical) &&
                    !string.Equals(editedCanonical, pendingQuickAddAlias, StringComparison.OrdinalIgnoreCase);
                if (divergesFromCaptured &&
                    !quickAddAliasInjected &&
                    !aliases.Contains(pendingQuickAddAlias, StringComparer.OrdinalIgnoreCase))
                {
                    aliases.Insert(0, pendingQuickAddAlias);
                    quickAddAliasInjected = true;
                    RebuildAliasChips();
                }
                else if (!divergesFromCaptured && quickAddAliasInjected)
                {
                    aliases.RemoveAll(a => string.Equals(a, pendingQuickAddAlias, StringComparison.OrdinalIgnoreCase));
                    quickAddAliasInjected = false;
                    RebuildAliasChips();
                }
            }

            suggestMoreButton.IsEnabled = true;
            polishSuggestionStatus.Text = string.Empty;
            polishSuggestionStatus.Visibility = Visibility.Collapsed;
            aiSuggestions.Clear();
            RebuildSuggestionChips();
        };

        var polishReady = _settings?.Preferences.Polish.Provider is { } provider && provider != PolishProvider.None;
        suggestMoreButton.Visibility = polishReady
            ? Visibility.Visible
            : Visibility.Collapsed;
        suggestMoreButton.Click += async (_, _) =>
        {
            var canonical = replacementBox.Text.Trim();
            if (canonical.Length == 0)
            {
                polishSuggestionStatus.Text = Loc.T("Type the canonical word first.");
                polishSuggestionStatus.Visibility = Visibility.Visible;
                return;
            }

            var requestGeneration = ++suggestionGeneration;
            var cts = new CancellationTokenSource();
            var previous = Interlocked.Exchange(ref activeSuggestionCts, cts);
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

            suggestMoreButton.IsEnabled = false;
            polishSuggestionStatus.Text = Loc.T("Asking AI polish for variants...");
            polishSuggestionStatus.Visibility = Visibility.Visible;

            try
            {
                MishearingAdvice advice;
                try
                {
                    advice = await _mishearingAdvisor.SuggestAsync(canonical, aliases.ToArray(), cts.Token)
                        .ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    if (isDialogOpen && requestGeneration == suggestionGeneration)
                    {
                        suggestMoreButton.IsEnabled = true;
                        polishSuggestionStatus.Text = string.Empty;
                        polishSuggestionStatus.Visibility = Visibility.Collapsed;
                    }
                    return;
                }
                catch (Exception)
                {
                    advice = MishearingAdvice.None(MishearingAdviceStatus.Failed);
                }

                if (!isDialogOpen
                    || requestGeneration != suggestionGeneration
                    || cts.IsCancellationRequested
                    || !string.Equals(canonical, replacementBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    if (isDialogOpen && requestGeneration == suggestionGeneration)
                    {
                        suggestMoreButton.IsEnabled = true;
                    }
                    return;
                }

                suggestMoreButton.IsEnabled = true;
                if (advice.Status == MishearingAdviceStatus.Suggested && advice.Suggestions.Count > 0)
                {
                    aiSuggestions.Clear();
                    aiSuggestions.AddRange(advice.Suggestions);
                    polishSuggestionStatus.Visibility = Visibility.Collapsed;
                    RebuildSuggestionChips();
                }
                else
                {
                    polishSuggestionStatus.Text = advice.Status == MishearingAdviceStatus.NotSupported
                        ? Loc.T("Your current polish option cannot suggest variants. Offline suggestions remain available.")
                        : Loc.T("No extra AI polish variants returned. Offline suggestions remain available.");
                    polishSuggestionStatus.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                Interlocked.CompareExchange(ref activeSuggestionCts, null, cts);
                cts.Dispose();
            }
        };

        RebuildAliasChips();
        RebuildSuggestionChips();

        var errorText = new TextBlock
        {
            Style = (Style)Application.Current.Resources["BrandErrorHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(
            errorText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);

        // Hidden first, so the same refusal is said again at the next press.
        void Refuse(string words)
        {
            errorText.Visibility = Visibility.Collapsed;
            SetLiveRegion(errorText, words, Visibility.Visible);
        }

        var body = Stack(
            replacementBox,
            categoryBox,
            strictnessSection,
            Text(Loc.T("When you say (mishearings)"), "BrandRowLabelStyle"),
            Text(Loc.T("If this word keeps coming out wrong, add what gets typed here. It is then always changed, even an ordinary word."), "BrandHelperStyle"),
            aliasChipsHost,
            aliasEntryGrid,
            suggestionsHeader,
            suggestionChipsHost,
            suggestMoreButton,
            polishSuggestionStatus,
            errorText);

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot ?? Content.XamlRoot,
            RequestedTheme = WindowRoot.ActualTheme,
            Title = existing is null ? Loc.T("Add word") : Loc.T("Edit word"),
            PrimaryButtonText = existing is null ? Loc.T("Add word") : Loc.T("Save"),
            SecondaryButtonText = existing is null ? string.Empty : Loc.T("Delete"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            Content = body,
        };
        BrandDialog.UseFullWidth(dialog);

        var isSaving = false;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (isSaving)
            {
                args.Cancel = true;
                return;
            }

            if (!string.IsNullOrWhiteSpace(aliasInputBox.Text) &&
                !aliases.Contains(aliasInputBox.Text.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                aliases.Add(aliasInputBox.Text.Trim());
                aliasInputBox.Text = string.Empty;
                RebuildAliasChips();
            }

            if (string.IsNullOrWhiteSpace(replacementBox.Text))
            {
                Refuse(Loc.T("Enter the canonical word you want written."));
                args.Cancel = true;
                return;
            }

            var deferral = args.GetDeferral();
            isSaving = true;
            dialog.IsPrimaryButtonEnabled = false;
            try
            {
                var replacement = replacementBox.Text.Trim();
                var category = categoryBox.SelectedValue as WordCategory? ?? WordCategory.General;

                var isQuickAdd = !string.IsNullOrWhiteSpace(initialAlias);
                var saveResult = existing is null
                    ? await _session.Vocabulary.AddMultiAliasWordAsync(aliases, replacement, selectedStrictness, category, mergeDuplicateCanonical: isQuickAdd).ConfigureAwait(true)
                    : await _session.Vocabulary.UpdateMultiAliasWordAsync(existing, aliases, replacement, selectedStrictness, category).ConfigureAwait(true);

                if (!saveResult.Saved)
                {
                    if (saveResult.Refusal != SettingsSaveRefusal.Closing)
                    {
                        Refuse(DescribeRefusal(saveResult.Refusal));
                        args.Cancel = true;
                    }

                    return;
                }

                if (saveResult.Value.Refusal is { } wordRefusal)
                {
                    Refuse(wordRefusal switch
                    {
                        WordEditRefusal.DuplicateSpokenForm =>
                            Loc.Format("You already have a word using \u201C{0}\u201D (\u2192 {1}). Remove the duplicate alias or edit that entry.", saveResult.Value.Clash?.SpokenForm, saveResult.Value.Clash?.Replacement),
                        WordEditRefusal.DuplicateReplacement =>
                            Loc.Format("You already have an entry for \u201C{0}\u201D. Edit that entry to combine its mishearings.", saveResult.Value.Clash?.Replacement),
                        _ => Loc.T("That word changed or was removed while you were editing it. Cancel and try again."),
                    });
                    args.Cancel = true;
                    return;
                }

                PublishSettings();
                if (existing is { IsAutoLearned: true, LearnedAliases.Count: > 0 })
                {
                    var remainingAliases = aliases.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var removedLearned = existing.LearnedAliases
                        .Where(alias => !remainingAliases.Contains(alias) ||
                                        !string.Equals(existing.Replacement, replacement, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (removedLearned.Length > 0)
                    {
                        LearnedAliasesRemovedFromDictionary?.Invoke(existing.Replacement, removedLearned);
                        RefreshLearnMemoryUi();
                    }
                }
                ApplyUserDataRefresh(UserDataRefreshScope.Dictionary);
                ShowMessage(Loc.T("Dictionary saved"), Loc.T("The change was saved locally."), InfoBarSeverity.Success);
            }
            finally
            {
                isSaving = false;
                dialog.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        dialog.Opened += (_, _) =>
        {
            if (existing is null && !string.IsNullOrWhiteSpace(initialWord))
            {
                replacementBox.Focus(FocusState.Programmatic);
                replacementBox.SelectAll();
            }
        };
        dialog.Closed += (_, _) => EndSuggestionSession();
        ContentDialogResult result;
        try
        {
            result = await TryShowContentDialogAsync(dialog).ConfigureAwait(true) ?? ContentDialogResult.None;
        }
        finally
        {
            EndSuggestionSession();
        }

        if (result == ContentDialogResult.Secondary && existing is not null)
        {
            if (await ConfirmAsync(
                    Loc.Format("Delete \u201C{0}\u201D?", existing.Replacement),
                    Loc.T("This removes the word and all its mishearings from Your Words."),
                    Loc.T("Delete")).ConfigureAwait(true))
            {
                var focusBeside = FocusBesideOnceDeleted(
                    _dictionaryPageView?.DictionaryList,
                    item => item is DictionaryWordRow row && Equals(row.Entry, existing),
                    _dictionaryPageView?.OpenAddWordDialogButton);
                var removed = await CommitVocabularyAsync(_session.Vocabulary.RemoveWordsAndReportAsync(new[] { existing }))
                    .ConfigureAwait(true);
                if (removed.Saved && removed.Value.Count > 0)
                {
                    focusBeside();
                    WordsRemovedFromDictionary?.Invoke(removed.Value);
                    RefreshLearnMemoryUi();
                    ShowMessage(Loc.T("Word deleted"), Loc.Format("\u201C{0}\u201D was removed.", existing.Replacement), InfoBarSeverity.Informational);
                }
                else if (removed.Saved)
                {
                    ShowMessage(Loc.T("Nothing was removed"), Loc.T("That word changed or was removed while you were editing it."), InfoBarSeverity.Warning);
                }
            }
        }
    }

    private static List<StackPanel> WrapChips<T>(IEnumerable<T> items, Func<T, Button> buildChip)
    {
        var rows = new List<StackPanel>();
        StackPanel? current = null;
        var countInRow = 0;

        foreach (var item in items)
        {
            if (current is null || countInRow >= 3)
            {
                current = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                rows.Add(current);
                countInRow = 0;
            }

            current.Children.Add(buildChip(item));
            countInRow++;
        }

        return rows;
    }

    private async Task ShowSnippetEditorDialogAsync(SnippetEntry? existing)
    {
        var isNew = existing is null;
        var keyword = _settings?.UserData.SnippetKeyword ?? SnippetVocabulary.DefaultKeyword;
        var headerTemplate = (DataTemplate)Application.Current.Resources["BrandControlHeaderTemplate"];

        var iconTile = new Border
        {
            Width = 40,
            Height = 40,
            Style = (Style)Application.Current.Resources["BrandIconTileStyle"],
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = "{}",
                Style = (Style)Application.Current.Resources["BrandAccentTitleStyle"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var dialogHeader = new Grid
        {
            ColumnSpacing = (double)Application.Current.Resources["BrandSpacingM"],
        };
        dialogHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dialogHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(iconTile, 0);
        dialogHeader.Children.Add(iconTile);

        var headerTextStack = new StackPanel { Spacing = (double)Application.Current.Resources["BrandSpacingXs"] };
        headerTextStack.Children.Add(new TextBlock
        {
            Text = isNew ? Loc.T("New snippet") : Loc.T("Edit snippet"),
            Style = (Style)Application.Current.Resources["BrandRowTitleStyle"],
        });
        headerTextStack.Children.Add(new TextBlock
        {
            Text = Loc.T("Say your keyword followed by your trigger to paste saved text anywhere."),
            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
        });
        Grid.SetColumn(headerTextStack, 1);
        dialogHeader.Children.Add(headerTextStack);

        var triggerBox = new TextBox
        {
            Header = Loc.T("Trigger"),
            HeaderTemplate = headerTemplate,
            MaxLength = 128,
            PlaceholderText = Loc.T("my email"),
            Text = existing?.Name ?? string.Empty,
        };

        var liveSayPreviewText = new TextBlock
        {
            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
        };
        var liveSayPreviewCard = new Border
        {
            Style = (Style)Application.Current.Resources["BrandAccentChipStyle"],
            Padding = new Thickness(12, 8, 12, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = liveSayPreviewText,
        };

        void UpdateSayPreview()
        {
            var typedTrigger = triggerBox.Text.Trim();
            var shownTrigger = string.IsNullOrEmpty(typedTrigger) ? Loc.T("my email") : typedTrigger;
            liveSayPreviewText.Text = Loc.Format("You\u2019ll say: \u201C{0} {1}\u201D", keyword, shownTrigger);
        }

        UpdateSayPreview();
        triggerBox.TextChanged += (_, _) => UpdateSayPreview();

        var bodyBox = new TextBox
        {
            Header = Loc.T("Expands to"),
            HeaderTemplate = headerTemplate,
            AcceptsReturn = true,
            MaxLength = 10000,
            MinHeight = 110,
            PlaceholderText = Loc.T("Kind regards,"),
            TextWrapping = TextWrapping.Wrap,
            Text = existing?.Body ?? string.Empty,
        };

        var fillInRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = (double)Application.Current.Resources["BrandSpacingS"],
        };
        foreach (var (label, placeholder) in new[]
        {
            (Loc.T("Today's date"), SnippetPlaceholder.Date),
            (Loc.T("Time now"), SnippetPlaceholder.Time),
            (Loc.T("Last copied"), SnippetPlaceholder.Clipboard),
        })
        {
            var button = new Button
            {
                Content = label,
                Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, Loc.Format("Insert {0}", label));
            var captured = placeholder;
            button.Click += (_, _) =>
            {
                bodyBox.Text += SnippetPlaceholders.Token(captured);
                bodyBox.SelectionStart = bodyBox.Text.Length;
                bodyBox.Focus(FocusState.Programmatic);
            };
            fillInRow.Children.Add(button);
        }

        var fillInHint = new TextBlock
        {
            Text = Loc.T("A fill-in becomes the date, the time, or what you copied. AI Polish never rewrites snippets."),
            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
        };

        var errorText = new TextBlock
        {
            Style = (Style)Application.Current.Resources["BrandErrorHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(
            errorText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);

        // Hidden first, so the same refusal is said again at the next press.
        void Refuse(string words)
        {
            errorText.Visibility = Visibility.Collapsed;
            SetLiveRegion(errorText, words, Visibility.Visible);
        }

        var dialogBody = new StackPanel
        {
            Spacing = (double)Application.Current.Resources["BrandSpacingM"],
            Children =
            {
                triggerBox,
                liveSayPreviewCard,
                bodyBox,
                fillInRow,
                fillInHint,
                errorText,
            },
        };

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot ?? Content.XamlRoot,
            RequestedTheme = WindowRoot.ActualTheme,
            Title = dialogHeader,
            PrimaryButtonText = isNew ? Loc.T("Add snippet") : Loc.T("Save"),
            SecondaryButtonText = isNew ? string.Empty : Loc.T("Delete snippet"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            Content = dialogBody,
        };
        // The title is a drawn header, so the dialog is named in words for a screen reader.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dialog, isNew ? Loc.T("New snippet") : Loc.T("Edit snippet"));
        BrandDialog.UseFullWidth(dialog);

        var isSaving = false;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (isSaving)
            {
                args.Cancel = true;
                return;
            }

            var trigger = triggerBox.Text.Trim();
            var body = bodyBox.Text;
            var snippets = _settings?.UserData.Snippets ?? Array.Empty<SnippetEntry>();
            var preflightRefusal = existing is null
                ? SnippetRules.Validate(new SnippetEntry(trigger, body), snippets, out var preflightClash)
                : VocabularyPresenter.ValidateSnippetEdit(existing, trigger, body, snippets, out preflightClash);
            if (preflightRefusal is not null)
            {
                Refuse(SnippetRefusalCopy.Describe(preflightRefusal.Value, preflightClash));
                args.Cancel = true;
                return;
            }

            var deferral = args.GetDeferral();
            isSaving = true;
            dialog.IsPrimaryButtonEnabled = false;
            try
            {
                var saved = existing is null
                    ? await _session.Vocabulary.AddSnippetAsync(new SnippetEntry(trigger, body)).ConfigureAwait(true)
                    : await _session.Vocabulary.UpdateSnippetAsync(existing, trigger, body).ConfigureAwait(true);

                if (!saved.Saved)
                {
                    if (saved.Refusal != SettingsSaveRefusal.Closing)
                    {
                        Refuse(DescribeRefusal(saved.Refusal));
                        args.Cancel = true;
                    }
                    return;
                }

                if (saved.Value.TargetMissing)
                {
                    Refuse(Loc.T("That snippet changed or was removed while you were editing it. Cancel and try again."));
                    args.Cancel = true;
                    return;
                }

                if (saved.Value.Refusal is { } refusal)
                {
                    Refuse(SnippetRefusalCopy.Describe(refusal, saved.Value.Clash));
                    args.Cancel = true;
                    return;
                }

                PublishSettings();
                ApplyUserDataRefresh(UserDataRefreshScope.Snippets);
                ShowMessage(Loc.T("Snippet saved"), Loc.T("The change was saved locally."), InfoBarSeverity.Success);
            }
            finally
            {
                isSaving = false;
                dialog.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        var result = await TryShowContentDialogAsync(dialog).ConfigureAwait(true) ?? ContentDialogResult.None;
        if (result == ContentDialogResult.Secondary && existing is not null)
        {
            var focusBeside = FocusBesideOnceDeleted(
                SnippetList,
                item => item is SnippetRow row && Equals(row.Entry, existing),
                _snippetsPageView?.AddSnippetToolbarButton);
            if (await CommitVocabularyAsync(
                _session.Vocabulary.RemoveSnippetAsync(existing),
                Loc.T("Snippet deleted"),
                scope: UserDataRefreshScope.Snippets).ConfigureAwait(true))
            {
                focusBeside();
            }
        }
    }

    /// <summary>
    /// Call before a delete, run the result once it is saved: focus goes to the row beside the one that went, else to
    /// the add button (#798). Only when the deleted row had the focus, and not when the person has since gone elsewhere.
    /// </summary>
    private Action FocusBesideOnceDeleted(ListViewBase? list, Func<object, bool> isDeleted, Control? add)
    {
        if (list is null || Content?.XamlRoot is not { } root ||
            list.Items.FirstOrDefault(isDeleted) is not { } deleted ||
            list.ContainerFromItem(deleted) is not { } container ||
            FocusManager.GetFocusedElement(root) is not UIElement had || !IsInside(had, container))
        {
            return static () => { };
        }

        // The neighbour's row object stays in the list through the refresh, whether that runs now or later.
        var index = list.Items.IndexOf(deleted);
        var beside = index + 1 < list.Items.Count ? list.Items[index + 1] : index > 0 ? list.Items[index - 1] : null;
        return () =>
        {
            var now = FocusManager.GetFocusedElement(root) as UIElement;
            if (now is not null && !ReferenceEquals(now, had) && !ReferenceEquals(now, SidebarResizeHandle) && IsStillOnScreen(now))
            {
                return;
            }

            list.UpdateLayout();
            if (beside is not null)
            {
                list.ScrollIntoView(beside); // A neighbour out of view may have no container yet.
                list.UpdateLayout();
            }

            var row = beside is null ? null : list.ContainerFromItem(beside) as Control;
            if (row?.Focus(FocusState.Programmatic) != true)
            {
                add?.Focus(FocusState.Programmatic);
            }
        };
    }

    internal void GoToQuickAddKeybindButton_Click(object sender, RoutedEventArgs e)
    {
        OpenPage("settings-keybinds");
        ChangeQuickAddHotkeyButton?.Focus(FocusState.Programmatic);
    }

    private void UpdateQuickAddShortcutBadge()
    {
        var gesture = _settings?.Preferences?.Dictation?.QuickAddGesture;
        var label = HotkeyGestureText.Readable(string.IsNullOrWhiteSpace(gesture)
            ? DictationPreferences.Default.QuickAddGesture
            : gesture);
        if (QuickAddCurrentShortcutText is not null)
        {
            QuickAddCurrentShortcutText.Text = label;
        }
    }
}
