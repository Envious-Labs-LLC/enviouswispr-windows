using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace EnviousWispr.App.Services;

/// <summary>
/// Modal configuration dialog for Spoken Punctuation start words and the English "period" toggle (#4216).
/// Every change auto-saves immediately while invalid start words explain why and keep the last valid word.
/// </summary>
internal static class SpokenPunctuationConfigureDialog
{
    private sealed record LanguageChoice(string Code, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    public static async Task ShowAsync(
        XamlRoot xamlRoot,
        SpokenPunctuationEditorPresentation editor,
        Action saveChanges,
        Func<ContentDialog, Task<ContentDialogResult?>> showDialogAsync)
    {
        ArgumentNullException.ThrowIfNull(xamlRoot);
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(saveChanges);
        ArgumentNullException.ThrowIfNull(showDialogAsync);

        var isUpdatingControls = false;

        var languageCombo = new ComboBox
        {
            MinWidth = 220,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var languageLabel = new TextBlock
        {
            Text = SpokenPunctuationEditorPresentation.LanguagePickerLabel,
            VerticalAlignment = VerticalAlignment.Center,
            // A long translation at a large text size wraps here, so the picker keeps its width.
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 180,
        };
        ApplyStyle(languageLabel, "BrandRowLabelStyle");
        AutomationProperties.SetLabeledBy(languageCombo, languageLabel);

        var startWordBox = new TextBox
        {
            PlaceholderText = SpokenPunctuationEditorPresentation.NoStartWordPlaceholder,
            MaxLength = 64,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var saveButton = new Button
        {
            Content = SpokenPunctuationEditorPresentation.SaveWordLabel,
        };
        ApplyStyle(saveButton, "BrandQuietButtonStyle");
        AutomationProperties.SetName(saveButton, Loc.T("Save start word"));
        var resetButton = new Button
        {
            Content = SpokenPunctuationEditorPresentation.ResetWordLabel,
        };
        ApplyStyle(resetButton, "BrandQuietButtonStyle");
        AutomationProperties.SetName(resetButton, Loc.T("Reset start word to the default"));

        var rejectionText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        ApplyStyle(rejectionText, "BrandErrorHelperStyle");
        AutomationProperties.SetLiveSetting(rejectionText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        var noStartWordWarning = new TextBlock
        {
            Text = SpokenPunctuationEditorPresentation.NoStartWordWarningText,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        ApplyStyle(noStartWordWarning, "BrandMemoryWarningTextStyle");
        var exampleText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        ApplyStyle(exampleText, "BrandHelperStyle");

        var periodToggle = new ToggleSwitch
        {
            IsOn = editor.EnglishPeriodWordEnabled,
            OnContent = string.Empty,
            OffContent = string.Empty,
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ApplyStyle(periodToggle, "BrandToggleSwitchStyle");
        AutomationProperties.SetName(periodToggle, SpokenPunctuationEditorPresentation.PeriodWordTitle);

        void SyncUi()
        {
            isUpdatingControls = true;
            try
            {
                var choices = SpokenPunctuationEditorPresentation.Languages
                    .Select(code =>
                    {
                        var languageName = SpokenPunctuationEditorPresentation.ListLanguageName(code);
                        var currentWord = editor.StartWordFor(code);
                        var detail = string.IsNullOrEmpty(currentWord)
                            ? SpokenPunctuationEditorPresentation.NoStartWordPlaceholder
                            : currentWord;
                        return new LanguageChoice(code, $"{languageName} ({detail})");
                    })
                    .ToArray();
                languageCombo.ItemsSource = choices;
                languageCombo.SelectedIndex = Array.FindIndex(
                    choices,
                    choice => string.Equals(choice.Code, editor.Language, StringComparison.Ordinal));

                if (!string.Equals(startWordBox.Text, editor.Draft, StringComparison.Ordinal))
                {
                    startWordBox.Text = editor.Draft;
                }

                AutomationProperties.SetName(
                    startWordBox,
                    Loc.Format("Start word for {0}", SpokenPunctuationEditorPresentation.DisplayLanguageName(editor.Language)));

                saveButton.IsEnabled = editor.HasUnsavedDraft;
                resetButton.IsEnabled = editor.CanReset;

                MainWindow.SetLiveRegion(
                    rejectionText,
                    editor.RejectionMessage ?? string.Empty,
                    editor.RejectionMessage is null ? Visibility.Collapsed : Visibility.Visible);

                noStartWordWarning.Visibility = editor.ShowsNoStartWordWarning
                    ? Visibility.Visible
                    : Visibility.Collapsed;

                exampleText.Text = editor.ExampleLine ?? string.Empty;
                exampleText.Visibility = editor.ExampleLine is null
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }
            finally
            {
                isUpdatingControls = false;
            }
        }

        languageCombo.SelectionChanged += (_, _) =>
        {
            if (isUpdatingControls || languageCombo.SelectedItem is not LanguageChoice choice)
            {
                return;
            }

            var hadUnsaved = editor.HasUnsavedDraft;
            editor.SelectLanguage(choice.Code);
            if (hadUnsaved)
            {
                saveChanges();
            }

            SyncUi();
        };

        startWordBox.TextChanged += (_, _) =>
        {
            if (isUpdatingControls)
            {
                return;
            }

            editor.UserEdited(startWordBox.Text);
            saveButton.IsEnabled = editor.HasUnsavedDraft;
            resetButton.IsEnabled = editor.CanReset;
            rejectionText.Visibility = Visibility.Collapsed;
            noStartWordWarning.Visibility = editor.ShowsNoStartWordWarning
                ? Visibility.Visible
                : Visibility.Collapsed;
        };

        startWordBox.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                if (editor.CommitDraft())
                {
                    saveChanges();
                }

                SyncUi();
            }
        };

        startWordBox.LostFocus += (_, _) =>
        {
            if (!editor.HasUnsavedDraft)
            {
                return;
            }

            if (editor.CommitDraft())
            {
                saveChanges();
            }

            SyncUi();
        };

        saveButton.Click += (_, _) =>
        {
            if (editor.CommitDraft())
            {
                saveChanges();
            }

            SyncUi();
        };

        resetButton.Click += (_, _) =>
        {
            editor.Reset();
            saveChanges();
            SyncUi();
        };

        periodToggle.Toggled += (_, _) =>
        {
            if (isUpdatingControls)
            {
                return;
            }

            editor.SetEnglishPeriodWordEnabled(periodToggle.IsOn);
            saveChanges();
            SyncUi();
        };

        var rootPanel = new StackPanel { Spacing = 14 };
        var subtitle = new TextBlock
        {
            Text = SpokenPunctuationEditorPresentation.DialogSubtitle,
            TextWrapping = TextWrapping.Wrap,
        };
        ApplyStyle(subtitle, "BrandBodyStyle");
        rootPanel.Children.Add(subtitle);

        rootPanel.Children.Add(BuildStartWordCard(
            languageLabel,
            languageCombo,
            startWordBox,
            saveButton,
            resetButton,
            rejectionText,
            noStartWordWarning,
            exampleText));

        rootPanel.Children.Add(BuildPeriodWordCard(periodToggle));

        SyncUi();

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = SpokenPunctuationEditorPresentation.DialogTitle,
            Content = rootPanel,
            CloseButtonText = SpokenPunctuationEditorPresentation.DoneLabel,
            DefaultButton = ContentDialogButton.Close,
        };

        dialog.Closing += (_, args) =>
        {
            var hadUnsaved = editor.HasUnsavedDraft;
            if (!editor.SettleForClosing())
            {
                args.Cancel = true;
                SyncUi();
                return;
            }

            if (hadUnsaved)
            {
                saveChanges();
            }
        };

        await showDialogAsync(dialog).ConfigureAwait(true);
    }

    private static Border BuildStartWordCard(
        TextBlock languageLabel,
        ComboBox languageCombo,
        TextBox startWordBox,
        Button saveButton,
        Button resetButton,
        TextBlock rejectionText,
        TextBlock noStartWordWarning,
        TextBlock exampleText)
    {
        var card = new Border();
        ApplyBorderStyle(card, "BrandSettingsCardStyle");
        var content = new StackPanel { Spacing = 10 };

        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var titleBlock = new TextBlock
        {
            Text = SpokenPunctuationEditorPresentation.StartWordTitle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ApplyStyle(titleBlock, "BrandRowLabelStyle");
        headerRow.Children.Add(titleBlock);
        headerRow.Children.Add(CreateHelpButton(
            Loc.T("About start word"),
            SpokenPunctuationEditorPresentation.StartWordHelp));

        content.Children.Add(headerRow);
        var shortBlock = new TextBlock
        {
            Text = SpokenPunctuationEditorPresentation.StartWordShort,
            TextWrapping = TextWrapping.Wrap,
        };
        ApplyStyle(shortBlock, "BrandHelperStyle");
        content.Children.Add(shortBlock);

        var pickerGrid = new Grid { ColumnSpacing = 12 };
        pickerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pickerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(languageLabel, 0);
        Grid.SetColumn(languageCombo, 1);
        pickerGrid.Children.Add(languageLabel);
        pickerGrid.Children.Add(languageCombo);
        content.Children.Add(pickerGrid);

        var pickerNote = new TextBlock
        {
            Text = SpokenPunctuationEditorPresentation.PickerIsNotDictationLanguage,
            TextWrapping = TextWrapping.Wrap,
        };
        ApplyStyle(pickerNote, "BrandHelperStyle");
        content.Children.Add(pickerNote);

        var editRow = new Grid { ColumnSpacing = 8 };
        editRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        editRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        editRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(startWordBox, 0);
        Grid.SetColumn(saveButton, 1);
        Grid.SetColumn(resetButton, 2);
        editRow.Children.Add(startWordBox);
        editRow.Children.Add(saveButton);
        editRow.Children.Add(resetButton);
        content.Children.Add(editRow);

        content.Children.Add(rejectionText);
        content.Children.Add(noStartWordWarning);
        content.Children.Add(exampleText);

        card.Child = content;
        return card;
    }

    private static Border BuildPeriodWordCard(ToggleSwitch periodToggle)
    {
        var card = new Border();
        ApplyBorderStyle(card, "BrandSettingsCardStyle");
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var labelStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        // Left-aligned, the first column is as wide as its words and wraps before it pushes the help button out.
        var titleRow = new Grid { ColumnSpacing = 6, HorizontalAlignment = HorizontalAlignment.Left };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var periodTitle = new TextBlock
        {
            Text = SpokenPunctuationEditorPresentation.PeriodWordTitle,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ApplyStyle(periodTitle, "BrandRowLabelStyle");
        var periodHelp = CreateHelpButton(
            Loc.T("About English period word"),
            SpokenPunctuationEditorPresentation.PeriodWordDescription);
        Grid.SetColumn(periodHelp, 1);
        titleRow.Children.Add(periodTitle);
        titleRow.Children.Add(periodHelp);

        labelStack.Children.Add(titleRow);
        var periodDescription = new TextBlock
        {
            Text = SpokenPunctuationEditorPresentation.PeriodWordDescription,
            TextWrapping = TextWrapping.Wrap,
        };
        ApplyStyle(periodDescription, "BrandHelperStyle");
        labelStack.Children.Add(periodDescription);

        Grid.SetColumn(labelStack, 0);
        Grid.SetColumn(periodToggle, 1);
        grid.Children.Add(labelStack);
        grid.Children.Add(periodToggle);
        card.Child = grid;
        return card;
    }

    private static Button CreateHelpButton(string accessibleName, string helpText)
    {
        var helpBody = new TextBlock
        {
            MaxWidth = 320,
            Text = helpText,
            TextWrapping = TextWrapping.Wrap,
        };
        ApplyStyle(helpBody, "BrandBodyStyle");
        var flyout = new Flyout { Content = helpBody };
        if (ResourceStyle("BrandHelpFlyoutPresenterStyle") is Style flyoutStyle)
        {
            flyout.FlyoutPresenterStyle = flyoutStyle;
        }

        var button = new Button
        {
            Content = new FontIcon
            {
                FontSize = 12,
                Glyph = "\uE9CE",
            },
            Flyout = flyout,
        };
        ApplyStyle(button, "BrandHelpButtonStyle");
        AutomationProperties.SetName(button, accessibleName);
        ToolTipService.SetToolTip(button, Loc.T("What is this?"));
        return button;
    }

    private static void ApplyStyle(FrameworkElement element, string key)
    {
        if (ResourceStyle(key) is Style style)
        {
            element.Style = style;
        }
    }

    private static void ApplyBorderStyle(Border border, string key)
    {
        if (ResourceStyle(key) is Style style)
        {
            border.Style = style;
        }
    }

    private static Style? ResourceStyle(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as Style : null;
}
