using EnviousWispr.App.Pages;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Words = EnviousWispr.Presentation.NoteClientsText;

namespace EnviousWispr.App;

/// <summary>Notes that go by themselves: the meeting page's line, and what the Send dialogs start with. Ref: #842.</summary>
public sealed partial class MainWindow
{
    private NoteAutoSender? _noteAuto;
    private (Guid MeetingId, NoteAutoState State)? _noteAutoState;

    /// <summary>Follows this sender, and no longer the one before. Null: the window is closing.</summary>
    private void WatchNoteAuto(NoteAutoSender? sender)
    {
        if (_noteAuto is { } before)
        {
            before.StateChanged -= OnNoteAutoStateChanged;
        }

        if (MeetingNotes is { } notes)
        {
            notes.BecameSaved -= WakeNoteAuto;
            if (sender is not null)
            {
                notes.BecameSaved += WakeNoteAuto;
            }
        }

        _noteAuto = sender;
        if (sender is not null)
        {
            sender.StateChanged += OnNoteAutoStateChanged;
        }
    }

    // Saved notes raise no meeting update, and until now they were the reason to wait.
    private void WakeNoteAuto(Guid meetingId) => _ = _noteAuto?.WakeAsync(meetingId);

    // Comes on a background thread.
    private void OnNoteAutoStateChanged(Guid meetingId) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_shuttingDownProductWindows && _activeDetailMeetingId == meetingId)
            {
                _ = RefreshNoteSendAsync(meetingId);
            }
        });

    private async Task RefreshNoteAutoAsync(Guid meetingId, int version)
    {
        if (_noteAuto is not { } sender)
        {
            return;
        }

        NoteAutoState state;
        try
        {
            state = await sender.GetStateAsync(meetingId).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // The page keeps the line it has.
            return;
        }

        if (version != _noteRefreshVersion || _shuttingDownProductWindows || _activeDetailMeetingId != meetingId)
        {
            return;
        }

        _noteAutoState = (meetingId, state);
        DrawNoteSend();
        if (state.NextTryAt - DateTimeOffset.UtcNow is { } wait && wait > TimeSpan.Zero)
        {
            // Not awaited: a click that refreshes the page does not wait for the next try.
            _ = RefreshAfterNextTryAsync(meetingId, version, wait);
        }
    }

    // A try that changes nothing is not told, and the line names the time of the next one.
    private async Task RefreshAfterNextTryAsync(Guid meetingId, int version, TimeSpan wait)
    {
        await Task.Delay(wait + TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        if (version == _noteRefreshVersion && !_shuttingDownProductWindows && _activeDetailMeetingId == meetingId)
        {
            await RefreshNoteSendAsync(meetingId).ConfigureAwait(true);
        }
    }

    private NoteAutoState? NoteAutoStateOf(Guid id) =>
        _noteAutoState is { } known && known.MeetingId == id ? known.State : null;

    /// <summary>Draws the line and answers which app's own line it stands for.</summary>
    private NoteApp? DrawNoteAuto(MeetingDetailView view, Guid id)
    {
        if (NoteAutoStateOf(id) is not { } state)
        {
            view.ShowAutoNoteLine(NoteApp.Obsidian, null);
            return null;
        }

        var (line, inPlaceOf) = NoteAutoText.Shown(
            state,
            NoteClients?.Read().Setup.IsAnythingAutomatic == true,
            DateTimeOffset.UtcNow,
            app => NoteStateOf(id, app),
            app => _noteAttempts.ContainsKey((id, app)));
        view.ShowAutoNoteLine(NoteAutoText.AppOf(state) ?? NoteApp.Obsidian, line);
        return inPlaceOf;
    }

    /// <summary>What a button of that line does. Null: the button is one of the apps' own.</summary>
    private Func<Task>? NoteAutoPress(Guid id, NoteApp app, NoteLineAction action)
    {
        if (NoteAsk.There(action, id, NoteAutoStateOf(id)?.Place) is { } ask)
        {
            return () => AttemptNoteAsync(id, app, ask);
        }

        return action switch
        {
            NoteLineAction.SendNotes => () =>
            {
                if (_meetingDetailView?.MeetingDetailSendNotesButton is { IsEnabled: true } button)
                {
                    button.Flyout.ShowAt(button);
                }

                return Task.CompletedTask;
            },
            NoteLineAction.WriteSummary => () => WriteMeetingSummaryAsync(id, automatic: null),
            NoteLineAction.DoNotSend => () => StopNoteAutoAsync(id),
            NoteLineAction.EditClients => () =>
            {
                OpenPage("meetings", "note-apps");
                return Task.CompletedTask;
            },
            NoteLineAction.TurnOnApp => app switch
            {
                NoteApp.Notion => () => ShowNotionSetupAsync(NotionSetupStart.Setup),
                NoteApp.OneNote => ShowOneNoteSetupAsync,
                _ => ShowObsidianSetupAsync,
            },
            _ => null,
        };
    }

    private async Task StopNoteAutoAsync(Guid id)
    {
        if (_noteAuto is not { } sender)
        {
            return;
        }

        var saved = await sender.StopAsync(id).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        if (!saved)
        {
            ShowMessage(NoteAutoText.StopNotSaved, string.Empty, InfoBarSeverity.Warning);
        }

        if (_activeDetailMeetingId == id)
        {
            await RefreshNoteSendAsync(id).ConfigureAwait(true);
        }
    }

    private async Task RemoveNoteAsync(Guid id, NoteApp app)
    {
        var (title, body) = MeetingNoteAppsText.RemoveQuestion(app);
        if (NoteSendTo(app) is not { } service || IsNoteSending(id, app) ||
            !await ConfirmAsync(title, body, Core.Localization.Loc.T("Remove"), Core.Localization.Loc.T("Cancel"))
                .ConfigureAwait(true) ||
            _shuttingDownProductWindows)
        {
            return;
        }

        var result = await service.RemoveAsync(id).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        // What was said of the note before it was taken out is no longer about anything.
        if (result.Succeeded)
        {
            _noteAttempts.Remove((id, app));
        }

        ShowMessage(
            MeetingNoteAppsText.RemoveResult(
                app, result, app == NoteApp.Obsidian ? Obsidian?.ReadSetup().Setup.Obsidian?.VaultName : null),
            string.Empty,
            result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        if (_activeDetailMeetingId == id)
        {
            await RefreshNoteSendAsync(id).ConfigureAwait(true);
        }
    }

    /// <summary>Who the meeting was with, and the place a send to this app starts with: the client's, else the app's own.</summary>
    private async Task<(NoteClientMatch Match, NoteClientPlace? Place)> NoteSendStartAsync(Guid id, NoteApp app)
    {
        var match = _noteAuto is { } sender
            ? await sender.FindClientAsync(id).ConfigureAwait(true)
            : new NoteClientMatch(NoteClientMatchKind.NoClient);
        return (match, match.Client?.Place is { } place && place.App == app ? place : NotePlaceOfApp(app));
    }

    /// <summary>The tick that makes the one other person a client. Null: there is nobody to offer.</summary>
    private static CheckBox? NoteFutureBox(NoteClientMatch match)
    {
        if (match.OfferName is not { } name)
        {
            return null;
        }

        var label = Words.SendFuture(name);
        var box = new CheckBox { Content = NoteText(label, "BrandRowLabelStyle"), IsChecked = false };
        AutomationProperties.SetName(box, label);
        return box;
    }

    // OneNote's section is chosen in setup, so one click sends where there is nothing to tick.
    private async Task SendToOneNoteSectionAsync(Guid id)
    {
        var (match, place) = await NoteSendStartAsync(id, NoteApp.OneNote).ConfigureAwait(true);
        if (place is null || match.OfferName is null)
        {
            await AttemptNoteAsync(id, NoteApp.OneNote, NoteAsk.To(id, place, match, remember: false)).ConfigureAwait(true);
            return;
        }

        await AskAndSendNoteAsync(
            id, NoteApp.OneNote, MeetingNoteAppsText.SendItem(NoteApp.OneNote), match, place,
            MeetingNoteAppsText.OneNote.Section, place.FolderName).ConfigureAwait(true);
    }

    private async Task AskAndSendNoteAsync(
        Guid id, NoteApp app, string title, NoteClientMatch match, NoteClientPlace? place, string about, string placeName)
    {
        if (_shuttingDownProductWindows)
        {
            return;
        }

        var content = NotePanel(NoteText(about, "BrandHelperStyle"), NoteText(placeName, "BrandRowLabelStyle"));
        var remember = place is null ? null : NoteFutureBox(match);
        if (remember is not null)
        {
            content.Children.Add(remember);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = MeetingNoteAppsText.Notion.Send,
            CloseButtonText = MeetingNoteAppsText.Notion.Cancel,
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary &&
            !_shuttingDownProductWindows)
        {
            await AttemptNoteAsync(id, app, NoteAsk.To(id, place, match, remember?.IsChecked == true)).ConfigureAwait(true);
        }
    }

    // The note is there. A client that cannot be saved is said, and the note stays sent.
    private void SaveTickedClient(NoteAsk ask)
    {
        if (ask.Client is not { } client)
        {
            return;
        }

        if (NoteClients?.Save(client.Name, client.Number, client.Place, automatic: true) is null)
        {
            ShowMessage(Words.SentButNotSaved(client.Name), string.Empty, InfoBarSeverity.Warning);
            return;
        }

        RefreshNoteAppsTab();
    }
}
