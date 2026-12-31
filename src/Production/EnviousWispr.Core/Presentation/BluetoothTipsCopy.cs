namespace EnviousWispr.Core.Presentation;

/// <summary>
/// Shared user copy for the Bluetooth microphone cold-start card and the Settings &gt; Microphone guide.
/// </summary>
public static class BluetoothTipsCopy
{
    public const string TipTiming = "After your mic has been idle, wait 1 to 2 seconds before speaking.";

    public const string TipReadiness = "Microphone readiness keeps follow-up dictations ready for up to 30 seconds (on by default).";

    public const string TipHeadphones = "Built-in or wired mics usually avoid this startup delay.";

    public const string SettingsHeader = "Using a Bluetooth microphone?";

    public const string SettingsSubtitle = "Cold-start tips and preferred mic order.";

    public const string SettingsIntro = "Bluetooth mics may take 1 to 2 seconds to wake after being idle. Keeping your mic ready reduces the delay.";

    public const string MicOrder = "Preferred mic order: Built-in or wired > USB > Bluetooth";

    public const string SettingsPostscript = "Built-in, wired, and USB mics do not have this Bluetooth startup delay.";

    public const string ShowTipsToggle = "Show Bluetooth tips";

    public const string LearnMore = "Learn more";

    // Fast Bluetooth Mode (#840). The Mac's words, except where the Mac's are untrue on Windows.
    public const string FastMode = "Fast Bluetooth Mode";

    public const string FastModeHold = "EnviousWispr keeps this headset's microphone open for up to 2 minutes after a dictation. Windows shows the microphone icon while it is open.";

    public const string FastModeTradeoff = "When you play something, normal sound comes back. The battery may drain faster.";

    public const string FastModeMedia = "Your choice for Media during dictation still applies.";

    public const string FastModeReady = "The Bluetooth connection is ready.";

    public const string FastModeWaiting = "The connection gets ready after each dictation, while nothing plays.";

    public const string FastModeNotConnected = "Not connected.";

    public static string FastModeNameNotConnected(string name) => $"{name} (not connected)";
}
