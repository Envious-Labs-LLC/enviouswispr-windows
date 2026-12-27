namespace EnviousWispr.PostProcessing;

/// <summary>Whether a take on the English route may still hold an address said with another language's sign.</summary>
public enum ForeignAddressReading
{
    Off,

    /// <summary>The language is automatic and none was found: an address is mostly a name and a host.</summary>
    NoLanguage,

    /// <summary>The engine labelled the take English: only a sign with a dot word that English does not have.</summary>
    HeardEnglish,
}

/// <summary>
/// "bewerbung at nordwerk punkt com" on automatic: too little of a language for any to be found, so the take gets
/// the English rules, which do not read the sign. The address rules of the other routes read it, and nothing else of
/// any language runs. A wrong "@" is worse than a missing one, so the dot must be said with the sign's own dot word,
/// or the website already has its dot and the whole take is little more than the address. Ref: #782.
/// </summary>
public static partial class InverseTextNormalizer
{
    // A sign that is not English and the dot word said with it. "at" is English, so only "punkt" makes it German.
    private static readonly (string Sign, string Dot)[] ForeignSignPairs =
    [
        ("arroba", "punto|ponto"), ("arobase", "point"), ("chiocciola", "punto"),
        ("apenstaartje", "punt"), ("apestaartje", "punt"), ("at", "punkt"),
    ];

    // Under an English label: no "at", which is English, and no "point".
    private static readonly string[] HeardEnglishSigns = ["arroba", "chiocciola", "apenstaartje", "apestaartje"];

    // The plain look first: nearly every take holds none of these.
    private static readonly string[] ForeignSignNeedles =
        ["arroba", "arobase", "chiocciola", "apenstaartje", "apestaartje", "punkt"];

    private const char HeldAddress = '\uE100';

    // The dot said in the website ("arroba colegio-sol punto es") or in the name ("elena punto vega arroba").
    private static string SpokenForeignDot(IEnumerable<(string Sign, string Dot)> pairs)
    {
        const string word = @"[^\s,;:!?]+";
        return @"\b(?:" + string.Join('|', pairs.Select(pair =>
            $@"{pair.Sign}\s+(?:{word}\s+){{1,4}}?(?:{pair.Dot})\s+\p{{L}}{{2,}}|" +
            $@"(?:{pair.Dot})\s+{word}\s+{pair.Sign}\b")) + ")";
    }

    private static readonly string NoLanguageSpokenDot = SpokenForeignDot(ForeignSignPairs);

    private static readonly string HeardEnglishSpokenDot =
        SpokenForeignDot(ForeignSignPairs.Where(pair => HeardEnglishSigns.Contains(pair.Sign)));

    // "Mi correo: carmen arroba telefonica.net.": the website has its dot and ends the take.
    private const string WrittenForeignHost =
        @"(?<name>[\p{L}\p{M}\p{N}_-]+)\s+(?:arroba|arobase|chiocciola|apenstaartje|apestaartje)\s+" +
        @"[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+[.!?]?\s*$";

    private static bool HoldsForeignAddress(string text, ForeignAddressReading reading)
    {
        if (reading == ForeignAddressReading.Off || !ContainsAnyIgnoreCase(text, ForeignSignNeedles))
        {
            return false;
        }

        if (reading == ForeignAddressReading.HeardEnglish)
        {
            return Compiled(HeardEnglishSpokenDot, ignoreCase: true).IsMatch(text);
        }

        if (Compiled(NoLanguageSpokenDot, ignoreCase: true).IsMatch(text))
        {
            return true;
        }

        // "Type arroba gmail.com" is English: at most two words stand before the name, and it is not an English word.
        var written = Compiled(WrittenForeignHost, ignoreCase: true).Match(text);
        return written.Success &&
            Compiled(@"[\p{L}\p{M}\p{N}_-]+", ignoreCase: false).Count(text.AsSpan(0, written.Index)) <= 2 &&
            OrdinaryEnglishWords.Shared.Value is { } words &&
            !OrdinaryEnglishWords.Contains(words, written.Groups["name"].Value);
    }

    /// <summary>
    /// The text with the addresses of <paramref name="reading"/> written, each held in <paramref name="held"/> and
    /// stood in for by one opaque character, so that no English rule reads inside it.
    /// </summary>
    internal static string HoldForeignAddresses(
        string text, ForeignAddressReading reading, IReadOnlySet<string> saved, List<string> held)
    {
        if (!HoldsForeignAddress(text, reading))
        {
            return text;
        }

        return Replace(
            NeutralAtWordAddresses(text, german: false, saved),
            @"[\p{L}\p{M}\p{N}_.+'’-]+@[\p{L}\p{M}\p{N}.-]*[\p{L}\p{M}\p{N}]",
            match =>
            {
                // One the engine wrote itself is left to the English rules, as before.
                if (text.Contains(match.Value, StringComparison.Ordinal))
                {
                    return match.Value;
                }

                held.Add(match.Value);
                return ((char)(HeldAddress + held.Count - 1)).ToString();
            });
    }

    internal static string RestoreForeignAddresses(string text, List<string> held)
    {
        for (var index = 0; index < held.Count; index++)
        {
            text = text.Replace(((char)(HeldAddress + index)).ToString(), held[index], StringComparison.Ordinal);
        }

        return text;
    }
}
