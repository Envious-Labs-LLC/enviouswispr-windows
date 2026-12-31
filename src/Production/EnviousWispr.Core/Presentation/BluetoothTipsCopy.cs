using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Presentation;

/// <summary>
/// Shared user copy for the Bluetooth microphone cold-start card and the Settings &gt; Microphone guide.
/// </summary>
public static class BluetoothTipsCopy
{
    public static string TipTiming => Loc.T("After your mic has been idle, wait 1 to 2 seconds before speaking.");

    public static string TipReadiness => Loc.T("Microphone readiness keeps follow-up dictations ready for up to 30 seconds (on by default).");

    public static string TipHeadphones => Loc.T("Built-in or wired mics usually avoid this startup delay.");

    public static string SettingsHeader => Loc.T("Using a Bluetooth microphone?");

    public static string SettingsSubtitle => Loc.T("Cold-start tips and preferred mic order.");

    public static string SettingsIntro => Loc.T("Bluetooth mics may take 1 to 2 seconds to wake after being idle. Keeping your mic ready reduces the delay.");

    public static string MicOrder => Loc.T("Preferred mic order: Built-in or wired > USB > Bluetooth");

    public static string SettingsPostscript => Loc.T("Built-in, wired, and USB mics do not have this Bluetooth startup delay.");

    public static string ShowTipsToggle => Loc.T("Show Bluetooth tips");

    public static string LearnMore => Loc.T("Learn more");

    // Fast Bluetooth Mode (#840). The Mac's words, except where the Mac's are untrue on Windows.
    public static string FastMode => Loc.T("Fast Bluetooth Mode");

    public static string FastModeHold => Loc.T("EnviousWispr keeps this headset's microphone open for up to 2 minutes after a dictation. Windows shows the microphone icon while it is open.");

    public static string FastModeTradeoff => Loc.T("When you play something, normal sound comes back. The battery may drain faster.");

    public static string FastModeMedia => Loc.T("Your choice for Media during dictation still applies.");

    public static string FastModeReady => Loc.T("The Bluetooth connection is ready.");

    public static string FastModeWaiting => Loc.T("The connection gets ready after each dictation, while nothing plays.");

    public static string FastModeNotConnected => Loc.T("Not connected.");

    public static string FastModeNameNotConnected(string name) => Loc.Format("{0} (not connected)", name);
}
