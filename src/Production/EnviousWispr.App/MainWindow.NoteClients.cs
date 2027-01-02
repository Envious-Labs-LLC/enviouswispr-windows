using EnviousWispr.App.Controls;
using EnviousWispr.App.Pages;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Words = EnviousWispr.Presentation.NoteClientsText;

namespace EnviousWispr.App;

/// <summary>The Clients card on the Note Apps tab: a switch for each client and for everyone else. Ref: #842.</summary>
public sealed partial class MainWindow
{
    // The rows on screen, so a refresh that changes no client does not take the focus from a switch.
    private (NoteAppsView View, string Clients, Dictionary<Guid, NoteClientControls> Rows)? _shownNoteClients;
    private bool _isUpdatingNoteClients;
    private bool _noteClientNotSaved;

    private sealed record NoteClientControls(TextBlock Line, Button Edit, ToggleSwitch Switch);

    private NoteClientStore? NoteClients => _meetingHost?.NoteClients;

    private TextBlock? NoteClientsProblemText => _meetingsPageView?.NoteApps.NoteClientsProblemText;

    private IReadOnlyList<NoteAppNow> NoteAppsNow() => Words.Apps(
        Obsidian?.ReadSetup().Setup.Obsidian,
        NotionSetupNow().Setup,
        OneNote?.ReadSetup().Setup,
        OneNote?.IsInstalled == true);

    private void RefreshNoteClients(NoteAppsView view)
    {
        if (NoteClients is not { } store || NoteClientsProblemText is null)
        {
            return;
        }

        var card = Words.Card(store.Read(), NoteAppsNow(), _noteClientNotSaved);
        var clients = string.Join('\n', card.Clients.Select(client => $"{client.Id} {client.Name}"));
        if (_shownNoteClients is not { } shown || !ReferenceEquals(shown.View, view) || shown.Clients != clients)
        {
            view.NoteClientList.Children.Clear();
            var rows = new Dictionary<Guid, NoteClientControls>();
            foreach (var client in card.Clients)
            {
                rows[client.Id] = AddNoteClientRow(view, client);
            }

            _shownNoteClients = shown = (view, clients, rows);
        }

        var wasUpdating = _isUpdatingNoteClients;
        _isUpdatingNoteClients = true;
        try
        {
            foreach (var client in card.Clients)
            {
                var row = shown.Rows[client.Id];
                row.Line.Text = client.Line;
                row.Switch.IsOn = client.IsAutomatic;
                row.Switch.IsEnabled = row.Edit.IsEnabled = card.CanChange;
                AutomationProperties.SetHelpText(row.Switch, client.Line);
            }

            view.NoteEveryoneElseToggle.IsOn = card.EveryoneElse.IsAutomatic;
        }
        finally
        {
            _isUpdatingNoteClients = wasUpdating;
        }

        view.NoteClientList.Visibility = card.Clients.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        view.NoteClientsEmptyPanel.Visibility = card.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        view.NoteClientsDivider.Visibility =
            card.IsEmpty || card.Clients.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        view.NoteEveryoneElseText.Text = card.EveryoneElse.Line ?? string.Empty;
        view.NoteEveryoneElseText.Visibility =
            card.EveryoneElse.Line is null ? Visibility.Collapsed : Visibility.Visible;
        view.NoteEveryoneElseToggle.IsEnabled = card.EveryoneElse.CanSwitch;
        view.NoteEveryoneElseEditButton.IsEnabled = card.EveryoneElse.CanEdit;
        AutomationProperties.SetHelpText(view.NoteEveryoneElseToggle, card.EveryoneElse.Line ?? string.Empty);
        SetLiveRegion(
            NoteClientsProblemText,
            card.Problem ?? string.Empty,
            card.Problem is null ? Visibility.Collapsed : Visibility.Visible);
    }

    private NoteClientControls AddNoteClientRow(NoteAppsView view, NoteClientRow client)
    {
        var row = new SettingRow
        {
            Background = ThemeResourceLookup.Resolve<Brush>(view, "BrandHitTestBrush"),
            ColumnSpacing = (double)Application.Current.Resources["BrandSpacingM"],
            IsDoubleTapEnabled = false,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Tapped += SettingRow_Tapped;

        var picture = new ContentControl
        {
            ContentTemplate = (DataTemplate)view.Resources["NoteClientGlyphTemplate"],
            Content = "\uE77B",
            IsTabStop = false,
            VerticalAlignment = VerticalAlignment.Top,
        };
        AutomationProperties.SetAccessibilityView(picture, AccessibilityView.Raw);
        row.Children.Add(picture);

        var line = NoteText(client.Line, "BrandHelperStyle");
        var text = new StackPanel
        {
            Spacing = (double)Application.Current.Resources["BrandSpacingXs"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        var label = NoteText(client.Name, "BrandRowLabelStyle");
        // The switch carries the name for a screen reader.
        AutomationProperties.SetAccessibilityView(label, AccessibilityView.Raw);
        text.Children.Add(label);
        text.Children.Add(line);
        var edit = new Button
        {
            Content = Words.Edit,
            Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(edit, Words.EditName(client.Name));
        AutomationProperties.SetAutomationId(edit, $"NoteClientEdit.{client.Id}");
        edit.Click += (_, _) =>
            _ = RunNoteClickAsync(() => EditNoteClientAsync(client.Id), MeetingNoteAppsText.ChoiceNotSaved);

        // Edit is beside the words and not by the switch, so a tap on the row still means the switch.
        var words = new Grid { ColumnSpacing = (double)Application.Current.Resources["BrandSpacingM"] };
        words.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        words.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        words.Children.Add(text);
        Grid.SetColumn(edit, 1);
        words.Children.Add(edit);
        Grid.SetColumn(words, 1);
        row.Children.Add(words);

        var toggle = new ToggleSwitch
        {
            Style = (Style)Application.Current.Resources["BrandToggleSwitchStyle"],
            OnContent = string.Empty,
            OffContent = string.Empty,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(toggle, Words.SwitchName(client.Name));
        AutomationProperties.SetAutomationId(toggle, $"NoteClientSwitch.{client.Id}");
        // Raised by a click, the keyboard and a screen reader alike.
        toggle.Toggled += (_, _) =>
        {
            if (!_isUpdatingNoteClients && !_shuttingDownProductWindows && NoteClients is { } store)
            {
                NoteClientsChanged(store.SetAutomatic(client.Id, toggle.IsOn));
            }
        };
        Grid.SetColumn(toggle, 2);
        row.Children.Add(toggle);

        if (view.NoteClientList.Children.Count > 0)
        {
            view.NoteClientList.Children.Add(new ContentControl
            {
                ContentTemplate = (DataTemplate)view.Resources["NoteClientDividerTemplate"],
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsTabStop = false,
            });
        }

        view.NoteClientList.Children.Add(row);
        return new(line, edit, toggle);
    }

    // The card shows what is saved, so a switch whose change was refused goes back.
    private void NoteClientsChanged(bool saved)
    {
        _noteClientNotSaved = !saved;
        if (_meetingsPageView is { } page && !_shuttingDownProductWindows)
        {
            RefreshNoteClients(page.NoteApps);
        }
    }

    internal void NoteEveryoneElseToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingNoteClients || _shuttingDownProductWindows || NoteClients is not { } store ||
            sender is not ToggleSwitch toggle)
        {
            return;
        }

        if (!toggle.IsOn)
        {
            NoteClientsChanged(store.SetEveryoneElse(null));
            return;
        }

        var choices = Words.Choices(NoteAppsNow(), current: null);
        if (choices.Count == 1)
        {
            NoteClientsChanged(store.SetEveryoneElse(choices[0]));
            return;
        }

        _ = RunNoteClickAsync(ChooseEveryoneElseAppAsync, MeetingNoteAppsText.ChoiceNotSaved);
    }

    internal void NoteEveryoneElseEditButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunNoteClickAsync(ChooseEveryoneElseAppAsync, MeetingNoteAppsText.ChoiceNotSaved);

    private async Task ChooseEveryoneElseAppAsync()
    {
        if (NoteClients is not { } store)
        {
            return;
        }

        try
        {
            var current = store.Read().Setup.EveryoneElse?.App;
            var choices = Words.Choices(NoteAppsNow(), current);
            if (choices.Count == 0)
            {
                return;
            }

            var list = NoteAppList(choices, current ?? choices[0], Words.WhichApp);
            var dialog = new ContentDialog
            {
                XamlRoot = WindowRoot.XamlRoot,
                Title = Words.EveryoneElse,
                Content = NotePanel(NoteText(Words.WhichApp, "BrandRowLabelStyle"), list),
                // Off until now: the button says that saving turns it on.
                PrimaryButtonText = current is null ? Words.TurnOn : Loc.T("Save"),
                CloseButtonText = Loc.T("Cancel"),
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary &&
                !_shuttingDownProductWindows && list.SelectedIndex >= 0)
            {
                _noteClientNotSaved = !store.SetEveryoneElse(choices[list.SelectedIndex]);
            }
        }
        finally
        {
            // Also after Cancel: the switch that opened this goes back.
            NoteClientsChanged(!_noteClientNotSaved);
        }
    }

    private static ComboBox NoteAppList(IReadOnlyList<NoteApp> apps, NoteApp chosen, string name)
    {
        var list = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = apps.Select(MeetingNoteAppsText.Name).ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(apps.ToArray(), chosen)),
        };
        AutomationProperties.SetName(list, name);
        return list;
    }

    private enum NoteClientStep
    {
        Cancel,
        Save,
        Remove,
        ChoosePage,
    }

    /// <summary>What the person has changed so far. Only one dialog can be open, so it outlives the edit dialog.</summary>
    private sealed class NoteClientEdit(NoteClient client)
    {
        public string Name { get; set; } = client.Name;

        public NoteApp App { get; set; } = client.Place.App;

        /// <summary>The place in each app looked at; null where the app has none to start from.</summary>
        public Dictionary<NoteApp, NoteClientPlace?> Places { get; } = new() { [client.Place.App] = client.Place };

        /// <summary>Why no page could be chosen.</summary>
        public string? PageProblem { get; set; }

        public NoteClientPlace? Place => Places.GetValueOrDefault(App);
    }

    private async Task EditNoteClientAsync(Guid id)
    {
        if (NoteClients is not { } store ||
            store.Read().Setup.Clients.FirstOrDefault(each => each.Id == id) is not { } client)
        {
            NoteClientsChanged(saved: true);
            return;
        }

        var edit = new NoteClientEdit(client);
        while (!_shuttingDownProductWindows)
        {
            switch (await AskNoteClientAsync(client, edit).ConfigureAwait(true))
            {
                case NoteClientStep.ChoosePage:
                    await ChooseNoteClientPageAsync(edit).ConfigureAwait(true);
                    break;
                case NoteClientStep.Remove:
                    var (title, body) = Words.RemoveQuestion(client.Name, store.Read().Setup.EveryoneElse, NoteAppsNow());
                    if (!await ConfirmAsync(title, body, Words.RemoveClient, Loc.T("Cancel")).ConfigureAwait(true))
                    {
                        break;
                    }

                    NoteClientsChanged(store.Remove(id));
                    _meetingsPageView?.NoteApps.NoteEveryoneElseEditButton.Focus(FocusState.Programmatic);
                    return;
                case NoteClientStep.Save when edit.Place is { } place:
                    var name = NoteClientMatch.Plain(edit.Name);
                    NoteClientsChanged(
                        (name == client.Name || store.Rename(id, name)) &&
                        (place == client.Place || store.MoveTo(id, place)));
                    // A new name draws the rows again, and the keyboard was on one of them.
                    if (_shownNoteClients?.Rows.GetValueOrDefault(id) is { } row)
                    {
                        row.Edit.Focus(FocusState.Programmatic);
                    }

                    return;
                default:
                    return;
            }
        }
    }

    private async Task<NoteClientStep> AskNoteClientAsync(NoteClient client, NoteClientEdit edit)
    {
        var choices = Words.Choices(NoteAppsNow(), client.Place.App);
        var step = NoteClientStep.Cancel;
        var name = new TextBox { Text = edit.Name };
        AutomationProperties.SetName(name, Words.NameLabel);
        var apps = NoteAppList(choices, edit.App, Words.AppLabel);
        var off = NoteText(string.Empty, "BrandHelperStyle");
        var place = new Border();
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = Words.EditTitle,
            Content = NotePanel(
                NoteText(Words.NameLabel, "BrandRowLabelStyle"), name,
                NoteText(Words.AppLabel, "BrandRowLabelStyle"), apps, off, place),
            PrimaryButtonText = Loc.T("Save"),
            SecondaryButtonText = Words.RemoveClient,
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        void Draw() =>
            dialog.IsPrimaryButtonEnabled = NoteClientMatch.Plain(name.Text).Length > 0 && edit.Place is not null;

        void ShowPlace()
        {
            edit.Places.TryAdd(edit.App, NotePlaceOfApp(edit.App));
            var isOff = !NoteAppsNow().Any(app => app.App == edit.App && app.IsOn);
            off.Text = isOff ? Words.AppIsOff(edit.App) : string.Empty;
            off.Visibility = isOff ? Visibility.Visible : Visibility.Collapsed;
            place.Child = edit.App switch
            {
                NoteApp.Notion => NotionPlaceChoice(edit, () =>
                {
                    step = NoteClientStep.ChoosePage;
                    dialog.Hide();
                }),
                NoteApp.OneNote => OneNotePlaceChoice(edit, Draw),
                _ => ObsidianPlaceChoice(edit, Draw),
            };
            Draw();
        }

        name.TextChanged += (_, _) =>
        {
            edit.Name = name.Text;
            Draw();
        };
        apps.SelectionChanged += (_, _) =>
        {
            if (apps.SelectedIndex >= 0)
            {
                edit.App = choices[apps.SelectedIndex];
                edit.PageProblem = null;
                ShowPlace();
            }
        };
        ShowPlace();

        return await TryShowContentDialogAsync(dialog).ConfigureAwait(true) switch
        {
            ContentDialogResult.Primary => NoteClientStep.Save,
            ContentDialogResult.Secondary => NoteClientStep.Remove,
            _ => step,
        };
    }

    /// <summary>The place saved as the app's own, from where a client's place starts when it changes apps.</summary>
    private NoteClientPlace? NotePlaceOfApp(NoteApp app) => app switch
    {
        NoteApp.Notion => NotionSetupNow().Setup is { } page
            ? Notion?.PlaceOf(new NotionPage(page.PageId, page.PageName, Under: null))
            : null,
        NoteApp.OneNote => OneNote?.ReadSetup().Setup is { } section
            ? OneNoteDestination.PlaceOf(new OneNoteSection(
                section.NotebookPath, section.NotebookName, section.SectionPath, section.SectionName))
            : null,
        _ => Obsidian is { } obsidian && obsidian.ReadSetup().Setup.Obsidian is { } vault
            ? obsidian.PlaceOf(vault.Folder)
            : null,
    };

    // A place that is not in the list is shown and kept, and changes only when the person picks another.
    private StackPanel ObsidianPlaceChoice(NoteClientEdit edit, Action draw)
    {
        var list = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = false,
            PlaceholderText = edit.Place is { } now ? Words.PlaceName(now) : string.Empty,
        };
        AutomationProperties.SetName(list, Loc.T("Folder"));
        var problem = NoteProblemText();
        _ = RunNoteClickAsync(FillAsync, MeetingNoteAppsText.FoldersUnreadable);
        return NotePanel(NoteText(Loc.T("Folder"), "BrandRowLabelStyle"), list, problem);

        async Task FillAsync()
        {
            if (Obsidian is not { } obsidian || obsidian.ReadSetup().Setup.Obsidian is not { } vault)
            {
                return;
            }

            var saved = edit.Places[NoteApp.Obsidian] is { } place &&
                string.Equals(place.Home, vault.VaultPath, StringComparison.OrdinalIgnoreCase) ? place.Folder : null;
            var read = await obsidian.ListFoldersAsync(vault.VaultPath).ConfigureAwait(true);
            var folders = MeetingNoteAppsText.FolderChoices(saved ?? vault.Folder, read);
            list.ItemsSource = folders.Select(folder => folder.Length == 0 ? vault.VaultName : folder).ToArray();
            list.SelectedIndex = saved is null ? -1 : 0;
            list.IsEnabled = true;
            list.SelectionChanged += (_, _) =>
            {
                if (list.SelectedIndex >= 0 && obsidian.PlaceOf(folders[list.SelectedIndex]) is { } chosen)
                {
                    edit.Places[NoteApp.Obsidian] = chosen;
                    draw();
                }
            };
            if (read is null)
            {
                SetLiveRegion(problem, MeetingNoteAppsText.FoldersUnreadable, Visibility.Visible);
            }
        }
    }

    private StackPanel OneNotePlaceChoice(NoteClientEdit edit, Action draw)
    {
        OneNoteSection[] found = [];
        OneNoteSection[] shown = [];
        var books = Array.Empty<OneNoteSection>();
        var notebooks = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = false,
            PlaceholderText = edit.Place?.HomeName ?? string.Empty,
        };
        AutomationProperties.SetName(notebooks, MeetingNoteAppsText.OneNote.Notebook);
        var sections = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = false,
            PlaceholderText = edit.Place?.FolderName ?? string.Empty,
        };
        AutomationProperties.SetName(sections, MeetingNoteAppsText.OneNote.Section);
        var looking = NoteText(MeetingNoteAppsText.OneNote.Looking, "BrandHelperStyle");
        AutomationProperties.SetLiveSetting(looking, AutomationLiveSetting.Polite);
        var problem = NoteProblemText();
        notebooks.SelectionChanged += (_, _) => FillSections();
        sections.SelectionChanged += (_, _) =>
        {
            if (sections.SelectedIndex >= 0 && sections.SelectedIndex < shown.Length)
            {
                edit.Places[NoteApp.OneNote] = OneNoteDestination.PlaceOf(shown[sections.SelectedIndex]);
                draw();
            }
        };
        _ = RunNoteClickAsync(FindAsync, MeetingNoteAppsText.OneNote.Unreadable);
        return NotePanel(
            NoteText(MeetingNoteAppsText.OneNote.Notebook, "BrandRowLabelStyle"), notebooks,
            NoteText(MeetingNoteAppsText.OneNote.Section, "BrandRowLabelStyle"), sections, looking, problem);

        static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

        void FillSections()
        {
            if (notebooks.SelectedIndex < 0 || notebooks.SelectedIndex >= books.Length)
            {
                return;
            }

            var place = edit.Places[NoteApp.OneNote];
            var notebook = books[notebooks.SelectedIndex].NotebookPath;
            shown = found.Where(section => section.NotebookPath == notebook).ToArray();
            sections.ItemsSource = shown.Select(section => section.SectionName).ToArray();
            // Another notebook starts at its first section. A saved section that is gone is never swapped for another.
            sections.SelectedIndex = Same(place?.Home, notebook)
                ? Array.FindIndex(shown, section => Same(section.SectionPath, place?.Folder))
                : 0;
        }

        async Task FindAsync()
        {
            var listed = OneNote is { } oneNote
                ? await oneNote.ListSectionsAsync().ConfigureAwait(true)
                : null;
            looking.Visibility = Visibility.Collapsed;
            if (listed?.Sections is not { Count: > 0 } all)
            {
                SetLiveRegion(
                    problem,
                    listed is null or { Problem: null }
                        ? MeetingNoteAppsText.OneNote.NoNotebooks
                        : MeetingNoteAppsText.OneNote.ListProblem(listed.Problem.Value),
                    Visibility.Visible);
                return;
            }

            found = all.ToArray();
            books = found.DistinctBy(section => section.NotebookPath).ToArray();
            notebooks.ItemsSource = books.Select(section => section.NotebookName).ToArray();
            notebooks.IsEnabled = sections.IsEnabled = true;
            var place = edit.Places[NoteApp.OneNote];
            notebooks.SelectedIndex = Array.FindIndex(books, book => Same(book.NotebookPath, place?.Home));
            if (place is not null && !found.Any(section => Same(section.SectionPath, place.Folder)))
            {
                SetLiveRegion(
                    problem, MeetingNoteAppsText.OneNote.SectionNotFound(place.FolderName), Visibility.Visible);
            }
        }
    }

    private static StackPanel NotionPlaceChoice(NoteClientEdit edit, Action choosePage)
    {
        var choose = new Button
        {
            Content = edit.Place is null ? MeetingNoteAppsText.Notion.ChooseAPage : MeetingNoteAppsText.Notion.ChangePage,
            Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
        };
        AutomationProperties.SetName(choose, (string)choose.Content);
        choose.Click += (_, _) => choosePage();
        var problem = NoteProblemText();
        SetLiveRegion(
            problem, edit.PageProblem ?? string.Empty, edit.PageProblem is null ? Visibility.Collapsed : Visibility.Visible);
        return NotePanel(
            NoteText(Words.PageLabel, "BrandRowLabelStyle"),
            NoteText(
                edit.Place is { } place ? Words.PlaceName(place) : MeetingNoteAppsText.Notion.NoPage, "BrandHelperStyle"),
            choose,
            problem);
    }

    // The same page list as in the setup, for this client only: the app's own page stays as it is.
    private async Task ChooseNoteClientPageAsync(NoteClientEdit edit)
    {
        if (Notion is not { } notion)
        {
            return;
        }

        edit.PageProblem = null;
        var account = await notion.GetAccountAsync().ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        if (account.SignedIn)
        {
            using var picker = new NotionSetupDialog(this, notion, NotionSetupNow().Setup, account, pageOnly: true);
            await picker.AskAsync(NotionSetupStart.ChoosePage).ConfigureAwait(true);
            if (picker.Changed)
            {
                // Signed in on the way: notes that waited for it can go.
                _ = _noteAuto?.WakeAsync();
            }

            if (picker.Picked is { } page)
            {
                if (notion.PlaceOf(page) is { } place)
                {
                    // Every client's own page is called Meetings, so it goes by the name of the page that was picked.
                    edit.Places[NoteApp.Notion] = place with { FolderName = page.Under ?? place.FolderName };
                }
                else
                {
                    edit.PageProblem = MeetingNoteAppsText.Notion.Unconfirmed;
                }

                return;
            }

            if (picker.IsSignedIn)
            {
                return;
            }

            account = await notion.GetAccountAsync().ConfigureAwait(true);
        }

        edit.PageProblem = account.Unreadable
            ? MeetingNoteAppsText.Notion.SignInUnreadable
            : MeetingNoteAppsText.Notion.SignInToSend;
    }
}
