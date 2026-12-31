using EnviousWispr.Core.Input;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Presentation;

/// <summary>Live shortcut summary and mouse side button guidance for Settings &gt; Keybinds.</summary>
public static class RecordingGuideCopy
{
    public static string DefaultShortcutPrompt => Loc.T("Click the shortcut to choose the keys you use.");

    public static string ConflictShortcutPrompt => Loc.T("Click the shortcut to choose other keys.");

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
            ? Loc.Format("Press {0} to start recording. Press again to stop.", HotkeyGestureText.Spoken(trimmed))
            : Loc.Format("Hold {0} to record. Release to stop.", HotkeyGestureText.Spoken(trimmed));
    }
}
