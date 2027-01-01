using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Meetings;

/// <summary>
/// The recording consent notice: no meeting records until the person at this PC has ticked it.
/// </summary>
/// <remarks>The three paragraphs and the checkbox label live in the page markup, word for word from macOS.</remarks>
public static class MeetingRecordingNotice
{
    /// <summary>The standing window banner, while call detection is on and the box is not ticked.</summary>
    public static string BannerTitle => Loc.T("Read the recording notice before your next call");

    public static string BannerBody => Loc.T("Call detection is on, but nothing records until you tick the box on EnviousMeet.");

    public static string RefusedTitle => Loc.T("Read the recording notice first");

    /// <summary>Shown beside the box, when a start by hand brought the person to it.</summary>
    public static string HandStartBody => Loc.T("Tick the box below, then start recording.");

    /// <summary>Shown when nobody clicked, so the page is not open.</summary>
    public static string AutoStartBody => Loc.T("Open EnviousMeet, tick the box under the recording notice, then start the meeting again.");

    /// <summary>
    /// The settings once the box is ticked. Call detection that was still off then asks before recording, as macOS
    /// watches once its setup is done; a mode already chosen stays, and so does a later "Off". Ref: #917.
    /// </summary>
    public static MeetingPreferences Accept(MeetingPreferences preferences) => preferences with
    {
        RecordingNoticeAccepted = true,
        CallDetectionMode =
            preferences is { RecordingNoticeAccepted: false, CallDetectionMode: MeetingCallDetectionMode.Off }
                ? MeetingCallDetectionMode.Ask
                : preferences.CallDetectionMode,
    };

    /// <summary>Why a start is refused, or null when the notice has been accepted.</summary>
    public static string? StartBlocker(MeetingPreferences preferences) =>
        preferences.RecordingNoticeAccepted ? null : AutoStartBody;

    /// <summary>Call detection is on, so a call could come before the person has seen the notice.</summary>
    public static bool NeedsAttention(MeetingPreferences preferences) =>
        !preferences.RecordingNoticeAccepted && preferences.CallDetectionMode != MeetingCallDetectionMode.Off;
}
