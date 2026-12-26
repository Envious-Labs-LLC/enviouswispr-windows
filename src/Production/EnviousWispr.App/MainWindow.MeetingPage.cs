using EnviousWispr.App.Pages;
using EnviousWispr.Core.Meetings;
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
    private const string NotesRefused = "Your notes couldn't be saved. They stay here until a save works.";
    private MeetingPageEdits? _meetingEdits;
    private bool _isMeetingMixPending;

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
        view.MeetingDetailDeleteMeetingButton.IsEnabled = false;
        view.MeetingDetailTitleBox.Text = view.MeetingDetailNotesBox.Text = string.Empty;
        view.MeetingDetailMetadataText.Text = view.MeetingDetailTranscriptText.Text = string.Empty;
        view.MeetingNotesSavedText.Text = string.Empty;
        view.MeetingDetailStatusChip.Visibility = Visibility.Collapsed;
        view.MeetingDetailTrackWarningText.Visibility = Visibility.Collapsed;
        view.MeetingDetailPlaybackRow.Visibility = Visibility.Collapsed;
        view.MeetingDetailAudioRemovedText.Visibility = Visibility.Collapsed;
        view.MeetingSummaryComparePanel.Visibility = Visibility.Collapsed;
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
        var title = record.Title ?? string.Empty;
        var anotherMeeting = edits.ShownId != record.Id;
        if (anotherMeeting)
        {
            (view.MeetingDetailTitleBox.Text, view.MeetingDetailNotesBox.Text) = edits.Show(record.Id, title, detail.Notes);
            view.MeetingNotesSavedText.Text = string.Empty;
        }
        else
        {
            if (edits.TakeSavedTitle(view.MeetingDetailTitleBox.Text, title))
            {
                view.MeetingDetailTitleBox.Text = title;
            }

            if (edits.TakeSavedNotes(view.MeetingDetailNotesBox.Text, detail.Notes))
            {
                view.MeetingDetailNotesBox.Text = detail.Notes;
                view.MeetingNotesSavedText.Text = string.Empty;
            }
        }

        view.MeetingDetailTitleBox.IsEnabled = view.MeetingDetailSaveTitleButton.IsEnabled = true;
        view.MeetingDetailExportButton.IsEnabled = true;
        view.MeetingDetailStatusChip.Visibility = Visibility.Visible;
        view.MeetingDetailNotesBox.IsEnabled = edits.NotesReadable;
        if (!edits.NotesReadable)
        {
            view.MeetingNotesSavedText.Text = "Your saved notes could not be read.";
        }

        if (anotherMeeting)
        {
            // A write refused earlier is tried again now that its meeting is back; unchanged boxes write nothing.
            _ = FlushPendingNotesSaveAsync();
            _ = SaveActiveMeetingTitleAsync();
        }
    }

    /// <summary>Delete waits for the mix: its files are not removed while the mix reads and writes beside them.</summary>
    private void EnableMeetingDeleteButtons(MeetingDetailView view, MeetingRecord record)
    {
        var free = !_isMeetingMixPending && record.State != MeetingLifecycleState.Recording;
        view.MeetingDetailDeleteAudioButton.IsEnabled = free && record.AudioKept;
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
}
