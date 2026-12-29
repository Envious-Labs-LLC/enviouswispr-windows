using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Presentation;

/// <summary>Live shortcut summary and mouse-button remapping guidance for Settings &gt; Keybinds.</summary>
public static class RecordingGuideCopy
{
    public const string DefaultShortcutPrompt = "Click the shortcut to choose the keys you use.";

    public const string ConflictShortcutPrompt = "Click the shortcut to choose other keys.";

    public const string MouseButtonTipLabel = "Using a mouse side button?";

    public const string MouseButtonTipBody =
        "Most side buttons need to be remapped in Logitech Options+, Razer Synapse, or Mouse and Keyboard Center to F13 through F20 or an unused key combo first, then set as the shortcut here. Toggle mode suits a mouse button well.";

    public static string DescribeRecordingShortcut(DictationRecordingMode mode, string? gesture)
    {
        var trimmed = gesture?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return DefaultShortcutPrompt;
        }

        return mode == DictationRecordingMode.Toggle
            ? $"Press {HotkeyGestureText.Spoken(trimmed)} to start recording. Press again to stop."
            : $"Hold {HotkeyGestureText.Spoken(trimmed)} to record. Release to stop.";
    }
}
