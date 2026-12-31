namespace EnviousWispr.Core.Settings;

/// <summary>
/// Words imported from a contacts file (#843). The word's ID carries the mark, so the saved words are the one
/// record of what was imported: backup, restore and profile export carry it with no list of their own.
/// </summary>
/// <remarks>
/// AN IMPORTED NAME CORRECTS MORE CAREFULLY THAN A WORD THE PERSON TYPED, because hundreds arrive at once and
/// nobody chose their spellings against their own speech (CustomWordCorrector). EDITING ONE MAKES IT THE
/// PERSON'S OWN WORD: it gets a normal ID and the normal rules, and removing imported names leaves it.
/// </remarks>
public static class ContactWords
{
    public const string IdPrefix = "contact:";

    /// <summary>The most one import adds, as on Android.</summary>
    public const int MaximumNamesPerImport = 2000;

    public static bool IsContactEntryId(string? entryId) =>
        entryId is not null && entryId.StartsWith(IdPrefix, StringComparison.Ordinal);

    /// <summary>The word one imported name is saved as. The ID holds no part of the name, so it can be logged.</summary>
    public static CustomWordEntry Entry(string name) => new(
        aliases: [name],
        replacement: name,
        strictness: MatchStrictness.Default,
        category: WordCategory.Person,
        id: IdPrefix + Guid.NewGuid().ToString("D"));

    /// <summary>The ID a word keeps once the person has changed it: an imported name becomes their own word.</summary>
    public static string IdAfterEdit(string entryId) =>
        IsContactEntryId(entryId) ? Guid.NewGuid().ToString("D") : entryId;

    /// <summary>The imported names still in <paramref name="words"/>.</summary>
    public static IReadOnlyList<CustomWordEntry> In(IReadOnlyList<CustomWordEntry> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        return words.Where(word => IsContactEntryId(word.Id)).ToArray();
    }

    /// <summary>
    /// The names the Dictionary does not have yet, as written or as a way another word is heard, and that are
    /// not one of the app's own words.
    /// </summary>
    public static IReadOnlyList<string> Unlisted(IReadOnlyList<string> names, IReadOnlyList<CustomWordEntry> words)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(words);
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var word in words)
        {
            listed.Add(SingleSpaced(word.Replacement));
            listed.UnionWith(word.Aliases.Select(SingleSpaced));
        }

        return names
            .Where(name => !listed.Contains(SingleSpaced(name)) && BuiltinWords.FindByCanonical(name) is null)
            .ToArray();
    }

    // Correction reads "van  der Berg" and "van der Berg" as one spelling, so the check for one does too.
    private static string SingleSpaced(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>What an import of ticked names did.</summary>
/// <param name="Added">How many names are now in the Dictionary that were not.</param>
/// <param name="WouldNotFit">Nothing was added because the Dictionary would pass its limit.</param>
public sealed record ContactNamesAdded(int Added, bool WouldNotFit);
