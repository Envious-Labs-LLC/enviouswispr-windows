using EnviousWispr.App.Services;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace EnviousWispr.App;

/// <summary>Hands the window the one note sending service, built beside the meeting host.</summary>
internal interface INoteSendHost
{
    INoteSendService? NoteSend { get; }
}

/// <summary>Sending a meeting note to a notes app: the menu, the dialogs, the line and the tab. Ref: #842.</summary>
public sealed partial class MainWindow
{
    private const string NoteNotSent = "Not sent to Obsidian.";

    // How this window's last send or update of each meeting stands: running, or how it failed.
    private readonly Dictionary<Guid, NoteAttempt> _noteAttempts = [];
    private (Guid MeetingId, NotePageState State)? _noteState;
    private int _noteRefreshVersion;
    private bool _noteChoiceNotSaved;

    /// <param name="Send">What was asked to be sent; null for an update.</param>
    /// <param name="Result">How it failed; null while it runs.</param>
    private sealed record NoteAttempt(NoteSendRequest? Send, bool ReplaceEdits, NoteSendResult? Result);

    private INoteSendService? NoteSend => (_meetingHost as INoteSendHost)?.NoteSend;

    private TextBlock? NoteAppsProblemText => _meetingsPageView?.NoteAppsProblemText;

    private bool IsNoteSending(Guid id) => _noteAttempts.TryGetValue(id, out var attempt) && attempt.Result is null;

    private NotePageState? NoteStateOf(Guid id) =>
        _noteState is { } known && known.MeetingId == id ? known.State : null;

    private async Task RefreshNoteSendAsync(Guid meetingId)
    {
        if (NoteSend is not { } service)
        {
            return;
        }

        if (IsNoteSending(meetingId))
        {
            DrawNoteSend();
        }

        var version = ++_noteRefreshVersion;
        var state = await service.GetStateAsync(meetingId).ConfigureAwait(true);

        // Only the meeting on screen is drawn, and only from the newest answer.
        if (version != _noteRefreshVersion || _shuttingDownProductWindows || _activeDetailMeetingId != meetingId)
        {
            return;
        }

        _noteState = (meetingId, state);
        DrawNoteSend();
    }

    private void DrawNoteSend()
    {
        if (_meetingDetailView is not { } view || _activeDetailMeetingId is not { } id)
        {
            return;
        }

        var state = NoteStateOf(id);
        var attempt = _noteAttempts.GetValueOrDefault(id);
        view.MeetingDetailSendNotesButton.IsEnabled = state is not null;
        var line = MeetingNoteAppsText.Line(
            state,
            attempt?.Result,
            lastWasUpdate: attempt is { Send: null },
            sending: attempt is { Result: null },
            NoteSend?.ReadSetup().Setup.Obsidian?.VaultName);
        if (view.ShowNoteLine(line) && line is not null)
        {
            Speak(view.MeetingNoteLineText, line.Text);
        }
    }

    internal void MeetingSendNotesFlyout_Opening(object sender, object e)
    {
        if (sender is not MenuFlyout menu)
        {
            return;
        }

        menu.Items.Clear();
        if (_activeDetailMeetingId is not { } id || NoteStateOf(id) is not { } state)
        {
            return;
        }

        switch (MeetingNoteAppsText.Menu(state, IsNoteSending(id)))
        {
            case NoteMenu.SetUp:
                menu.Items.Add(NoteItem(MeetingNoteAppsText.SetUpItem, () => OpenPage("meetings", "note-apps")));
                break;
            case NoteMenu.Send:
                menu.Items.Add(NoteItem(
                    MeetingNoteAppsText.SendItem,
                    () => _ = RunNoteClickAsync(() => SendToChosenFolderAsync(id), NoteNotSent),
                    state.CanSend));
                break;
            case NoteMenu.Sending:
                menu.Items.Add(NoteItem(MeetingNoteAppsText.SendingItem, press: null));
                break;
            case NoteMenu.InObsidian:
                var note = new MenuFlyoutSubItem { Text = MeetingNoteAppsText.InObsidianItem };
                note.Items.Add(NoteItem(
                    MeetingNoteAppsText.OpenItem,
                    () => _ = RunNoteClickAsync(() => OpenNoteAsync(id), MeetingNoteAppsText.NoteNotFound),
                    state.FilePath is not null));
                note.Items.Add(NoteItem(
                    MeetingNoteAppsText.UpdateItem,
                    () => _ = RunNoteClickAsync(() => AttemptNoteAsync(id, send: null), NoteNotSent),
                    state.IsOn));
                menu.Items.Add(note);
                break;
            default:
                menu.Items.Add(NoteItem(MeetingNoteAppsText.NewerVersionItem, press: null));
                break;
        }
    }

    internal void MeetingNoteLineButton_Click(NoteLineAction action)
    {
        if (_activeDetailMeetingId is not { } id)
        {
            return;
        }

        var last = _noteAttempts.GetValueOrDefault(id);
        var state = NoteStateOf(id);
        var folder = last?.Result?.Folder ?? last?.Send?.Folder ?? state?.Folder;

        // A send asked for as a second copy stays one when another folder is chosen for it. With a note already
        // recorded, only a second copy can have failed on the folder, also after this window has forgotten it.
        var again = last?.Send?.Again == true || state?.HasNote == true;
        Func<Task> press = action switch
        {
            NoteLineAction.Open => () => OpenNoteAsync(id),
            NoteLineAction.UpdateNote => () => AttemptNoteAsync(id, send: null),
            NoteLineAction.Replace => () => AttemptNoteAsync(id, send: null, replaceEdits: true),
            NoteLineAction.Keep => () => KeepNoteAsync(id),
            NoteLineAction.ChooseVault => ShowObsidianSetupAsync,
            NoteLineAction.ChooseFolder => () => SendToChosenFolderAsync(id, again),
            NoteLineAction.CreateFolder => () => AttemptNoteAsync(id, new NoteSendRequest(id, folder, CreateFolder: true, Again: again)),
            NoteLineAction.SendAgain => () => AttemptNoteAsync(id, new NoteSendRequest(id, last?.Send?.Folder, Again: true)),
            _ => () => TryNoteAgainAsync(id),
        };
        _ = RunNoteClickAsync(press, action == NoteLineAction.Open ? MeetingNoteAppsText.NoteNotFound : NoteNotSent);
    }

    // The note in Obsidian stays as it is; the line goes back to what the record says.
    private Task KeepNoteAsync(Guid id)
    {
        _noteAttempts.Remove(id);
        DrawNoteSend();
        return Task.CompletedTask;
    }

    // The same attempt again: what this window last asked for, or what the note's record calls for.
    private Task TryNoteAgainAsync(Guid id) =>
        _noteAttempts.GetValueOrDefault(id) is { } last
            ? AttemptNoteAsync(id, last.Send, last.ReplaceEdits)
            : AttemptNoteAsync(id, NoteStateOf(id)?.HasNote == true ? null : new NoteSendRequest(id));

    private async Task AttemptNoteAsync(Guid id, NoteSendRequest? send, bool replaceEdits = false)
    {
        if (NoteSend is not { } service || IsNoteSending(id))
        {
            return;
        }

        var attempt = new NoteAttempt(send, replaceEdits, Result: null);
        _noteAttempts[id] = attempt;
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
                result = send is null
                    ? await service.UpdateAsync(id, replaceEdits).ConfigureAwait(true)
                    : await service.SendAsync(send).ConfigureAwait(true);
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
            _noteAttempts.Remove(id);
        }
        else
        {
            _noteAttempts[id] = attempt with { Result = result };
        }

        if (_shuttingDownProductWindows)
        {
            return;
        }

        // A send saves the folder it was asked for, which the tab shows.
        RefreshNoteAppsTab();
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
        if (NoteSend is not { } service || IsNoteSending(id))
        {
            return;
        }

        if (service.ReadSetup().Setup.Obsidian is not { IsOn: true } setup)
        {
            OpenPage("meetings", "note-apps");
            return;
        }

        var list = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(list, "Folder");
        var problem = NoteProblemText();
        var content = NotePanel(NoteText("Folder", "BrandRowLabelStyle"), list, problem);
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = "Send to Obsidian",
            Content = content,
            PrimaryButtonText = "Send",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        IReadOnlyList<string> folders = [];

        async Task FillAsync()
        {
            var read = await service.ListFoldersAsync(setup.VaultPath).ConfigureAwait(true);
            folders = MeetingNoteAppsText.FolderChoices(setup.Folder, read);
            // The vault itself has no folder name of its own, so it goes by the vault's.
            list.ItemsSource = folders.Select(folder => folder.Length == 0 ? setup.VaultName : folder).ToArray();
            list.SelectedIndex = 0;
            if (read is null)
            {
                SetLiveRegion(problem, MeetingNoteAppsText.FoldersUnreadable, Visibility.Visible);
            }

            dialog.IsPrimaryButtonEnabled = true;
        }

        _ = RunNoteClickAsync(FillAsync, NoteNotSent);
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary &&
            !_shuttingDownProductWindows && list.SelectedIndex >= 0)
        {
            await AttemptNoteAsync(id, new NoteSendRequest(id, folders[list.SelectedIndex], Again: again)).ConfigureAwait(true);
        }
    }

    private async Task OpenNoteAsync(Guid id)
    {
        // Asked again at the click: the note may have been moved in Obsidian since the page was drawn.
        if (NoteSend is not { } service ||
            (await service.GetStateAsync(id).ConfigureAwait(true)).FilePath is not { } path)
        {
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
            ShowMessage(MeetingNoteAppsText.NoteNotFound, string.Empty, InfoBarSeverity.Warning);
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
            ShowMessage(MeetingNoteAppsText.NoteNotFound, string.Empty, InfoBarSeverity.Warning);
        }
    }

    internal void NoteAppsObsidianButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunNoteClickAsync(ShowObsidianSetupAsync, MeetingNoteAppsText.ChoiceNotSaved);

    private void RefreshNoteAppsTab()
    {
        if (_meetingsPageView is not { } view || NoteAppsProblemText is null || NoteSend is not { } service)
        {
            return;
        }

        var read = service.ReadSetup();
        var on = read.Setup.Obsidian is { IsOn: true } setup ? setup : null;
        view.NoteAppsObsidianOnText.Visibility = on is null ? Visibility.Collapsed : Visibility.Visible;
        view.NoteAppsObsidianStatusText.Text = on is null
            ? MeetingNoteAppsText.VaultNotChosenHint
            : MeetingNoteAppsText.SetupDescription(on);
        view.NoteAppsObsidianHelpText.Visibility = on is null ? Visibility.Visible : Visibility.Collapsed;
        view.NoteAppsObsidianButton.Content = on is null ? "Set up" : "Change";
        view.NoteAppsObsidianButton.IsEnabled = read.State != NoteAppsStoreState.NewerVersion;
        AutomationProperties.SetName(view.NoteAppsObsidianButton, on is null ? "Set up Obsidian" : "Change Obsidian");
        var problem = _noteChoiceNotSaved
            ? MeetingNoteAppsText.ChoiceNotSaved
            : MeetingNoteAppsText.StoreProblem(read.State);
        SetLiveRegion(
            NoteAppsProblemText,
            problem ?? string.Empty,
            problem is null ? Visibility.Collapsed : Visibility.Visible);
    }

    private async Task ShowObsidianSetupAsync()
    {
        if (NoteSend is not { } service)
        {
            return;
        }

        var read = service.ReadSetup();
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
        var summary = NotePartBox("AI summary", "With decisions and tasks.", parts.Summary);
        var ownNotes = NotePartBox("Your notes", "What you typed during the meeting.", parts.OwnNotes);
        var transcript = NotePartBox("Full transcript", "Every word, with who was speaking.", parts.Transcript);
        var noPart = NoteProblemText();
        noPart.Text = "Choose at least one.";
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = wasOn ? "Change Obsidian" : "Set up Obsidian",
            Content = NotePanel(
                NoteText("Your vault", "BrandRowTitleStyle"), hint, name, choose, notAVault,
                NoteText("What to send", "BrandRowTitleStyle"), summary, ownNotes, transcript, noPart),
            PrimaryButtonText = wasOn ? "Save" : "Turn on Obsidian",
            SecondaryButtonText = wasOn ? "Turn off" : string.Empty,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        NoteParts Ticked() => new(summary.IsChecked == true, ownNotes.IsChecked == true, transcript.IsChecked == true);

        void Draw()
        {
            name.Text = vault is null
                ? MeetingNoteAppsText.NoVaultChosen
                : Path.GetFileName(Path.TrimEndingDirectorySeparator(vault));
            hint.Text = vault is not null && found?.Contains(vault, StringComparer.OrdinalIgnoreCase) == true
                ? "We found this vault on your PC."
                : vault is null && found is { Count: 0 }
                    ? "We did not find a vault. Choose the folder of your Obsidian vault."
                    : string.Empty;
            hint.Visibility = hint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            choose.Content = vault is null ? "Choose folder…" : "Change…";
            AutomationProperties.SetName(choose, vault is null ? "Choose vault folder" : "Change vault");

            // With other vaults to offer, the button opens a list; with none, the folder picker.
            var others = (found ?? []).Where(path => !string.Equals(path, vault, StringComparison.OrdinalIgnoreCase)).ToArray();
            MenuFlyout? menu = null;
            if (others.Length > 0)
            {
                menu = new MenuFlyout();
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
                    "Choose another folder…",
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

            var isVault = await service.IsVaultAsync(folder.Path).ConfigureAwait(true);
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
            found = await service.FindVaultsAsync().ConfigureAwait(true);
            // A saved vault that is gone is not offered again as if it were there.
            if (vault is not null && !found.Contains(vault, StringComparer.OrdinalIgnoreCase) &&
                !await service.IsVaultAsync(vault).ConfigureAwait(true))
            {
                vault = null;
            }

            vault ??= found.Count > 0 ? found[0] : null;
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

        // The folder chosen before is kept only in the vault it was chosen in.
        var next = answer == ContentDialogResult.Secondary
            ? current! with { IsOn = false }
            : new ObsidianSetup(
                true,
                Ticked(),
                vault!,
                current is not null && string.Equals(current.VaultPath, vault, StringComparison.OrdinalIgnoreCase)
                    ? current.Folder
                    : ObsidianSetup.DefaultFolder);
        _noteChoiceNotSaved = !service.SaveSetup(read.Setup with { Obsidian = next });
        RefreshNoteAppsTab();
        if (_noteChoiceNotSaved && _meetingDetailView?.MeetingDetailPage.Visibility == Visibility.Visible)
        {
            ShowMessage(MeetingNoteAppsText.ChoiceNotSaved, string.Empty, InfoBarSeverity.Warning);
        }

        // A failure from before the change says nothing about the new setup.
        foreach (var finished in _noteAttempts.Where(pair => pair.Value.Result is not null).Select(pair => pair.Key).ToArray())
        {
            _noteAttempts.Remove(finished);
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

        _noteAttempts.Remove(id);
    }

    /// <summary>Waits for a note being written and holds off new ones until disposed: used around a delete.</summary>
    private async Task<IDisposable?> HoldNoteSendsAsync(Guid? meetingId)
    {
        if (NoteSend is not { } service)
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
