using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Presentation;

/// <summary>Live shortcut summary and mouse-button remapping guidance for Settings &gt; Keybinds.</summary>
public static class RecordingGuideCopy
{
    public const string DefaultShortcutPrompt = "Click Change to choose the keys you use.";

    public const string ConflictShortcutPrompt = "Click Change to resolve the shortcut conflict.";

    public const string MouseButtonTipLabel = "Using a mouse side button?";

    public const string MouseButtonTipBody =
        "Most side buttons need to be remapped in Logitech Options+, Razer Synapse, or Mouse and Keyboard Center to F13 through F20 or an unused key combo first, then bound with Change. Toggle mode suits a mouse button well.";

    public static string DescribeRecordingShortcut(DictationRecordingMode mode, string? gesture)
    {
        var trimmed = gesture?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return DefaultShortcutPrompt;
        }

        return mode == DictationRecordingMode.Toggle
            ? $"Press {trimmed} to start recording. Press again to stop."
            : $"Hold {trimmed} to record. Release to stop.";
    }
}
