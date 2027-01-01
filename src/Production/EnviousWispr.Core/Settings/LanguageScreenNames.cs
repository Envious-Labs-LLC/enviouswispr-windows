using System.Globalization;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Settings;

/// <summary>What a spoken language is called on screen in the app's language (#834; macOS does the same).</summary>
/// <remarks>
/// FOR THE SCREEN ONLY. <see cref="LanguageEntry.EnglishName"/> and <see cref="LanguageEntry.DisplayName"/> stay what
/// they were: history search, stored data and the polish prompt read those, and the code is what is saved and sent.
/// In English every answer here is the text the app showed before.
/// </remarks>
public static class LanguageScreenNames
{
    /// <summary>The context of the rows in languagenames.json. The key is the entry's English name.</summary>
    public const string Context = "language name";

    private const CompareOptions Loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    /// <summary>A list row: the language's own name, with its name in the app's language where that differs.</summary>
    public static string InList(LanguageEntry entry) => InList(entry, Loc.Current);

    public static string InList(LanguageEntry entry, LocCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(catalog);
        if (IsEnglish(catalog))
        {
            return entry.DisplayName;
        }

        var name = Translated(entry, catalog);
        // An English spelling row is named by its translation alone: "English (UK) (Englisch (UK))" says it twice.
        return entry.Spelling is not null || string.Equals(entry.NativeName, name, StringComparison.OrdinalIgnoreCase)
            ? name
            : $"{entry.NativeName} ({name})";
    }

    /// <summary>The name inside a sentence. Spanish and French write it with a small first letter there.</summary>
    /// <param name="code">The language's code.</param>
    /// <param name="english">What the sentence shows in English.</param>
    public static string InSentence(string? code, string english) => InSentence(code, english, Loc.Current);

    public static string InSentence(string? code, string english, LocCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (IsEnglish(catalog) || !LanguageCatalog.TryGetEntry(code, out var entry))
        {
            return english;
        }

        var name = Translated(entry, catalog);
        return catalog.Language is "es" or "fr" && name.Length > 0
            ? char.ToLower(name[0], Culture(catalog)) + name[1..]
            : name;
    }

    /// <summary>The name of a saved choice, "Automatic detection" included.</summary>
    public static string ForChoice(string? storedCode, EnglishSpelling spelling = EnglishSpelling.American)
    {
        var code = LanguageCatalog.ResolveSelection(storedCode, spelling)?.Code;
        return code is not null && LanguageCatalog.TryGetEntry(code, out var entry)
            ? InList(entry)
            : Loc.T("Automatic detection");
    }

    /// <summary>
    /// Whether the name shown for a stored language holds these words, outside English. History's search asks, since
    /// the English names it searches are not what the card says.
    /// </summary>
    public static bool ShownNameContains(string? storedCode, string words) => ShownNameContains(storedCode, words, Loc.Current);

    public static bool ShownNameContains(string? storedCode, string words, LocCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(words);
        ArgumentNullException.ThrowIfNull(catalog);
        if (IsEnglish(catalog) || words.Length == 0 || string.IsNullOrWhiteSpace(storedCode))
        {
            return false;
        }

        var code = LanguageCatalog.ResolveSelection(storedCode, EnglishSpelling.American)?.Code;
        return code is not null && LanguageCatalog.TryGetEntry(code, out var entry)
            ? HistorySearch.Finds(InList(entry, catalog), words)
            : HistorySearch.Finds(catalog.T("Automatic detection"), words);
    }

    /// <summary>Whether any name <see cref="ShownNameContains(string?, string)"/> reads holds these words.</summary>
    public static bool AnyShownNameContains(string words)
    {
        ArgumentNullException.ThrowIfNull(words);
        var catalog = Loc.Current;
        return !IsEnglish(catalog) && words.Length > 0 &&
            (LanguageCatalog.PickerEntries.Any(entry => HistorySearch.Finds(InList(entry, catalog), words)) ||
             HistorySearch.Finds(catalog.T("Automatic detection"), words));
    }

    /// <summary>Entries in the order a reader of the app's language looks them up. English keeps the order given.</summary>
    public static IReadOnlyList<LanguageEntry> InScreenOrder(IReadOnlyList<LanguageEntry> entries) =>
        InScreenOrder(entries, Loc.Current);

    public static IReadOnlyList<LanguageEntry> InScreenOrder(IReadOnlyList<LanguageEntry> entries, LocCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(catalog);
        if (IsEnglish(catalog))
        {
            return entries;
        }

        var sorted = entries
            .OrderBy(entry => InList(entry, catalog), StringComparer.Create(Culture(catalog), ignoreCase: true))
            .ToList();
        // English (UK) stays right after English, as in the English list.
        if (sorted.Find(entry => entry.Code == LanguageCatalog.EnglishUkCode) is { } british)
        {
            sorted.Remove(british);
            var english = sorted.FindIndex(entry => entry.Code == "en");
            sorted.Insert(english < 0 ? sorted.Count : english + 1, british);
        }

        return sorted;
    }

    /// <summary>A search outside English: the shown, English and native names and the code, accents ignored.</summary>
    public static bool Matches(LanguageEntry entry, string query, LocCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(catalog);
        var compare = CultureInfo.InvariantCulture.CompareInfo;
        return new[] { InList(entry, catalog), entry.EnglishName, entry.NativeName, entry.Code }
            .Any(text => compare.IndexOf(text, query, Loose) >= 0);
    }

    /// <summary>Outside English, whether the query is part of the shown "Automatic detection" row, accents ignored.</summary>
    public static bool MatchesAutomatic(string query) => MatchesAutomatic(query, Loc.Current);

    public static bool MatchesAutomatic(string query, LocCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(catalog);
        return !IsEnglish(catalog) &&
               CultureInfo.InvariantCulture.CompareInfo.IndexOf(catalog.T("Automatic detection"), query, Loose) >= 0;
    }

    /// <summary>The query is the whole of one of the language's names, or its code.</summary>
    public static bool IsNamed(LanguageEntry entry, string typed, LocCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(catalog);
        if (IsEnglish(catalog))
        {
            return string.Equals(entry.Code, typed, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(entry.EnglishName, typed, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(entry.NativeName, typed, StringComparison.OrdinalIgnoreCase);
        }

        var compare = CultureInfo.InvariantCulture.CompareInfo;
        return new[] { Translated(entry, catalog), entry.EnglishName, entry.NativeName, entry.Code }
            .Any(text => compare.Compare(text, typed, Loose) == 0);
    }

    private static bool IsEnglish(LocCatalog catalog) => catalog.Language == LocCatalog.English.Language;

    private static string Translated(LanguageEntry entry, LocCatalog catalog) => catalog.T(entry.EnglishName, Context);

    private static CultureInfo Culture(LocCatalog catalog) => CultureInfo.GetCultureInfo(catalog.Language);
}
