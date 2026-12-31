using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Presentation;

/// <summary>
/// Shared copy for persistent overlay cards read by both card views and the tray menu
/// so card buttons and tray choices never drift apart.
/// </summary>
public static class OverlayCardCopy
{
    public static string BluetoothCardTitle => Loc.T("Bluetooth mic detected");
    public static string BluetoothCardSubtitle => Loc.T("Bluetooth microphones can take a moment on a cold start.");
    public static string BluetoothGotItLabel => Loc.T("Got it");
    public static string BluetoothAdjustSettingsLabel => Loc.T("Adjust settings");

    public static string PolishSetupDefaultTitle => Loc.T("Polish needs setup.");
    public static string PolishSetupDefaultSubtitle => Loc.T("Pasted without AI polish.");
    public static string PolishSetupDefaultPrimaryLabel => Loc.T("Set up AI polish");
    public static string PolishSetupNotNowLabel => Loc.T("Not now");
}

/// <summary>Copy owner for the remote desktop paste discovery card.</summary>
public static class RemoteDesktopDiscoveryCopy
{
    public static string Body =>
        Loc.T("EnviousWispr copies instead of pasting in remote desktop apps by default. You can try experimental auto-paste in Settings.");

    public static string OpenSettingsLabel => Loc.T("Open Settings");
    public static string DontShowAgainLabel => Loc.T("Don't show again");

    public static string Title(string? appName)
    {
        var trimmed = appName?.Trim();
        return string.IsNullOrEmpty(trimmed)
            ? Loc.T("Copied for remote desktop")
            : Loc.Format("Copied for {0}", trimmed);
    }

    public static string Announcement(string title) => $"{title}. {Body}";
}

/// <summary>Shared copy for EnviousMeet call detection floating cards and tray menu choices.</summary>
public static class MeetingCallCardCopy
{
    public static string AskBody => Loc.T("Save a local recording, transcript, notes, and summary for this call.");
    public static string AskRecordLabel => Loc.T("Record");
    public static string AskNotNowLabel => Loc.T("Not now");

    public static string EndStopNowLabel => Loc.T("Stop and save");
    public static string EndKeepRecordingLabel => Loc.T("Keep recording");
    public static string QuietTitle => Loc.T("Still in a meeting?");
    public static string NoteCloseLabel => Loc.T("Close");
    public const double NoteSeconds = 15;

    public static string QuietBody(int remainingSeconds) =>
        Loc.Format("Recording stops in {0} seconds.", remainingSeconds);

    // The Mac's words and its short name for Teams.
    public static string NoteTitle(string? appName) => appName switch
    {
        null or "" => Loc.T("Taking notes on this call"),
        "Slack" => Loc.T("Taking notes on this Slack huddle"),
        "Microsoft Teams" => Loc.T("Taking notes on this Teams call"),
        _ => Loc.Format("Taking notes on this {0} call", appName),
    };

    public static string AskTitle(string? appName)
    {
        var trimmed = appName?.Trim();
        return string.IsNullOrEmpty(trimmed)
            ? Loc.T("Record this call?")
            : Loc.Format("Record this {0} call?", trimmed);
    }

    public static string EndCountdownTitle(int remainingSeconds) =>
        Loc.Format("Call ended. Stopping in {0}s", Math.Max(0, remainingSeconds));

    public static string EndCountdownBody(string? appName)
    {
        var trimmed = appName?.Trim();
        return string.IsNullOrEmpty(trimmed)
            ? Loc.T("Save your recording or keep capturing manually.")
            : Loc.Format("{0} stopped using your microphone.", trimmed);
    }
}
