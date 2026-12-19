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
