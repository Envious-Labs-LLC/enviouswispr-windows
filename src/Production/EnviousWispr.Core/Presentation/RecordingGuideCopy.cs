using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Presentation;

/// <summary>Live shortcut summary and mouse side button guidance for Settings &gt; Keybinds.</summary>
public static class RecordingGuideCopy
{
    public const string DefaultShortcutPrompt = "Click the shortcut to choose the keys you use.";

    public const string ConflictShortcutPrompt = "Click the shortcut to choose other keys.";

    public const string MouseButtonTipLabel = "Using a mouse side button?";

    public const string MouseButtonTipBody =
        "Click a recording shortcut, then press a side button of the mouse. If nothing happens, your mouse software may be using the button: set it there to a key such as F13 and choose that key here.";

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
