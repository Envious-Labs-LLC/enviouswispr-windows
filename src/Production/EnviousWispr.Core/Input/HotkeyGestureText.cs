using System.Text.RegularExpressions;

namespace EnviousWispr.Core.Input;

/// <summary>A saved shortcut as a person reads it: "RightCtrl" is the key Right Ctrl.</summary>
public static partial class HotkeyGestureText
{
    /// <summary>The keys to press together, in order; none for an empty shortcut.</summary>
    public static IReadOnlyList<string> Keys(string? gesture) =>
        [.. (gesture ?? string.Empty)
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(key => WordStart().Replace(key, " "))];

    /// <summary>A saved shortcut inside a sentence: keys keep their saved names, a mouse button reads as words.</summary>
    public static string Readable(string? gesture) =>
        (gesture ?? string.Empty)
            .Replace("MouseBack", "Mouse Back", StringComparison.Ordinal)
            .Replace("MouseForward", "Mouse Forward", StringComparison.Ordinal);

    /// <summary>The same keys as one phrase.</summary>
    public static string Spoken(string? gesture) => string.Join('+', Keys(gesture));

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WordStart();
}
