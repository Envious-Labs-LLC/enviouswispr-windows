using EnviousWispr.App.Pages;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Words = EnviousWispr.Presentation.MeetingNoteAppsText.OneNote;

namespace EnviousWispr.App;

/// <summary>OneNote's card on the Note Apps tab, its setup, and showing a sent note. Ref: #842.</summary>
public sealed partial class MainWindow
{
    internal void NoteAppsOneNoteButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunNoteClickAsync(ShowOneNoteSetupAsync, MeetingNoteAppsText.ChoiceNotSaved);

    // Reads our own file and the registry: OneNote is not started by showing the tab.
    private NoteAppsStoreState RefreshOneNoteCard(MeetingsPageView view)
    {
        var read = OneNote?.ReadSetup() ?? new OneNoteSetupRead(null, NoteAppsStoreState.Ready);
        var installed = OneNote?.IsInstalled == true;
        var on = read.Setup is { IsOn: true } setup ? setup : null;
        view.NoteAppsOneNoteOnText.Visibility = installed && on is not null ? Visibility.Visible : Visibility.Collapsed;
        view.NoteAppsOneNoteStatusText.Text = !installed
            ? Words.NotInstalled
            : on is null ? string.Empty : MeetingNoteAppsText.OneNoteDescription(on);
        view.NoteAppsOneNoteStatusText.Visibility = installed && on is null ? Visibility.Collapsed : Visibility.Visible;
        view.NoteAppsOneNoteHelpText.Text = Words.Help;
        // Without OneNote there is nothing to set up; a setup that is on can still be turned off.
        view.NoteAppsOneNoteButton.Visibility = installed || on is not null ? Visibility.Visible : Visibility.Collapsed;
        view.NoteAppsOneNoteButton.Content = on is null ? Loc.T("Set up") : Loc.T("Change");
        view.NoteAppsOneNoteButton.IsEnabled = read.State != NoteAppsStoreState.NewerVersion;
        AutomationProperties.SetName(view.NoteAppsOneNoteButton, on is null ? Words.SetUpTitle : Words.ChangeTitle);
        return read.State;
    }

    private async Task ShowOneNoteSetupAsync()
    {
        if (OneNote is not { } oneNote)
        {
            return;
        }

        var read = oneNote.ReadSetup();
        if (read.State == NoteAppsStoreState.NewerVersion)
        {
            return;
        }

        var current = read.Setup;
        var wasOn = current is { IsOn: true };
        OneNoteSection[] found = [];
        OneNoteSection[] shown = [];
        var notebookPaths = Array.Empty<string>();

        var notebooks = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        AutomationProperties.SetName(notebooks, Words.Notebook);
        var sections = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        AutomationProperties.SetName(sections, Words.Section);
        var looking = NoteText(Words.Looking, "BrandHelperStyle");
        AutomationProperties.SetLiveSetting(looking, AutomationLiveSetting.Polite);
        var problem = NoteProblemText();
        var (summary, ownNotes, transcript) = NotePartBoxes(current?.Parts ?? NoteParts.Default);
        var noPart = NoteProblemText();
        noPart.Text = MeetingNoteAppsText.ChooseOnePart;
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = wasOn ? Words.ChangeTitle : Words.SetUpTitle,
            Content = NotePanel(
                NoteText(Words.Notebook, "BrandRowLabelStyle"), notebooks,
                NoteText(Words.Section, "BrandRowLabelStyle"), sections,
                looking, problem, NoteText(Words.SyncNote, "BrandHelperStyle"),
                NoteText(MeetingNoteAppsText.WhatToSend, "BrandRowTitleStyle"), summary, ownNotes, transcript, noPart),
            PrimaryButtonText = wasOn ? Loc.T("Save") : Words.TurnOn,
            SecondaryButtonText = wasOn ? Loc.T("Turn off") : string.Empty,
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        NoteParts Ticked() => new(summary.IsChecked == true, ownNotes.IsChecked == true, transcript.IsChecked == true);

        OneNoteSection? Chosen() =>
            sections.SelectedIndex >= 0 && sections.SelectedIndex < shown.Length ? shown[sections.SelectedIndex] : null;

        void Draw()
        {
            noPart.Visibility = Ticked().Any ? Visibility.Collapsed : Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = Chosen() is not null && Ticked().Any;
        }

        static int IndexOf(string[] paths, string? path) =>
            Math.Max(0, Array.FindIndex(paths, each => string.Equals(each, path, StringComparison.OrdinalIgnoreCase)));

        void FillSections()
        {
            if (notebooks.SelectedIndex < 0 || notebooks.SelectedIndex >= notebookPaths.Length)
            {
                return;
            }

            var path = notebookPaths[notebooks.SelectedIndex];
            shown = [.. found.Where(section => section.NotebookPath == path)];
            sections.ItemsSource = shown.Select(section => section.SectionName).ToList();
            sections.SelectedIndex = IndexOf([.. shown.Select(section => section.SectionPath)], current?.SectionPath);
            Draw();
        }

        async Task FindAsync()
        {
            var listed = await oneNote.ListSectionsAsync().ConfigureAwait(true);
            looking.Visibility = Visibility.Collapsed;
            if (listed.Sections is not { Count: > 0 } all)
            {
                SetLiveRegion(
                    problem,
                    listed.Problem is { } reason ? Words.ListProblem(reason) : Words.NoNotebooks,
                    Visibility.Visible);
                return;
            }

            found = [.. all];
            // A saved section that is not there is never swapped for another: the person chooses one.
            var lost = current is not null && !all.Any(section =>
                string.Equals(section.SectionPath, current.SectionPath, StringComparison.OrdinalIgnoreCase));
            var books = all.DistinctBy(section => section.NotebookPath).ToArray();
            notebookPaths = [.. books.Select(section => section.NotebookPath)];
            notebooks.ItemsSource = books.Select(section => section.NotebookName).ToList();
            notebooks.IsEnabled = true;
            sections.IsEnabled = true;
            if (lost)
            {
                SetLiveRegion(problem, Words.SectionNotFound(current!.SectionName), Visibility.Visible);
                return;
            }

            notebooks.SelectedIndex = IndexOf(notebookPaths, current?.NotebookPath);
            FillSections();
        }

        notebooks.SelectionChanged += (_, _) => FillSections();
        sections.SelectionChanged += (_, _) => Draw();
        foreach (var box in new[] { summary, ownNotes, transcript })
        {
            box.Checked += (_, _) => Draw();
            box.Unchecked += (_, _) => Draw();
        }

        Draw();
        _ = RunNoteClickAsync(FindAsync, MeetingNoteAppsText.ChoiceNotSaved);

        var answer = await TryShowContentDialogAsync(dialog).ConfigureAwait(true);
        if (_shuttingDownProductWindows ||
            answer is not (ContentDialogResult.Primary or ContentDialogResult.Secondary))
        {
            return;
        }

        var saved = answer == ContentDialogResult.Secondary
            ? oneNote.TurnOffOneNote()
            : Chosen() is { } section && oneNote.SaveOneNote(section, Ticked());
        await NoteSetupChangedAsync(NoteApp.OneNote, saved).ConfigureAwait(true);
    }

    private async Task OpenOneNoteAsync(Guid id)
    {
        if (NoteSendTo(NoteApp.OneNote) is not { } service)
        {
            return;
        }

        var result = await service.OpenAsync(id).ConfigureAwait(true);
        if (result.Outcome != NoteSendOutcome.Done && !_shuttingDownProductWindows)
        {
            ShowMessage(Words.OpenProblem(result), string.Empty, InfoBarSeverity.Warning);
        }
    }
}
