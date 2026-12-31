using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Presentation;

/// <summary>One choice surfaced at the top of the Windows tray menu for an active persistent overlay card.</summary>
public sealed record OverlayCardMenuChoice(string Title, PillActionKind Action);

/// <summary>
/// Builds tray menu title and action choices from the currently visible persistent overlay card (#5047).
/// Timed pills and notices return <see langword="null"/> because they dismiss on their own.
/// Labels are read from <see cref="OverlayCardCopy"/> and <see cref="RemoteDesktopDiscoveryCopy"/> so
/// the tray menu and floating overlay card stay synchronized.
/// </summary>
public sealed record OverlayCardMenu(
    DictationOverlayState PresentationState,
    string Title,
    IReadOnlyList<OverlayCardMenuChoice> Choices)
{
    /// <summary>Sentence appended to persistent overlay card screen-reader announcements.</summary>
    public static string MenuHint => Loc.T("Its choices are also in the EnviousWispr tray menu.");

    public static OverlayCardMenu? Make(DictationStatus? status)
    {
        if (!status.HasValue)
        {
            return null;
        }

        var current = status.Value;
        switch (current.State)
        {
            case DictationOverlayState.PolishSetupCard:
            {
                var title = string.IsNullOrWhiteSpace(current.Text)
                    ? OverlayCardCopy.PolishSetupDefaultTitle
                    : current.Text;
                var primary = current.Action is { Label.Length: > 0 } action
                    ? action
                    : new PillAction(
                        OverlayCardCopy.PolishSetupDefaultPrimaryLabel,
                        PillActionKind.OpenPolishSettings);
                return new OverlayCardMenu(
                    DictationOverlayState.PolishSetupCard,
                    title,
                    [
                        new(primary.Label, primary.Kind),
                        new(OverlayCardCopy.PolishSetupNotNowLabel, PillActionKind.DismissOverlayCard),
                    ]);
            }

            case DictationOverlayState.BluetoothCard:
                return new OverlayCardMenu(
                    DictationOverlayState.BluetoothCard,
                    OverlayCardCopy.BluetoothCardTitle,
                    [
                        new(OverlayCardCopy.BluetoothGotItLabel, PillActionKind.DismissOverlayCard),
                        new(OverlayCardCopy.BluetoothAdjustSettingsLabel, PillActionKind.OpenMicrophoneSettings),
                    ]);

            case DictationOverlayState.RemoteDesktopDiscovery:
            {
                var title = string.IsNullOrWhiteSpace(current.Text)
                    ? RemoteDesktopDiscoveryCopy.Title(null)
                    : current.Text;
                return new OverlayCardMenu(
                    DictationOverlayState.RemoteDesktopDiscovery,
                    title,
                    [
                        new(RemoteDesktopDiscoveryCopy.OpenSettingsLabel, PillActionKind.OpenClipboardSettings),
                        new(RemoteDesktopDiscoveryCopy.DontShowAgainLabel, PillActionKind.DismissRemoteDesktopDiscovery),
                    ]);
            }

            case DictationOverlayState.MeetingCallAsk:
            {
                var title = string.IsNullOrWhiteSpace(current.Text)
                    ? MeetingCallCardCopy.AskTitle(null)
                    : current.Text;
                return new OverlayCardMenu(
                    DictationOverlayState.MeetingCallAsk,
                    title,
                    [
                        new(MeetingCallCardCopy.AskRecordLabel, PillActionKind.StartDetectedMeeting),
                        new(MeetingCallCardCopy.AskNotNowLabel, PillActionKind.DismissMeetingCallPrompt),
                    ]);
            }

            case DictationOverlayState.MeetingCallNote:
                return new OverlayCardMenu(
                    DictationOverlayState.MeetingCallNote,
                    current.Text,
                    [
                        new(MeetingCallCardCopy.EndStopNowLabel, PillActionKind.StopDetectedMeetingNow),
                        new(MeetingCallCardCopy.NoteCloseLabel, PillActionKind.DismissOverlayCard),
                    ]);

            case DictationOverlayState.MeetingCallEndCountdown:
            {
                var title = string.IsNullOrWhiteSpace(current.Text)
                    ? MeetingCallCardCopy.EndCountdownTitle(10)
                    : current.Text;
                return new OverlayCardMenu(
                    DictationOverlayState.MeetingCallEndCountdown,
                    title,
                    [
                        new(MeetingCallCardCopy.EndStopNowLabel, PillActionKind.StopDetectedMeetingNow),
                        new(MeetingCallCardCopy.EndKeepRecordingLabel, PillActionKind.KeepDetectedMeetingRecording),
                    ]);
            }

            case DictationOverlayState.StarCard:
                return new OverlayCardMenu(
                    DictationOverlayState.StarCard,
                    StarCardCopy.AskLine,
                    [
                        new(StarCardCopy.StarLabel, PillActionKind.StarOnGitHub),
                        new(StarCardCopy.NoThanksLabel, PillActionKind.DismissStarCard),
                    ]);

            default:
                return null;
        }
    }
}
