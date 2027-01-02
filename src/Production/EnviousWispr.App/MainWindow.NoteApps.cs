using EnviousWispr.App.Services;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace EnviousWispr.App;

/// <summary>Sending a meeting note to a notes app: the menu, the dialogs, the line and the tab. Ref: #842.</summary>
public sealed partial class MainWindow
{
    // How this window's last send or update of each meeting to each app stands: running, or how it failed.
    private readonly Dictionary<(Guid MeetingId, NoteApp App), NoteAttempt> _noteAttempts = [];
    private readonly Dictionary<NoteApp, (Guid MeetingId, NotePageState State)> _noteStates = [];
    private int _noteRefreshVersion;
    private bool _noteChoiceNotSaved;

    /// <param name="Result">How it failed; null while it runs.</param>
    private sealed record NoteAttempt(NoteAsk Ask, string? PathBefore, NoteSendResult? Result);

    // In the order the page shows them.
    private static readonly NoteApp[] AllNoteApps = [NoteApp.Obsidian, NoteApp.Notion, NoteApp.OneNote];

    private NoteSendService? NoteSendTo(NoteApp app) => app switch
    {
        NoteApp.Notion => _meetingHost?.NotionSend,
        NoteApp.OneNote => _meetingHost?.OneNoteSend,
        _ => _meetingHost?.NoteSend,
    };

    private ObsidianDestination? Obsidian => _meetingHost?.Obsidian;

    private NotionDestination? Notion => _meetingHost?.Notion;

    private OneNoteDestination? OneNote => _meetingHost?.OneNote;

    private TextBlock? NoteAppsProblemText => _meetingsPageView?.NoteApps.NoteAppsProblemText;

    private bool IsNoteSending(Guid id, NoteApp app) =>
        _noteAttempts.TryGetValue((id, app), out var attempt) && attempt.Result is null;

    private NotePageState? NoteStateOf(Guid id, NoteApp app) =>
        _noteStates.TryGetValue(app, out var known) && known.MeetingId == id ? known.State : null;

    private async Task RefreshNoteSendAsync(Guid meetingId)
    {
        if (AllNoteApps.Any(app => IsNoteSending(meetingId, app)))
        {
            DrawNoteSend();
        }

        var version = ++_noteRefreshVersion;
        // Each app is drawn when it answers: looking for a note in Notion can take a while.
        await Task.WhenAll(AllNoteApps.Select(app => RefreshNoteStateAsync(meetingId, app, version))
            .Append(RefreshNoteAutoAsync(meetingId, version))).ConfigureAwait(true);
    }

    private async Task RefreshNoteStateAsync(Guid meetingId, NoteApp app, int version)
    {
        if (NoteSendTo(app) is not { } service)
        {
            return;
        }

        NotePageState state;
        try
        {
            state = await service.GetStateAsync(meetingId).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // One app that cannot answer leaves the other's line and menu as they are.
            return;
        }

        // Only the meeting on screen is drawn, and only from the newest answer.
        if (version != _noteRefreshVersion || _shuttingDownProductWindows || _activeDetailMeetingId != meetingId)
        {
            return;
        }

        _noteStates[app] = (meetingId, state);
        if (_noteAttempts.TryGetValue((meetingId, app), out var last) && last.Result is { } failure &&
            last.Ask.IsAnswered(failure, last.PathBefore, state))
        {
            _noteAttempts.Remove((meetingId, app));
            SaveTickedClient(last.Ask);
        }

        DrawNoteSend();
    }

    private void DrawNoteSend()
    {
        if (_meetingDetailView is not { } view || _activeDetailMeetingId is not { } id)
        {
            return;
        }

        view.MeetingDetailSendNotesButton.IsEnabled = AllNoteApps.Any(app => NoteStateOf(id, app) is not null);
        var inPlaceOf = DrawNoteAuto(view, id);
        foreach (var app in AllNoteApps)
        {
            var attempt = _noteAttempts.GetValueOrDefault((id, app));
            var line = MeetingNoteAppsText.Line(
                NoteStateOf(id, app),
                attempt?.Result,
                lastWasUpdate: attempt is { Ask.Send: null },
                sending: attempt is { Result: null },
                app == NoteApp.Obsidian ? Obsidian?.ReadSetup().Setup.Obsidian?.VaultName : null,
                app);
            line = app == inPlaceOf ? null : line;
            if (view.ShowNoteLine(app, line) && line is not null)
            {
                Speak(view.NoteLineText(app), line.Text);
            }
        }
    }

    internal void MeetingSendNotesFlyout_Opening(object sender, object e)
    {
        if (sender is not MenuFlyout menu)
        {
            return;
        }

        menu.Items.Clear();
        if (_activeDetailMeetingId is not { } id)
        {
            return;
        }

        var entries = MeetingNoteAppsText.MenuEntries(
            AllNoteApps.Select(app => (app, NoteStateOf(id, app), IsNoteSending(id, app))).ToArray());
        foreach (var (app, entry) in entries)
        {
            AddNoteMenuEntry(menu, id, app, entry, NoteStateOf(id, app)!);
        }
    }

    private void AddNoteMenuEntry(MenuFlyout menu, Guid id, NoteApp app, NoteMenu entry, NotePageState state)
    {
        var notSent = MeetingNoteAppsText.NotSent(app);
        switch (entry)
        {
            case NoteMenu.SetUp:
                menu.Items.Add(NoteItem(MeetingNoteAppsText.SetUpItem, () => OpenPage("meetings", "note-apps")));
                break;
            case NoteMenu.Send:
                Func<Task> send = app switch
                {
                    NoteApp.Notion => () => SendToNotionPageAsync(id),
                    NoteApp.OneNote => () => SendToOneNoteSectionAsync(id),
                    _ => () => SendToChosenFolderAsync(id),
                };
                menu.Items.Add(NoteItem(
                    MeetingNoteAppsText.SendItem(app), () => _ = RunNoteClickAsync(send, notSent), state.CanSend));
                break;
            case NoteMenu.Sending:
                menu.Items.Add(NoteItem(MeetingNoteAppsText.SendingItem(app), press: null));
                break;
            case NoteMenu.InApp:
                var note = new MenuFlyoutSubItem { Text = MeetingNoteAppsText.InItem(app) };
                note.Items.Add(NoteItem(
                    MeetingNoteAppsText.OpenItem,
                    () => _ = RunNoteClickAsync(() => OpenNoteAsync(id, app), MeetingNoteAppsText.NoteNotFound(app)),
                    state.FilePath is not null));
                note.Items.Add(NoteItem(
                    MeetingNoteAppsText.UpdateItem,
                    () => _ = RunNoteClickAsync(
                        () => AttemptNoteAsync(id, app, new NoteAsk((NoteSendRequest?)null)), notSent),
                    state.IsOn));
                note.Items.Add(NoteItem(
                    MeetingNoteAppsText.RemoveItem(app), () => _ = RunNoteClickAsync(() => RemoveNoteAsync(id, app), notSent)));
                menu.Items.Add(note);
                break;
            default:
                menu.Items.Add(NoteItem(MeetingNoteAppsText.NewerVersionItem, press: null));
                break;
        }
    }

    internal void MeetingNoteLineButton_Click(NoteApp app, NoteLineAction action)
    {
        if (_activeDetailMeetingId is not { } id)
        {
            return;
        }

        var last = _noteAttempts.GetValueOrDefault((id, app));
        var state = NoteStateOf(id, app);
        var ask = NoteAsk.For(action, id, last?.Ask, state, last?.Result?.Folder);
        Func<Task> press = NoteAutoPress(id, app, action) ?? action switch
        {
            NoteLineAction.Open => () => OpenNoteAsync(id, app),
            NoteLineAction.Keep => () => KeepNoteAsync(id, app),
            NoteLineAction.ChooseVault => ShowObsidianSetupAsync,
            NoteLineAction.ChoosePage => () => ShowNotionSetupAsync(NotionSetupStart.ChoosePage),
            NoteLineAction.ChooseSection => ShowOneNoteSetupAsync,
            NoteLineAction.SignIn => () => ShowNotionSetupAsync(NotionSetupStart.SignIn),
            NoteLineAction.ChooseFolder => () => SendToChosenFolderAsync(id, NoteAsk.IsSecondCopy(last?.Ask, state)),
            // The window forgot where a send to these two went, so it is asked with the place on screen.
            NoteLineAction.TryAgain when last is null && ask is { Send.Again: false } && app == NoteApp.Notion =>
                () => SendToNotionPageAsync(id),
            NoteLineAction.TryAgain when last is null && ask is { Send.Again: false } && app == NoteApp.OneNote =>
                () => SendToOneNoteSectionAsync(id),
            _ when last is null && ask?.Send is not null => () => SendWhereItWasMeantAsync(id, app, ask),
            _ => () => ask is null ? Task.CompletedTask : AttemptNoteAsync(id, app, ask),
        };
        _ = RunNoteClickAsync(
            press,
            action == NoteLineAction.Open ? MeetingNoteAppsText.NoteNotFound(app) : MeetingNoteAppsText.NotSent(app));
    }

    // After a restart only the name of the folder is known, and another vault can have one of that name: the folder is
    // asked for again, unless it is the one a send starts at. The other apps have no place but that one.
    private async Task SendWhereItWasMeantAsync(Guid id, NoteApp app, NoteAsk ask)
    {
        var (_, start) = await NoteSendStartAsync(id, app).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        await (NoteAsk.At(ask, app, start) is { } there
            ? AttemptNoteAsync(id, app, there)
            : SendToChosenFolderAsync(id, ask.Send?.Again == true)).ConfigureAwait(true);
    }

    // The note in the app stays as it is; the line goes back to what the record says.
    private Task KeepNoteAsync(Guid id, NoteApp app)
    {
        _noteAttempts.Remove((id, app));
        DrawNoteSend();
        return Task.CompletedTask;
    }

    private async Task AttemptNoteAsync(Guid id, NoteApp app, NoteAsk ask)
    {
        if (NoteSendTo(app) is not { } service || IsNoteSending(id, app))
        {
            return;
        }

        var attempt = new NoteAttempt(ask, NoteStateOf(id, app)?.FilePath, Result: null);
        _noteAttempts[(id, app)] = attempt;
        DrawNoteSend();
        NoteSendResult? result = null;
        var asked = false;
        try
        {
            // As for an export: the note carries the notes on the page, so they are saved first.
            if (_activeDetailMeetingId == id &&
                await FlushPendingNotesSaveAsync().ConfigureAwait(true) == MeetingPageSave.Refused)
            {
                ShowMessage(MeetingNoteAppsText.NotesNotSaved, string.Empty, InfoBarSeverity.Warning);
            }
            else
            {
                asked = true;
                result = ask.Send is null
                    ? await service.UpdateAsync(id, ask.ReplaceEdits, ask.WithoutTranscript).ConfigureAwait(true)
                    : await service.SendAsync(ask.Send).ConfigureAwait(true);
            }
        }
        catch (Exception)
        {
            // The service answers failure with a result. If it threw, whether the note was written is unknown.
            if (asked)
            {
                result = new NoteSendResult(NoteSendOutcome.Unsure, NoteSendReason.Unsure);
            }
            else
            {
                ShowMessage(MeetingNoteAppsText.NotesNotSaved, string.Empty, InfoBarSeverity.Warning);
            }
        }

        if (result is null or { Outcome: NoteSendOutcome.Done } or { Reason: NoteSendReason.NotSetUp })
        {
            _noteAttempts.Remove((id, app));
        }
        else
        {
            _noteAttempts[(id, app)] = attempt with { Result = result };
        }

        if (_shuttingDownProductWindows)
        {
            return;
        }

        if (result is { Succeeded: true })
        {
            SaveTickedClient(ask);
        }

        if (_activeDetailMeetingId == id)
        {
            // Turned off since the button was drawn: the person is taken to where it is turned on.
            if (result?.Reason == NoteSendReason.NotSetUp)
            {
                OpenPage("meetings", "note-apps");
                return;
            }

            await RefreshNoteSendAsync(id).ConfigureAwait(true);
        }
    }

    private async Task SendToChosenFolderAsync(Guid id, bool again = false)
    {
        if (Obsidian is not { } obsidian || IsNoteSending(id, NoteApp.Obsidian))
        {
            return;
        }

        if (obsidian.ReadSetup().Setup.Obsidian is not { IsOn: true } setup)
        {
            OpenPage("meetings", "note-apps");
            return;
        }

        var (match, start) = await NoteSendStartAsync(id, NoteApp.Obsidian).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        var list = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(list, Loc.T("Folder"));
        var problem = NoteProblemText();
        var remember = NoteFutureBox(match);
        var content = NotePanel(NoteText(Loc.T("Folder"), "BrandRowLabelStyle"), list, problem);
        if (remember is not null)
        {
            content.Children.Add(remember);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = Loc.T("Send to Obsidian"),
            Content = content,
            PrimaryButtonText = Loc.T("Send"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        IReadOnlyList<(NoteClientPlace Place, string Label)> places = [];

        async Task FillAsync()
        {
            var read = await obsidian.ListFoldersAsync(setup.VaultPath).ConfigureAwait(true);
            // A client's folder can be in another vault than the one that is set up now; it is offered all the same.
            places = MeetingNoteAppsText.PlaceChoices(
                start,
                MeetingNoteAppsText.FolderChoices(setup.Folder, read).Select(obsidian.PlaceOf).OfType<NoteClientPlace>().ToArray());
            list.ItemsSource = places.Select(place => place.Label).ToArray();
            list.SelectedIndex = 0;
            if (read is null)
            {
                SetLiveRegion(problem, MeetingNoteAppsText.FoldersUnreadable, Visibility.Visible);
            }

            dialog.IsPrimaryButtonEnabled = places.Count > 0;
        }

        _ = RunNoteClickAsync(FillAsync, MeetingNoteAppsText.NotSent(NoteApp.Obsidian));
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary &&
            !_shuttingDownProductWindows && list.SelectedIndex >= 0)
        {
            var ask = NoteAsk.To(id, places[list.SelectedIndex].Place, match, remember?.IsChecked == true, again);
            await AttemptNoteAsync(id, NoteApp.Obsidian, ask).ConfigureAwait(true);
        }
    }

    private async Task OpenNoteAsync(Guid id, NoteApp app)
    {
        // A OneNote page has no address another program opens: OneNote is asked to show it.
        if (app == NoteApp.OneNote)
        {
            await OpenOneNoteAsync(id).ConfigureAwait(true);
            return;
        }

        // Asked again at the click: the note may have been moved in the app since the page was drawn.
        if (NoteSendTo(app) is not { } service ||
            (await service.GetStateAsync(id).ConfigureAwait(true)).FilePath is not { } path)
        {
            return;
        }

        // For Notion the note's address is its page's id.
        if (app == NoteApp.Notion)
        {
            if (await DesktopWebLink.OpenNotionAsync(path).ConfigureAwait(true) == WebLinkResult.NotOpened &&
                !_shuttingDownProductWindows)
            {
                ShowMessage(MeetingNoteAppsText.NoteNotFound(app), string.Empty, InfoBarSeverity.Warning);
            }

            return;
        }

        // A vault can be on a drive that is slow to answer, so the file is looked for off the screen's thread.
        var there = await Task.Run(() => File.Exists(path)).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        if (!there)
        {
            ShowMessage(MeetingNoteAppsText.NoteNotFound(app), string.Empty, InfoBarSeverity.Warning);
            return;
        }

        var link = new Uri(MeetingNoteAppsText.ObsidianOpenAddress(path));
        if (await DesktopWebLink.OpenObsidianAsync(link).ConfigureAwait(true) != WebLinkResult.NotOpened ||
            _shuttingDownProductWindows)
        {
            return;
        }

        if (!WindowsHistoryExportService.TryRevealInExplorer(path))
        {
            ShowMessage(MeetingNoteAppsText.NoteNotFound(app), string.Empty, InfoBarSeverity.Warning);
        }
    }

    internal void NoteAppsObsidianButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunNoteClickAsync(ShowObsidianSetupAsync, MeetingNoteAppsText.ChoiceNotSaved);

    private void RefreshNoteAppsTab()
    {
        if (_meetingsPageView?.NoteApps is not { } view || NoteAppsProblemText is null || Obsidian is not { } obsidian)
        {
            return;
        }

        var read = obsidian.ReadSetup();
        var on = read.Setup.Obsidian is { IsOn: true } setup ? setup : null;
        view.NoteAppsObsidianOnText.Visibility = on is null ? Visibility.Collapsed : Visibility.Visible;
        view.NoteAppsObsidianStatusText.Text =
            on is null ? MeetingNoteAppsText.ChooseVaultFirst : MeetingNoteAppsText.SetupDescription(on);
        view.NoteAppsObsidianButton.Content = on is null ? Loc.T("Set up") : Loc.T("Change");
        view.NoteAppsObsidianButton.IsEnabled = read.State != NoteAppsStoreState.NewerVersion;
        AutomationProperties.SetName(view.NoteAppsObsidianButton, on is null ? Loc.T("Set up Obsidian") : Loc.T("Change Obsidian"));
        var notion = RefreshNotionCard(view);
        var oneNote = RefreshOneNoteCard(view);
        var problem = _noteChoiceNotSaved
            ? MeetingNoteAppsText.ChoiceNotSaved
            : MeetingNoteAppsText.StoreProblem(read.State) ?? MeetingNoteAppsText.StoreProblem(notion) ??
                MeetingNoteAppsText.StoreProblem(oneNote);
        SetLiveRegion(
            NoteAppsProblemText,
            problem ?? string.Empty,
            problem is null ? Visibility.Collapsed : Visibility.Visible);
        // A client's line says where the notes go and whether that app is on.
        RefreshNoteClients(view);
    }

    private async Task ShowObsidianSetupAsync()
    {
        if (Obsidian is not { } obsidian)
        {
            return;
        }

        var read = obsidian.ReadSetup();
        if (read.State == NoteAppsStoreState.NewerVersion)
        {
            return;
        }

        var current = read.Setup.Obsidian;
        var wasOn = current is { IsOn: true };
        var parts = current?.Parts ?? NoteParts.Default;
        var vault = current?.VaultPath;
        IReadOnlyList<string>? found = null;

        var hint = NoteText(string.Empty, "BrandHelperStyle");
        var name = NoteText(string.Empty, "BrandRowLabelStyle");
        var choose = new Button { Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"] };
        var notAVault = NoteProblemText();
        var (summary, ownNotes, transcript) = NotePartBoxes(parts);
        var noPart = NoteProblemText();
        noPart.Text = MeetingNoteAppsText.ChooseOnePart;
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = wasOn ? Loc.T("Change Obsidian") : Loc.T("Set up Obsidian"),
            Content = NotePanel(
                NoteText(Loc.T("Your vault"), "BrandRowTitleStyle"), hint, name, choose, notAVault,
                NoteText(MeetingNoteAppsText.WhatToSend, "BrandRowTitleStyle"), summary, ownNotes, transcript, noPart),
            PrimaryButtonText = wasOn ? Loc.T("Save") : Loc.T("Turn on Obsidian"),
            SecondaryButtonText = wasOn ? Loc.T("Turn off") : string.Empty,
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        NoteParts Ticked() => new(summary.IsChecked == true, ownNotes.IsChecked == true, transcript.IsChecked == true);

        void Draw()
        {
            name.Text = vault is null
                ? MeetingNoteAppsText.NoVaultChosen
                : Path.GetFileName(Path.TrimEndingDirectorySeparator(vault));
            hint.Text = vault is not null && found?.Contains(vault, StringComparer.OrdinalIgnoreCase) == true
                ? Loc.T("We found this vault on your PC.")
                : vault is null && found is { Count: 0 }
                    ? Loc.T("We did not find a vault. Choose the folder of your Obsidian vault.")
                    : string.Empty;
            hint.Visibility = hint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            choose.Content = vault is null ? Loc.T("Choose folder…") : Loc.T("Change…");
            AutomationProperties.SetName(choose, vault is null ? Loc.T("Choose vault folder") : Loc.T("Change vault"));

            // With other vaults to offer, the button opens a list; with none, the folder picker.
            var others = (found ?? []).Where(path => !string.Equals(path, vault, StringComparison.OrdinalIgnoreCase)).ToArray();
            MenuFlyout? menu = null;
            if (others.Length > 0)
            {
                // Downward, so the list does not cover the vault the person is about to change.
                menu = new MenuFlyout
                {
                    Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft,
                };
                foreach (var path in others)
                {
                    menu.Items.Add(NoteItem(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)), () =>
                    {
                        vault = path;
                        notAVault.Visibility = Visibility.Collapsed;
                        Draw();
                    }));
                }

                menu.Items.Add(NoteItem(
                    Loc.T("Choose another folder…"),
                    () => _ = RunNoteClickAsync(PickAsync, MeetingNoteAppsText.ChoiceNotSaved)));
            }

            choose.Flyout = menu;
            noPart.Visibility = Ticked().Any ? Visibility.Collapsed : Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = vault is not null && Ticked().Any;
        }

        async Task PickAsync()
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSingleFolderAsync() is not { } folder)
            {
                return;
            }

            var isVault = await obsidian.IsVaultAsync(folder.Path).ConfigureAwait(true);
            if (isVault)
            {
                vault = folder.Path;
            }

            SetLiveRegion(
                notAVault,
                isVault ? string.Empty : MeetingNoteAppsText.NotAVault(folder.Name),
                isVault ? Visibility.Collapsed : Visibility.Visible);
            Draw();
        }

        async Task FindAsync()
        {
            var saved = vault;
            var choices = await obsidian.FindVaultsAsync(saved).ConfigureAwait(true);
            found = choices.Vaults;
            // A vault picked while we looked stays.
            if (vault == saved)
            {
                vault = choices.Offer;
            }

            Draw();
        }

        foreach (var box in new[] { summary, ownNotes, transcript })
        {
            box.Checked += (_, _) => Draw();
            box.Unchecked += (_, _) => Draw();
        }

        choose.Click += (_, _) =>
        {
            if (choose.Flyout is null)
            {
                _ = RunNoteClickAsync(PickAsync, MeetingNoteAppsText.ChoiceNotSaved);
            }
        };
        Draw();
        _ = RunNoteClickAsync(FindAsync, MeetingNoteAppsText.ChoiceNotSaved);

        var answer = await TryShowContentDialogAsync(dialog).ConfigureAwait(true);
        if (_shuttingDownProductWindows ||
            answer is not (ContentDialogResult.Primary or ContentDialogResult.Secondary))
        {
            return;
        }

        var saved = answer == ContentDialogResult.Secondary
            ? obsidian.TurnOffObsidian()
            : obsidian.SaveObsidian(vault!, Ticked());
        await NoteSetupChangedAsync(NoteApp.Obsidian, saved).ConfigureAwait(true);
    }

    private async Task NoteSetupChangedAsync(NoteApp app, bool saved)
    {
        _noteChoiceNotSaved = !saved;
        RefreshNoteAppsTab();
        if (_noteChoiceNotSaved && _meetingDetailView?.MeetingDetailPage.Visibility == Visibility.Visible)
        {
            ShowMessage(MeetingNoteAppsText.ChoiceNotSaved, string.Empty, InfoBarSeverity.Warning);
        }

        // A failure from before the change says nothing about the new setup.
        var finished = _noteAttempts.Where(pair => pair.Key.App == app && pair.Value.Result is not null)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var key in finished)
        {
            _noteAttempts.Remove(key);
        }

        if (saved)
        {
            _ = _noteAuto?.WakeAsync();
        }

        if (_activeDetailMeetingId is { } shown)
        {
            await RefreshNoteSendAsync(shown).ConfigureAwait(true);
        }
    }

    // No note is written while its meeting goes away.
    private async Task DeleteMeetingAfterNoteSendAsync(Guid id)
    {
        if (_meetingHost is not { } host)
        {
            return;
        }

        using (await HoldNoteSendsAsync(id).ConfigureAwait(true))
        {
            await host.DeleteMeetingAsync(id).ConfigureAwait(true);
        }

        foreach (var app in AllNoteApps)
        {
            _noteAttempts.Remove((id, app));
        }
    }

    /// <summary>Waits for a note being written and holds off new ones until disposed: used around a delete.</summary>
    private async Task<IDisposable?> HoldNoteSendsAsync(Guid? meetingId)
    {
        var holds = await Task.WhenAll(AllNoteApps.Select(app => HoldNoteSendsToAsync(app, meetingId)))
            .ConfigureAwait(true);
        return new NoteHolds(holds);
    }

    private sealed class NoteHolds(IDisposable?[] holds) : IDisposable
    {
        public void Dispose()
        {
            foreach (var hold in holds)
            {
                hold?.Dispose();
            }
        }
    }

    private async Task<IDisposable?> HoldNoteSendsToAsync(NoteApp app, Guid? meetingId)
    {
        if (NoteSendTo(app) is not { } service)
        {
            return null;
        }

        try
        {
            return await service.HoldAsync(meetingId).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // A delete the person asked for goes ahead.
            return null;
        }
    }

    // A click handler that lets an error out closes the app.
    private async Task RunNoteClickAsync(Func<Task> press, string failure)
    {
        try
        {
            await press().ConfigureAwait(true);
        }
        catch (Exception)
        {
            if (!_shuttingDownProductWindows)
            {
                ShowMessage(failure, string.Empty, InfoBarSeverity.Warning);
            }
        }
    }

    private static MenuFlyoutItem NoteItem(string text, Action? press, bool enabled = true)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled && press is not null };
        if (press is not null)
        {
            item.Click += (_, _) => press();
        }

        return item;
    }

    private static TextBlock NoteText(string text, string style) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources[style],
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBlock NoteProblemText()
    {
        var text = NoteText(string.Empty, "BrandErrorHelperStyle");
        text.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        return text;
    }

    private static StackPanel NotePanel(params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = (double)Application.Current.Resources["BrandSpacingS"] };
        foreach (var child in children)
        {
            panel.Children.Add(child);
        }

        return panel;
    }

    // What a note carries, as each app's setup offers it.
    private static (CheckBox Summary, CheckBox OwnNotes, CheckBox Transcript) NotePartBoxes(NoteParts parts) => (
        NotePartBox(Loc.T("AI summary"), Loc.T("With decisions and tasks."), parts.Summary),
        NotePartBox(Loc.T("Your notes"), Loc.T("What you typed during the meeting."), parts.OwnNotes),
        NotePartBox(Loc.T("Full transcript"), Loc.T("Every word, with who was speaking."), parts.Transcript));

    private static CheckBox NotePartBox(string label, string meaning, bool ticked)
    {
        var words = new StackPanel();
        words.Children.Add(NoteText(label, "BrandRowLabelStyle"));
        words.Children.Add(NoteText(meaning, "BrandHelperStyle"));
        var box = new CheckBox { Content = words, IsChecked = ticked };
        AutomationProperties.SetName(box, label);
        AutomationProperties.SetHelpText(box, meaning);
        return box;
    }
}
