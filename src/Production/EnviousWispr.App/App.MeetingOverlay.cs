using EnviousWispr.App.Overlay;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;

namespace EnviousWispr.App;

/// <summary>
/// The one window that floats on the screen while a meeting is recorded. It follows the recording itself and not the
/// button that was pressed, so it is right however a recording starts or ends. Its fields belong to the window's thread.
/// </summary>
public partial class App
{
    private MeetingRecordingOverlayWindow? _meetingOverlay;
    private Guid? _recordedMeetingId;

    /// <summary>Call from any thread after the recording or its settings changed.</summary>
    private void RefreshMeetingOverlay() => PostToLiveWindow(FollowRecording);

    private void FollowRecording(MainWindow window)
    {
        if (_meetingCoordinator is not { } coordinator)
        {
            return;
        }

        // Nothing while a start or a stop is still running.
        var recording = coordinator.NextPress == MeetingPress.Stop ? coordinator.ActiveMeetingId : null;
        var preferences = _settings.Preferences.EffectiveMeetings;
        if (_meetingOverlay is null && recording is not null &&
            preferences.RecordingOverlayMode != MeetingOverlayMode.MaxStealth && window.MeetingNotes is { } notes)
        {
            _meetingOverlay = CreateMeetingOverlay(window, notes);
        }

        if (_meetingOverlay is { } overlay)
        {
            overlay.SetMode(preferences.RecordingOverlayMode);
            overlay.SetElapsed(coordinator.ActiveElapsed);
            overlay.SetRecording(recording);
            ReportMeetingOverlayCaptureRefusal(overlay);
        }

        var before = _recordedMeetingId;
        _recordedMeetingId = recording;
        if (before is { } ended && ended != recording)
        {
            _ = SaveNotesOfEndedMeetingAsync(window, ended);
        }
    }

    private MeetingRecordingOverlayWindow CreateMeetingOverlay(MainWindow window, MeetingNotesDraft notes)
    {
        var overlay = new MeetingRecordingOverlayWindow(notes);
        // Only here: a place that is still being saved would otherwise be undone by the next refresh.
        overlay.SetPlace(_settings.Preferences.EffectiveMeetings.RecordingOverlayPlace);
        overlay.StopRequested += () => _ = window.StopMeetingFromOverlayAsync(ShowTrayWarning);
        overlay.OpenInHistoryRequested += meetingId =>
        {
            window.BringToFront();
            _ = window.OpenMeetingDetailAsync(meetingId);
        };
        overlay.PlaceChanged += place => _ = SaveMeetingPreferencesFromAppAsync(
            preferences => preferences with { RecordingOverlayPlace = place }, CancellationToken.None);

        // The main window already shows the theme the person chose, or Windows' own.
        var root = window.Content as FrameworkElement;
        void FollowTheme(FrameworkElement sender, object args) => overlay.ApplyTheme(sender.ActualTheme);
        if (root is not null)
        {
            overlay.ApplyTheme(root.ActualTheme);
            root.ActualThemeChanged += FollowTheme;
        }

        window.CloseMeetingOverlay = () =>
        {
            window.CloseMeetingOverlay = null;
            _meetingOverlay = null;
            if (root is not null)
            {
                root.ActualThemeChanged -= FollowTheme;
            }

            overlay.Dispose();
        };
        return overlay;
    }

    /// <summary>Called each second by the meeting timer, from its own thread.</summary>
    private void ShowMeetingOverlayTime()
    {
        if (_meetingOverlay is null)
        {
            return;
        }

        PostToLiveWindow(_ =>
        {
            if (_meetingOverlay is { } overlay && _meetingCoordinator is { } coordinator)
            {
                overlay.SetElapsed(coordinator.ActiveElapsed);
                ReportMeetingOverlayCaptureRefusal(overlay);
            }
        });
    }

    // As for the call cards: the overlay is shown anyway, and the number says why it is in captures.
    private void ReportMeetingOverlayCaptureRefusal(MeetingRecordingOverlayWindow overlay)
    {
        if (overlay.TakeCaptureRefusal() is { } refusal)
        {
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.OverlayCaptureExclusionRefused,
                SystemError: refusal));
        }
    }

    /// <summary>
    /// Both boxes' words go to the disk as the recording ends. Where that is refused, the card that held them has just
    /// left the screen, so the meeting's page comes up with them.
    /// </summary>
    private async Task SaveNotesOfEndedMeetingAsync(MainWindow window, Guid meetingId)
    {
        if (window.MeetingNotes is not { } notes ||
            await notes.FlushAsync(meetingId).ConfigureAwait(true) != MeetingPageSave.Refused ||
            Leaving)
        {
            return;
        }

        window.BringToFront();
        _ = window.OpenMeetingDetailAsync(meetingId);
        ShowTrayWarning(Loc.T("Meeting notes"), MainWindow.NotesRefused);
    }
}
