using System.Globalization;
using System.Text;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.PostProcessing;

/// <summary>The names a contacts file offers: the ones to add, and the ones left out as everyday words.</summary>
public sealed record ContactNameList(IReadOnlyList<string> Names, IReadOnlyList<string> Everyday);

/// <summary>
/// Turns raw given and family names into the words worth adding (macOS ContactNameShaper): each name is its
/// own word, at least two characters with a letter and no digit, and everyday words are left out. A name of
/// several words ("van der Berg") stays whole.
/// </summary>
/// <remarks>
/// A WIDER "EVERYDAY" THAN THE MAC'S, BECAUSE AN ADDED NAME CORRECTS ITS EXACT WORD WITH NO GUARD
/// (<see cref="CustomWordCorrector"/>): a contact called Young or Best would capitalise that word in every
/// dictation, and the Mac's short list misses them. The wider list also holds names such as John, which the
/// person can tick back in, so both lists are returned.
/// </remarks>
public static class ContactNameFilter
{
    private const int MinimumLength = 2;

    private const int MaximumLength = 64;

    // macOS ContactNameShaper.commonWordStoplist, verbatim.
    private static readonly HashSet<string> MacStoplist = new(
        ("will may mark bill drew rose grant chase chance hope grace faith joy art guy frank rich wade reed reid lance miles jack pat ray dean dale " +
         "summer autumn april june august dawn noel holly ivy lily daisy violet iris fern olive sage basil rosemary ginger jasmine poppy heather " +
         "willow hazel laurel myrtle berry cherry plum pearl ruby amber crystal jade opal coral gem robin jay wren dove lark drake fox wolf bear " +
         "hawk finch raven swift bird star sky rain storm river brook lake bay ocean sea stone wood woods cliff glen ford heath vale field fields " +
         "hill hills lane park parks meadow gray grey brown white black green king knight baker cook hunter fisher carter potter porter mason " +
         "marshall marshal sawyer archer chandler fletcher weaver tanner shepherd gardener page abbott bishop major sterling noble earl duke bell " +
         "honey candy sugar sunny sandy misty stormy rocky buddy sonny merry melody harmony bliss an the is it in on of to at as be by do go he " +
         "if me my no or so up us we").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>The names in <paramref name="contacts"/>, each once (ignoring case), sorted.</summary>
    /// <param name="languageCode">The language the person dictates in, whose everyday words are left out too.</param>
    public static ContactNameList Shape(IEnumerable<ContactName> contacts, string? languageCode)
    {
        ArgumentNullException.ThrowIfNull(contacts);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        var everyday = new List<string>();
        foreach (var contact in contacts)
        {
            foreach (var raw in new[] { contact.Given, contact.Family })
            {
                if (Clean(raw) is { } name && seen.Add(name))
                {
                    (IsEveryday(name, languageCode) ? everyday : names).Add(name);
                }
            }
        }

        names.Sort(StringComparer.CurrentCultureIgnoreCase);
        everyday.Sort(StringComparer.CurrentCultureIgnoreCase);
        return new ContactNameList(names, everyday);
    }

    private static bool IsEveryday(string name, string? languageCode) =>
        MacStoplist.Contains(name) ||
        OrdinaryWords.AllOrdinary(name.Split(' ', '-'), languageCode);

    /// <summary>The name as it would be saved, or null when it is not one.</summary>
    private static string? Clean(string raw)
    {
        // A card with no name fields can carry only an address as its display name.
        if (raw.Contains('@'))
        {
            return null;
        }

        // "Ann (work)" and "Smith, Jr." carry notes after the name.
        var cut = raw.AsSpan().IndexOfAny('(', ',');
        var text = (cut < 0 ? raw : raw[..cut]).Normalize(NormalizationForm.FormC);
        var built = new StringBuilder(text.Length);
        var letters = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsDigit(rune))
            {
                return null;
            }

            var category = Rune.GetUnicodeCategory(rune);
            var isMark = category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
            if (Rune.IsLetter(rune) || isMark || rune.Value is '-' or '\'' or '’' or '.')
            {
                letters |= Rune.IsLetter(rune);
                built.Append(rune.ToString());
            }
            else if (Rune.IsWhiteSpace(rune) && built.Length > 0 && built[^1] != ' ')
            {
                built.Append(' ');
            }
        }

        var name = built.ToString().Trim(' ', '-', '\'', '’', '.');
        return letters && name.Length is >= MinimumLength and <= MaximumLength ? name : null;
    }
}
