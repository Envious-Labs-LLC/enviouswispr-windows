using WeCantSpell.Hunspell;

namespace EnviousWispr.PostProcessing;

/// <summary>
/// Asks the bundled word lists what a spoken word is. English is always asked; the dictation's own language too,
/// when a list for it is bundled. A word that is ordinary is not rewritten into a name on a guess. Ref: #655.
/// </summary>
internal static class OrdinaryWords
{
    /// <summary>Whether every word is written in lower case in a word list: "open air", not "Stephen".</summary>
    /// <param name="wait">False while a dictation waits: a first load can take seconds (Finnish: ten).</param>
    public static bool AllOrdinary(IReadOnlyCollection<string> words, string? languageCode, bool wait = true) =>
        All(words, languageCode, namesToo: false, wait);

    /// <summary>As <see cref="AllOrdinary(IReadOnlyCollection{string}, string?, bool)"/>, with a listed name counting too.</summary>
    public static bool AllListed(IReadOnlyCollection<string> words, string? languageCode, bool wait = true) =>
        All(words, languageCode, namesToo: true, wait);

    public static bool AllOrdinary(string phrase, string? languageCode, bool wait = true) =>
        AllOrdinary(phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries), languageCode, wait);

    private static bool All(IReadOnlyCollection<string> words, string? languageCode, bool namesToo, bool wait)
    {
        if (words.Count == 0)
        {
            return false;
        }

        // Without a list that should be there, nothing can be told apart: every word counts as ordinary and stays.
        // English is loaded at start-up.
        if (List("en", wait: true) is not { } english)
        {
            return true;
        }

        var code = SeamCasingPolicies.NormalizeBaseCode(languageCode);
        WordList? own = null;
        if (code is not (null or "en") && SeamCasingPolicies.PolicyFor(code) is not null &&
            (own = List(code, wait)) is null)
        {
            return true;
        }

        return words.All(word =>
            Listed(english, "en", word, namesToo) || (own is not null && Listed(own, code!, word, namesToo)));
    }

    // Lower-cased by the list's own language: Turkish "KIRIK" is "kırık", not "kirik".
    private static bool Listed(WordList list, string listCode, string token, bool namesToo)
    {
        var word = token.Trim('.', ',', '!', '?', ';', ':', '"');

        // A letter on its own is a spelled letter ("G B T"), except the two that are English words.
        if (word.Length < 2)
        {
            return word is "a" or "A" or "i" or "I";
        }

        var lower = SeamCasingPolicies.ToLowerLocale(word, listCode);
        return list.Check(lower) ||
            (namesToo && (list.Check(word) ||
                          list.Check(char.ToUpper(lower[0], SeamCasingPolicies.CasingCulture(listCode)) + lower[1..])));
    }

    private static WordList? List(string baseCode, bool wait)
    {
        var runtime = SeamCasingOracleRuntime.Shared;
        if (wait)
        {
            runtime.WarmLanguage(baseCode);
        }
        else
        {
            runtime.BeginBackgroundWarmup(baseCode);
        }

        return runtime.LoadedDictionary(baseCode);
    }
}
