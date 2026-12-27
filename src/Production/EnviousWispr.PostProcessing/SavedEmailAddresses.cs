using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using EnviousWispr.Core.Settings;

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
