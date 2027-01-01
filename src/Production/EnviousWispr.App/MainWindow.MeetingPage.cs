using EnviousWispr.App.Pages;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>
/// The one set of meeting page boxes as it passes from meeting to meeting (#644): what is saved before another
/// meeting takes it, what is locked while one loads, what a redraw leaves alone, and the last save on the way out.
/// </summary>
public sealed partial class MainWindow
{
    private static string NotesRefused => Loc.T("Your notes couldn't be saved. They stay here until a save works.");
    private MeetingPageEdits? _meetingEdits;
    private bool _isMeetingMixPending;
    private string? _meetingNotesHint;
    private readonly Dictionary<Guid, Task<string?>> _meetingMixes = [];

    /// <summary>The page's last save, started as the window shuts down and joined by the exit.</summary>
    internal Task MeetingPageExitSave { get; private set; } = Task.CompletedTask;

    private void StartMeetingPageExitSave()
    {
        _meetingNotesSaveTimer?.Stop();
        if (_meetingEdits is { } edits && _meetingDetailView is { } view)
        {
            MeetingPageExitSave = edits.SaveEverythingAsync(view.MeetingDetailTitleBox.Text, view.MeetingDetailNotesBox.Text);
        }
    }

    /// <summary>Called before the page is given to another meeting. Both saves read their box before they return.</summary>
    private void LeaveShownMeeting()
    {
        if (_activeDetailMeetingId is not { } last)
        {
            return;
        }

        _ = FlushPendingNotesSaveAsync();
        _ = SaveActiveMeetingTitleAsync();
        _audioPlayback.Stop(last);
        _meetingEdits?.Clear();
        _activeDetailSnapshot = null;
        _activeDetailMixWavPath = null;
    }

    /// <summary>Until the next meeting has loaded, nothing of the last one can be read, typed into or pressed.</summary>
    private static void ClearMeetingDetail(MeetingDetailView view)
    {
        view.MeetingDetailTitleBox.IsEnabled = view.MeetingDetailSaveTitleButton.IsEnabled = false;
        view.MeetingDetailNotesBox.IsEnabled = view.MeetingDetailExportButton.IsEnabled = false;
        view.MeetingDetailTranscribeAgainButton.IsEnabled = view.MeetingDetailDeleteAudioButton.IsEnabled = false;
        view.MeetingDetailDeleteMeetingButton.IsEnabled = view.MeetingDetailSendNotesButton.IsEnabled = false;
        view.ShowNoteLine(NoteApp.Obsidian, null);
        view.ShowNoteLine(NoteApp.Notion, null);
        view.MeetingDetailTitleBox.Text = view.MeetingDetailNotesBox.Text = string.Empty;
        view.MeetingDetailMetadataText.Text = view.MeetingDetailTranscriptText.Text = string.Empty;
        view.MeetingNotesSavedText.Text = string.Empty;
        view.MeetingDetailStatusChip.Visibility = Visibility.Collapsed;
        view.MeetingDetailTrackWarningText.Visibility = Visibility.Collapsed;
        view.MeetingDetailPlaybackRow.Visibility = Visibility.Collapsed;
        view.MeetingDetailAudioRemovedText.Visibility = Visibility.Collapsed;
        view.MeetingSummaryComparePanel.Visibility = Visibility.Collapsed;
        SetLiveRegion(view.MeetingSummaryStaleNamesText, string.Empty, Visibility.Collapsed);
        SetLiveRegion(view.MeetingDetailSpeakerNoticeText, string.Empty, Visibility.Collapsed);
        view.MeetingDetailSpeakersCard.Show(null, []);
        view.ShowSummary(null);
    }

    /// <summary>Draws the title and notes boxes, and never over typing that is not saved yet.</summary>
    private void DrawMeetingBoxes(MeetingDetailView view, MeetingDetailSnapshot detail)
    {
        if (_meetingEdits is not { } edits)
        {
            return;
        }

        var record = detail.Record;
        var title = MeetingShownText.Title(record) ?? string.Empty;
        var anotherMeeting = edits.ShownId != record.Id;
        if (anotherMeeting)
        {
            (view.MeetingDetailTitleBox.Text, view.MeetingDetailNotesBox.Text) = edits.Show(record.Id, title, detail.Notes);
            view.MeetingNotesSavedText.Text = string.Empty;
        }
        else
        {
            if (edits.TakeSavedTitle(view.MeetingDetailTitleBox.Text, title) is { } nextTitle)
            {
                view.MeetingDetailTitleBox.Text = nextTitle;
            }

            if (edits.TakeSavedNotes(view.MeetingDetailNotesBox.Text, detail.Notes) is { } nextNotes)
            {
                view.MeetingDetailNotesBox.Text = nextNotes;
                view.MeetingNotesSavedText.Text = string.Empty;
                if (nextNotes != detail.Notes)
                {
                    _ = FlushPendingNotesSaveAsync(); // words the disk does not have yet
                }
            }
        }

        view.MeetingDetailTitleBox.IsEnabled = view.MeetingDetailSaveTitleButton.IsEnabled = true;
        view.MeetingDetailExportButton.IsEnabled = true;
        view.MeetingDetailStatusChip.Visibility = Visibility.Visible;
        view.MeetingDetailNotesBox.IsEnabled = edits.NotesReadable;
        _meetingNotesHint ??= view.MeetingDetailNotesBox.PlaceholderText; // read before it is ever changed
        view.MeetingDetailNotesBox.PlaceholderText = edits.NotesReadable ? _meetingNotesHint : string.Empty;
        if (!edits.NotesReadable)
        {
            view.MeetingNotesSavedText.Text = Loc.T("Your saved notes could not be read.");
        }

        if (anotherMeeting)
        {
            // A write refused earlier is tried again now that its meeting is back; unchanged boxes write nothing.
            _ = FlushPendingNotesSaveAsync();
            _ = SaveActiveMeetingTitleAsync();
        }
    }

    // Names entered and not yet saved, so a redraw in between does not put the old ones back.
    private readonly Dictionary<(Guid Meeting, Guid Assignment, int Voice), string> _meetingSpeakerNamesOnTheWay = [];
    private Task _meetingSpeakerNameWrites = Task.CompletedTask;

    /// <summary>Who is talking, why nobody is named where that is so, and whether the summary predates the names.</summary>
    private void RenderMeetingSpeakers(MeetingDetailView view, MeetingDetailSnapshot detail)
    {
        var record = detail.Record;
        var voices = MeetingSpeakers.Nameable(record);
        var assignment = MeetingSpeakers.Assignment(record);
        view.MeetingDetailSpeakersCard.Show(
            voices.Count == 0 ? null : $"{record.Id:N}{assignment:N}",
            voices.Select(voice => new SpeakerPersonRow(
                voice,
                voice == MeetingSpeakerLabel.You ? null : SpeakerTranscriptPresentation.ColourOf(voice),
                _meetingSpeakerNamesOnTheWay.TryGetValue((record.Id, assignment, voice), out var entered)
                    ? entered
                    : record.SpeakerNames?.GetValueOrDefault(voice) ?? string.Empty,
                // The card names a voice as the meeting's lines under it do.
                voice == MeetingSpeakerLabel.You
                    ? MeetingShownText.Speaker(MeetingTrackKind.Microphone, voice: null, names: null)
                    : MeetingShownText.Speaker(MeetingTrackKind.System, voice, names: null))
            {
                // The call's names are for the call's voices, not for yours.
                Offered = voice == MeetingSpeakerLabel.You ? [] : MeetingSpeakers.Offered(detail.CallNames, record.SpeakerNames, voice),
            }).ToArray());

        var notice = record.SpeakerState switch
        {
            MeetingSpeakerState.Failed => SpeakerTranscriptPresentation.FailedSentence,
            MeetingSpeakerState.DidNotFinish => SpeakerTranscriptPresentation.DidNotFinishSentence,
            MeetingSpeakerState.NoWordTimes => SpeakerTranscriptPresentation.NoWordTimesSentence,
            _ => null,
        };
        SetLiveRegion(
            MeetingDetailSpeakerNoticeText,
            notice ?? string.Empty,
            notice is null ? Visibility.Collapsed : Visibility.Visible);

        var staleNames = !string.IsNullOrWhiteSpace(detail.Summary) && record.SpeakerRevision > record.SummarySpeakerRevision;
        SetLiveRegion(
            MeetingSummaryStaleNamesText,
            staleNames ? Loc.T("Speaker names changed after this summary was written. Write the summary again to use the new names.") : string.Empty,
            staleNames ? Visibility.Visible : Visibility.Collapsed);
    }

    // One name at a time, in the order entered. The saved meeting redraws the page.
    internal void MeetingSpeakerNameEntered(Guid meetingId, Guid assignment, int voice, string name)
    {
        if (_meetingHost is not { } host)
        {
            return;
        }

        _meetingSpeakerNamesOnTheWay[(meetingId, assignment, voice)] = name;
        _meetingSpeakerNameWrites =
            SaveMeetingSpeakerNameAsync(_meetingSpeakerNameWrites, host, (meetingId, assignment, voice), name);
    }

    private async Task SaveMeetingSpeakerNameAsync(
        Task earlier,
        IMeetingUiHost host,
        (Guid Meeting, Guid Assignment, int Voice) box,
        string name)
    {
        var (meetingId, assignment, voice) = box;
        var saved = false;
        try
        {
            await earlier.ConfigureAwait(true);
            saved = await host.NameSpeakerAsync(meetingId, voice, name, assignment).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
        }

        // A later entry for the same voice is still on its way.
        if (_meetingSpeakerNamesOnTheWay.TryGetValue(box, out var latest) && latest == name)
        {
            _meetingSpeakerNamesOnTheWay.Remove(box);
        }

        if (!_shuttingDownProductWindows && _meetingDetailView is { } view && _activeDetailMeetingId == meetingId)
        {
            view.MeetingDetailSpeakersCard.Saved(voice, saved);
        }
    }

    /// <summary>One mix per meeting: a second opening joins the first, so Delete stays locked while any mixer writes.</summary>
    private Task<string?> MixMeetingAsync(IMeetingUiHost host, Guid id)
    {
        if (!_meetingMixes.TryGetValue(id, out var mix) || mix.IsCompleted)
        {
            _meetingMixes[id] = mix = host.EnsureMixedPlaybackWavAsync(id);
        }

        return mix;
    }

    /// <summary>Delete waits for the mix: its files are not removed while the mix reads and writes beside them.</summary>
    private void EnableMeetingDeleteButtons(MeetingDetailView view, MeetingRecord record)
    {
        var free = !_isMeetingMixPending && record.State != MeetingLifecycleState.Recording;
        view.MeetingDetailDeleteAudioButton.IsEnabled =
            free && record.AudioKept && record.State is MeetingLifecycleState.Ready or MeetingLifecycleState.Failed &&
            record.SpeakerState != MeetingSpeakerState.Pending;
        view.MeetingDetailDeleteMeetingButton.IsEnabled = free;
    }

    private void ShowMeetingPlayback(MeetingRecord record)
    {
        if (_meetingDetailView is not { } view)
        {
            return;
        }

        var hasPlayback = !string.IsNullOrEmpty(_activeDetailMixWavPath) && record.HasAudioSegments;
        view.MeetingDetailPlaybackRow.Visibility = hasPlayback ? Visibility.Visible : Visibility.Collapsed;
        UpdateMeetingPlaybackUi(_audioPlayback.CurrentState);
    }

    /// <summary>A settings box with the cursor in it holds typing that is not saved yet: a redraw leaves it alone.</summary>
    private static void ShowSavedSetting(TextBox box, string? saved)
    {
        if (box.FocusState == FocusState.Unfocused)
        {
            box.Text = saved ?? string.Empty;
        }
    }

    private async Task SaveActiveMeetingTitleAsync()
    {
        if (_meetingEdits is not { } edits || _meetingDetailView is not { } view)
        {
            return;
        }

        var result = await edits.SaveTitleAsync(view.MeetingDetailTitleBox.Text).ConfigureAwait(true);
        if (result == MeetingPageSave.Refused && !_shuttingDownProductWindows)
        {
            // Queued: the page change that took the box away also closes the message bar.
            DispatcherQueue.TryEnqueue(() => ShowMessage(Loc.T("The new name couldn't be saved."), string.Empty, InfoBarSeverity.Warning));
        }
    }

    internal void MeetingDetailNotesBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // This event comes late, also for text the page drew itself, so the box is compared with what was drawn.
        if (_meetingDetailView is not { } view || _meetingEdits?.NotesTyped(view.MeetingDetailNotesBox.Text) != true)
        {
            return;
        }

        view.MeetingNotesSavedText.Text = Loc.T("Editing...");
        _meetingNotesSaveTimer ??= CreateNotesSaveTimer();
        _meetingNotesSaveTimer.Stop();
        _meetingNotesSaveTimer.Start();
    }

    internal async void MeetingDetailNotesBox_LostFocus(object sender, RoutedEventArgs e) =>
        await FlushPendingNotesSaveAsync().ConfigureAwait(true);

    private DispatcherTimer CreateNotesSaveTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            await FlushPendingNotesSaveAsync().ConfigureAwait(true);
        };
        return timer;
    }

    private async Task<MeetingPageSave> FlushPendingNotesSaveAsync()
    {
        _meetingNotesSaveTimer?.Stop();
        if (_meetingEdits is not { ShownId: { } id } edits || _meetingDetailView is not { } view)
        {
            return MeetingPageSave.Nothing;
        }

        var result = await edits.SaveNotesAsync(view.MeetingDetailNotesBox.Text).ConfigureAwait(true);
        if (result == MeetingPageSave.Saved && !_shuttingDownProductWindows && _activeDetailMeetingId == id)
        {
            // Saving notes raises no meeting update, and the note line depends on them.
            _ = RefreshNoteSendAsync(id);
        }

        if (_shuttingDownProductWindows || edits.ShownId != id)
        {
            return result;
        }

        if (result != MeetingPageSave.Nothing && edits.NotesReadable)
        {
            view.MeetingNotesSavedText.Text = result == MeetingPageSave.Saved ? Loc.T("Saved") : NotesRefused;
        }
        else if (view.MeetingNotesSavedText.Text == Loc.T("Editing..."))
        {
            view.MeetingNotesSavedText.Text = string.Empty;
        }

        return result;
    }
}
