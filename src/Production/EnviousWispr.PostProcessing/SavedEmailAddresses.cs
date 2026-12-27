using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing.Learning;

namespace EnviousWispr.PostProcessing;

/// <summary>
/// The email addresses the user saved in their Dictionary, as in the macOS app (`SavedEmailAddress`). A saved address
/// is proof that "name at host" is an address, and it wins over a spelling with the same letters. Ref: #734.
/// </summary>
public static class SavedEmailAddresses
{
    public static IReadOnlySet<string> None { get; } = FrozenSet<string>.Empty;

    // A longer form comes before the one inside it; "at the rate" is how the sign is said in Indian English.
    private static readonly string[] Separators = ["@", " at the rate of ", " at the rate ", " at "];

    /// <summary>The user's own words that are exactly one address, lower case. Pack words never count.</summary>
    public static IReadOnlySet<string> FromWords(IEnumerable<CustomWordEntry> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        return words.Where(static word => word.Origin == CustomWordOrigin.User)
            .Select(static word => Parse(word.Replacement))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The address in a text that is exactly one, written with "@" or a spoken "at"; otherwise null.</summary>
    public static string? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // ASCII first: lower-casing turns some other letters into ASCII ones.
        if (!text.All(char.IsAscii))
        {
            return null;
        }

        var lowered = text.ToLowerInvariant();
        var separator = Array.Find(Separators, candidate => lowered.Contains(candidate, StringComparison.Ordinal));
        if (separator is null || lowered.Split(separator) is not [var mailbox, var host])
        {
            return null;
        }

        static bool IsMadeOf(string part, string marks) =>
            part.Length > 0 && part.All(c => char.IsLetterOrDigit(c) || marks.Contains(c, StringComparison.Ordinal));
        var labels = host.Split('.');
        return IsMadeOf(mailbox, "._-+") && labels.Length > 1 && labels.All(label => IsMadeOf(label, "-"))
            ? mailbox + "@" + host
            : null;
    }

    /// <summary>
    /// Whether a hand fix put one address right by its marks alone: <paramref name="replacement"/> is one address
    /// written with "@", ending as a web address does ("logo@2x.png" is a file), with the letters and digits of
    /// <paramref name="original"/> in the same order, and more than the capitals changed. A "@" that was already
    /// there stays where it was: moved, it names somebody else. Ref: #748.
    /// </summary>
    internal static bool IsMarkRepair(string original, string replacement) =>
        !replacement.Any(char.IsWhiteSpace) && replacement.Contains('@') && Parse(replacement) is { } address &&
        !replacement.Contains("..", StringComparison.Ordinal) && !replacement.Contains(".@", StringComparison.Ordinal) &&
        InverseTextNormalizer.IsWebEnding(address[(address.LastIndexOf('.') + 1)..]) &&
        !string.Equals(original, replacement, StringComparison.OrdinalIgnoreCase) &&
        EditAlignment.LettersAndDigitsFolded(original) == EditAlignment.LettersAndDigitsFolded(replacement) &&
        (!original.Contains('@') || EditAlignment.LettersAndDigitsFolded(original[..original.IndexOf('@')]) ==
            EditAlignment.LettersAndDigitsFolded(replacement[..replacement.IndexOf('@')]));

    /// <summary>
    /// Whether <paramref name="spelling"/> is the address <paramref name="canonical"/> with its sign lost, in a form
    /// the address pass reads. That pass owns such a form, because it can tell a website from an address; the
    /// learned-word check must not swap it. Ref: #748.
    /// </summary>
    internal static bool IsReadByAddressPass(string spelling, string canonical) =>
        !spelling.Contains('@') && canonical.Contains('@') && Parse(canonical) is { } address &&
        EditAlignment.LettersAndDigitsFolded(spelling) == EditAlignment.LettersAndDigitsFolded(address) &&
        InverseTextNormalizer.CanReadLostSign(spelling, address);

    /// <summary>
    /// Whether a learned <paramref name="spelling"/> of <paramref name="address"/> has no "@". It reads as a website
    /// or as plain words, so no plain swap writes it: only the address pass or the learned-word check may. Ref: #748.
    /// </summary>
    internal static bool IsNeverSwappedPlainly(string spelling, string address) =>
        !spelling.Contains('@') && (IsMarkRepair(spelling, address) || IsReadByAddressPass(spelling, address));

    /// <summary>
    /// Whether these characters are a whole address and not part of a longer one: "johnsmith@example.com" inside
    /// "big.johnsmith@example.com" or "johnsmith@example.com.au" is somebody else's. Ref: #748.
    /// </summary>
    internal static bool StandsAlone(string text, int start, int length)
    {
        var end = start + length;
        return (start == 0 || !(char.IsLetterOrDigit(text[start - 1]) || "._-+%@".Contains(text[start - 1]))) &&
            (end == text.Length || !(char.IsLetterOrDigit(text[end]) || "_-@".Contains(text[end]) ||
                (text[end] == '.' && end + 1 < text.Length && char.IsLetterOrDigit(text[end + 1]))));
    }

    /// <summary>
    /// The one saved address at <paramref name="host"/> with the same letters as <paramref name="mailbox"/> in the
    /// same order, written apart ("john.smith" for "johnsmith") or without accents. Any other saved mailbox can be a
    /// different person.
    /// </summary>
    internal static string? SameLetters(IReadOnlySet<string> saved, string mailbox, string host)
    {
        if (saved.Count == 0)
        {
            return null;
        }

        static string Letters(string text) => string.Concat(text.Normalize(NormalizationForm.FormD).Where(static c =>
            c is not ('.' or '_' or '-') && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
        var wanted = Letters(mailbox);
        var suffix = "@" + host;
        var fitting = saved.Where(address => address.EndsWith(suffix, StringComparison.Ordinal) &&
            Letters(address[..^suffix.Length]) == wanted).Take(2).ToArray();
        return fitting.Length == 1 ? fitting[0] : null;
    }
}
