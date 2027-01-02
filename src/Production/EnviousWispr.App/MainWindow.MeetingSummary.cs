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

    // What the last tick left in the summary it was put on.
    private Task<(Guid Id, string Summary)> _actionItemSaves = Task.FromResult((Guid.Empty, string.Empty));

    /// <summary>One tick at a time, each on the summary it was clicked on. Ref: #911.</summary>
    internal void MeetingActionItemTicked(int line, bool done)
    {
        if (_activeDetailMeetingId is { } id && _meetingDetailView is { } view)
        {
            var waitsFor = _actionItemSaves.IsCompleted ? null : _actionItemSaves;
            _actionItemSaves = SaveActionItemAsync(waitsFor, id, view.MeetingSummaryBody.ShownSummary, line, done);
        }
    }

    // Saved even when another meeting has been opened since; only the open page is redrawn.
    private async Task<(Guid Id, string Summary)> SaveActionItemAsync(
        Task<(Guid Id, string Summary)>? before, Guid id, string clickedOn, int line, bool done)
    {
        var text = clickedOn;
        if (before is not null)
        {
            // A tick that waited goes on what the one before it left, where only ticks differ from what was clicked on.
            var (other, left) = await before.ConfigureAwait(true);
            if (other == id && MeetingActionItems.WithoutMarks(left) == MeetingActionItems.WithoutMarks(clickedOn))
            {
                text = left;
            }
        }

        if (_meetingHost is null || _shuttingDownProductWindows)
        {
            return (id, text);
        }

        string? saved = null;
        try
        {
            saved = await _meetingHost.SetActionItemAsync(id, text, line, done).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Said below, where the box goes back.
        }

        if (_shuttingDownProductWindows)
        {
            return (id, saved ?? text);
        }

        var shown = _activeDetailMeetingId == id ? _meetingDetailView : null;
        if (saved is null)
        {
            // Back to what the summary says, which after two quick clicks is not the opposite of the last one.
            shown?.MeetingSummaryBody.SetBox(line, MeetingActionItems.Set(text, line, true) == text);
            ShowMessage(
                Loc.T("Your change to the action item could not be saved."), string.Empty, InfoBarSeverity.Warning);
        }
        else
        {
            shown?.AcceptSummary(saved);
        }

        // A replaced summary is drawn now; the notes apps' lines and the draft's other column follow a tick.
        if (shown is not null)
        {
            await LoadMeetingDetailAsync(id).ConfigureAwait(true);
        }

        return (id, saved ?? text);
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

        // First the newest words of every box that shows this meeting's notes, on the page or in the recording overlay.
        if (MeetingNotes is { } notes && await notes.FlushAsync(id).ConfigureAwait(true) == MeetingPageSave.Refused)
        {
            // No summary of the notes as they were before: a box shows words the disk does not have.
            if (_activeDetailMeetingId == id && _meetingDetailView is { } refusedOn)
            {
                refusedOn.MeetingSummaryStatusText.Text = NotesRefused;
                refusedOn.MeetingSummaryStatusText.Visibility = Visibility.Visible;
                if (automatic is null)
                {
                    Speak(refusedOn.MeetingSummaryStatusText, NotesRefused);
                }
            }

            return MeetingAutoSummaryResult.Ran;
        }

        var service = _meetingHost.GetRuntimeSnapshot().Preferences.SummaryProvider;
        if (_meetingSummaries.Begin(id, service) is not { } token)
        {
            return MeetingAutoSummaryResult.AlreadyBeingWritten;
        }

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
            if (!outcome.Succeeded &&
                outcome.FailureReason is MeetingSummaryFailureReason.EgMNotInstalled or MeetingSummaryFailureReason.EgMMemoryTooLow)
            {
                RequestEgMInventoryRefresh(force: true);
            }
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
            if (_meetingDetailView.MeetingSummaryStatusText.Visibility == Visibility.Visible)
            {
                Speak(_meetingDetailView.MeetingSummaryStatusText, failure);
            }
            else if (_meetingDetailView.MeetingSummaryReadinessPanel.Visibility == Visibility.Visible)
            {
                Speak(_meetingDetailView.MeetingSummaryReadinessText, _meetingDetailView.MeetingSummaryReadinessText.Text);
            }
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
