using System.IO;
using System.Security;
using EnviousWispr.App.Pages;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>Writing a meeting's summary, by its button or by itself when the meeting ends (#904).</summary>
public sealed partial class MainWindow
{
    internal async void MeetingGenerateSummaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDetailMeetingId is { } id)
        {
            await WriteMeetingSummaryAsync(id, automatic: null).ConfigureAwait(true);
        }
    }

    private Task _actionItemSaves = Task.CompletedTask;

    /// <summary>One tick at a time, each on the words the one before it saved. Ref: #911.</summary>
    internal void MeetingActionItemTicked(int line, bool done)
    {
        if (_activeDetailMeetingId is { } id)
        {
            _actionItemSaves = SaveActionItemAsync(_actionItemSaves, id, line, done);
        }
    }

    private async Task SaveActionItemAsync(Task before, Guid id, int line, bool done)
    {
        await before.ConfigureAwait(true);
        if (_meetingHost is null || _meetingDetailView is not { } view || _activeDetailMeetingId != id ||
            _shuttingDownProductWindows)
        {
            return;
        }

        string? saved = null;
        try
        {
            saved = await _meetingHost
                .SetActionItemAsync(id, view.MeetingSummaryBody.ShownSummary, line, done)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Said below, where the box goes back.
        }

        if (_shuttingDownProductWindows)
        {
            return;
        }

        if (saved is null)
        {
            view.MeetingSummaryBody.SetBox(line, !done);
            ShowMessage(
                Loc.T("Your change to the action item could not be saved."), string.Empty, InfoBarSeverity.Warning);
        }
        else if (_activeDetailMeetingId == id)
        {
            view.AcceptSummary(saved);
        }

        // A replaced summary is drawn now; the notes apps' lines and the draft's other column follow a tick.
        await LoadMeetingDetailAsync(id).ConfigureAwait(true);
    }

    /// <summary>The app writing an owed summary by itself, from any thread. Ref: #904.</summary>
    internal Task<MeetingAutoSummaryResult> WriteOwedMeetingSummaryAsync(
        MeetingAutoSummaryRun run, Action<Exception> onFault)
    {
        var done = new TaskCompletionSource<MeetingAutoSummaryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                done.SetResult(await WriteMeetingSummaryAsync(run.MeetingId, run).ConfigureAwait(true));
            }
            catch (Exception exception)
            {
                // The last line: nobody pressed for this one, and an error left on the window's queue closes the app.
                onFault(exception);
                done.SetResult(MeetingAutoSummaryResult.Ran);
            }
        });
        if (!queued)
        {
            done.SetResult(MeetingAutoSummaryResult.CannotWrite);
        }

        return done.Task;
    }

    /// <summary>
    /// The one writer for the button and for the app, so both show the same progress and neither writes a meeting the
    /// other is writing. One written by itself says a failure on the meeting and nowhere else.
    /// </summary>
    private async Task<MeetingAutoSummaryResult> WriteMeetingSummaryAsync(Guid id, MeetingAutoSummaryRun? automatic)
    {
        if (_meetingHost is null || _shuttingDownProductWindows)
        {
            return MeetingAutoSummaryResult.CannotWrite;
        }

        if (_meetingSummaries.IsWriting(id))
        {
            return MeetingAutoSummaryResult.AlreadyBeingWritten;
        }

        var open = _activeDetailMeetingId == id && _meetingDetailView is not null;
        if (await FlushPendingNotesSaveAsync().ConfigureAwait(true) == MeetingPageSave.Refused && open)
        {
            // No summary of the notes as they were before: the page shows words the disk does not have.
            _meetingDetailView!.MeetingSummaryStatusText.Text = NotesRefused;
            _meetingDetailView.MeetingSummaryStatusText.Visibility = Visibility.Visible;
            if (automatic is null)
            {
                Speak(_meetingDetailView.MeetingSummaryStatusText, NotesRefused);
            }

            return MeetingAutoSummaryResult.Ran;
        }

        if (_meetingSummaries.Begin(id) is not { } token)
        {
            return MeetingAutoSummaryResult.AlreadyBeingWritten;
        }

        var service = _meetingHost.GetRuntimeSnapshot().Preferences.SummaryProvider;
        if (_activeDetailMeetingId == id && _meetingDetailView is { } shown)
        {
            shown.MeetingSummaryStatusText.Visibility = Visibility.Collapsed;
            RefreshActiveMeetingDetailSummaryCard();
        }

        string? failure = null;
        var stillWanted = false;
        try
        {
            var outcome = await _meetingHost
                .GenerateSummaryAsync(id, ReportSummaryWait(id, token), automatic, token)
                .ConfigureAwait(true);
            var dropped = automatic is not null && outcome.FailureReason == MeetingSummaryFailureReason.Cancelled;
            failure = outcome.Succeeded || dropped ? null : MeetingSummaryCopy.FailureMessage(outcome, service);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Deleted or closing: there is nobody to tell.
        }
        finally
        {
            stillWanted = _meetingSummaries.Finish(id, failure, token);
        }

        if (_shuttingDownProductWindows)
        {
            return MeetingAutoSummaryResult.CannotWrite;
        }

        // A failure for a meeting that is not on screen is shown when the person comes back to it.
        if (!stillWanted || _meetingDetailView is null || _activeDetailMeetingId != id)
        {
            return MeetingAutoSummaryResult.Ran;
        }

        RefreshActiveMeetingDetailSummaryCard();
        if (failure is not null && automatic is null)
        {
            Speak(_meetingDetailView.MeetingSummaryStatusText, failure);
        }

        await LoadMeetingDetailAsync(id).ConfigureAwait(true);
        return MeetingAutoSummaryResult.Ran;
    }

    /// <summary>
    /// The summary sits above the notes, and one written by itself arrives while somebody may be typing in them or
    /// reading further down: what is on the screen there stays where it is. Ref: #904.
    /// </summary>
    private static void ShowSummaryKeepingNotesInPlace(MeetingDetailView view, string? summary)
    {
        var page = view.MeetingDetailPage;
        var notes = view.MeetingDetailNotesBox;
        if (!page.IsLoaded || !notes.IsLoaded)
        {
            view.ShowSummary(summary);
            return;
        }

        double NotesTop() => notes.TransformToVisual(page).TransformPoint(default).Y;
        var before = NotesTop();
        var held = notes.FocusState != FocusState.Unfocused || before <= 0;
        view.ShowSummary(summary);
        if (!held)
        {
            return;
        }

        page.UpdateLayout();
        var moved = NotesTop() - before;
        if (Math.Abs(moved) >= 1)
        {
            page.ChangeView(null, page.VerticalOffset + moved, null, disableAnimation: true);
        }
    }
}
