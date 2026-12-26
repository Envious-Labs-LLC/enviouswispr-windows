namespace EnviousWispr.Core.Presentation;

/// <summary>
/// Shared copy constants for persistent overlay cards read by both card views and the tray menu
/// so card buttons and tray choices never drift apart.
/// </summary>
public static class OverlayCardCopy
{
    public const string BluetoothCardTitle = "Bluetooth mic detected";
    public const string BluetoothCardSubtitle = "Bluetooth microphones can take a moment on a cold start.";
    public const string BluetoothGotItLabel = "Got it";
    public const string BluetoothAdjustSettingsLabel = "Adjust settings";

    public const string PolishSetupDefaultTitle = "Polish needs setup.";
    public const string PolishSetupDefaultSubtitle = "Pasted without AI polish.";
    public const string PolishSetupDefaultPrimaryLabel = "Set up AI polish";
    public const string PolishSetupNotNowLabel = "Not now";
}

/// <summary>Copy owner for the remote desktop paste discovery card.</summary>
public static class RemoteDesktopDiscoveryCopy
{
    public const string Body =
        "EnviousWispr copies instead of pasting in remote desktop apps by default. You can try experimental auto-paste in Settings.";

    public const string OpenSettingsLabel = "Open Settings";
    public const string DontShowAgainLabel = "Don't show again";

    public static string Title(string? appName)
    {
        var trimmed = appName?.Trim();
        return string.IsNullOrEmpty(trimmed)
            ? "Copied for remote desktop"
            : $"Copied for {trimmed}";
    }

    public static string Announcement(string title) => $"{title}. {Body}";
}

/// <summary>Shared copy constants for EnviousMeet call detection floating cards and tray menu choices.</summary>
public static class MeetingCallCardCopy
{
    public const string AskBody = "Save a local recording, transcript, notes, and summary for this call.";
    public const string AskRecordLabel = "Record";
    public const string AskNotNowLabel = "Not now";

    public const string EndStopNowLabel = "Stop and save";
    public const string EndKeepRecordingLabel = "Keep recording";
    public const string QuietTitle = "Still in a meeting?";
    public const string NoteCloseLabel = "Close";
    public const double NoteSeconds = 15;

    public static string QuietBody(int remainingSeconds) =>
        $"Recording stops in {remainingSeconds} seconds.";

    // The Mac's words and its short name for Teams.
    public static string NoteTitle(string? appName) => appName switch
    {
        null or "" => "Taking notes on this call",
        "Slack" => "Taking notes on this Slack huddle",
        "Microsoft Teams" => "Taking notes on this Teams call",
        _ => $"Taking notes on this {appName} call",
    };

    public static string AskTitle(string? appName)
    {
        var trimmed = appName?.Trim();
        return string.IsNullOrEmpty(trimmed)
            ? "Record this call?"
            : $"Record this {trimmed} call?";
    }

    public static string EndCountdownTitle(int remainingSeconds) =>
        $"Call ended. Stopping in {Math.Max(0, remainingSeconds)}s";

    public static string EndCountdownBody(string? appName)
    {
        var trimmed = appName?.Trim();
        return string.IsNullOrEmpty(trimmed)
            ? "Save your recording or keep capturing manually."
            : $"{trimmed} stopped using your microphone.";
    }
}
