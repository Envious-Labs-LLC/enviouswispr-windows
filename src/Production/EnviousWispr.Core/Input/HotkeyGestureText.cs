using System.Text.RegularExpressions;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Input;

/// <summary>A saved shortcut as a person reads it: "RightCtrl" is the key Right Ctrl.</summary>
public static partial class HotkeyGestureText
{
    /// <summary>The keys to press together, in order; none for an empty shortcut.</summary>
    public static IReadOnlyList<string> Keys(string? gesture) =>
        [.. (gesture ?? string.Empty)
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(key => Name(key) ?? WordStart().Replace(key, " "))];

    /// <summary>
    /// A saved shortcut inside a sentence. In English the keys keep their saved names and a mouse button reads as
    /// words; in another language every key has the name printed on that keyboard.
    /// </summary>
    public static string Readable(string? gesture) =>
        string.Join('+', (gesture ?? string.Empty).Split('+').Select(InSentence));

    /// <summary>The same keys as one phrase.</summary>
    public static string Spoken(string? gesture) => string.Join('+', Keys(gesture));

    /// <summary>
    /// The name of one saved key, as printed on the person's keyboard; none for letters, digits and function keys,
    /// which read the same everywhere. A key the app can save and that is missing here fails a test.
    /// </summary>
    public static string? Name(string saved) => saved switch
    {
        "Ctrl" => Loc.T("Ctrl", "key"),
        "Alt" => Loc.T("Alt", "key"),
        "Shift" => Loc.T("Shift", "key"),
        "Win" => Loc.T("Win", "key"),
        "LeftCtrl" => Loc.T("Left Ctrl", "key"),
        "RightCtrl" => Loc.T("Right Ctrl", "key"),
        "LeftAlt" => Loc.T("Left Alt", "key"),
        "RightAlt" => Loc.T("Right Alt", "key"),
        "LeftShift" => Loc.T("Left Shift", "key"),
        "RightShift" => Loc.T("Right Shift", "key"),
        "LeftWin" => Loc.T("Left Win", "key"),
        "RightWin" => Loc.T("Right Win", "key"),
        "Space" => Loc.T("Space", "key"),
        "Insert" => Loc.T("Insert", "key"),
        "Delete" => Loc.T("Delete", "key"),
        "Home" => Loc.T("Home", "key"),
        "End" => Loc.T("End", "key"),
        "PageUp" => Loc.T("Page Up", "key"),
        "PageDown" => Loc.T("Page Down", "key"),
        "Pause" => Loc.T("Pause", "key"),
        "ScrollLock" => Loc.T("Scroll Lock", "key"),
        "Escape" => Loc.T("Escape", "key"),
        "MouseBack" => Loc.T("Mouse Back", "key"),
        "MouseForward" => Loc.T("Mouse Forward", "key"),
        _ => null,
    };

    private static string InSentence(string saved) =>
        Loc.Language != LocCatalog.English.Language ? Name(saved) ?? saved
        : HotkeyGestureParser.IsMouseButton(saved) ? Name(saved)!
        : saved;

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WordStart();
}
