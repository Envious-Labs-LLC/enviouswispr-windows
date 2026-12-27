using System.Text.RegularExpressions;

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
    private static readonly Dictionary<string, string> NoLanguageSigns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["arroba"] = "punto|ponto", ["arobase"] = "point", ["chiocciola"] = "punto",
        ["apenstaartje"] = "punt", ["apestaartje"] = "punt", ["at"] = "punkt",
    };

    // Under an English label: no "at", which is English, and no "point".
    private static readonly Dictionary<string, string> HeardEnglishSigns = NoLanguageSigns
        .Where(static pair => pair.Key is not ("at" or "arobase"))
        .ToDictionary(StringComparer.OrdinalIgnoreCase);

    // The plain look first: nearly every take holds none of these.
    private static readonly string[] ForeignSignNeedles =
        ["arroba", "arobase", "chiocciola", "apenstaartje", "apestaartje", "punkt"];

    private const string ForeignSign = @"\b(?:arroba|arobase|chiocciola|apenstaartje|apestaartje|at)\b";
    private const string WrittenAddress = @"[\p{L}\p{M}\p{N}_.+'’-]+@[\p{L}\p{M}\p{N}.-]*[\p{L}\p{M}\p{N}]";
    private const char HeldAddress = '\uE100';
    private const char SetAside = '\uE200';

    // The end mark of the English placeholders: its punctuation rules take what ends with it for a word, so
    // "geral@padaria.pt. question mark" still ends in one "?".
    private const char PlaceholderEnd = '\uE001';

    // "Mi correo: carmen arroba telefonica.net.": the website has its dot and ends the take.
    private const string WrittenForeignHost =
        @"(?<name>[\p{L}\p{M}\p{N}_-]+)\s+(?<sign>arroba|arobase|chiocciola|apenstaartje|apestaartje)\s+" +
        @"[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+[.!?]?\s*$";

    // The dot said in the website ("arroba colegio-sol punto es") or in the name ("elena punto vega arroba"). A
    // sign never takes the dot word of what follows it: not past another sign, nor past "gmail.com." and its stop.
    private static bool SaysItsDot(string text, Match sign, Dictionary<string, string> signs)
    {
        const string word = @"[^\s,;:!?]+";
        const string hostWord = @"(?!(?:arroba|arobase|chiocciola|apenstaartje|apestaartje|at)\s)" +
            @"(?!\S*\.\p{L}+[.!?]\s)" + word;
        return signs.TryGetValue(sign.Value, out var dot) &&
            (Compiled($@"\G\p{{L}}+\s+(?:{hostWord}\s+){{1,4}}?(?:{dot})\s+\p{{L}}{{2,}}", ignoreCase: true)
                .IsMatch(text, sign.Index) ||
             Compiled($@"\b(?:{dot})\s+{word}\s+$", ignoreCase: true).IsMatch(Before(text, sign.Index)));
    }

    // "Type arroba gmail.com" is English: the name before a website already written is not an English word, except
    // one a mailbox is often called ("info", "contact").
    private static bool NamesAWrittenHost(string text, int sign)
    {
        var name = Compiled(@"[\p{L}\p{M}\p{N}_-]+(?=\s+$)", ignoreCase: false).Match(Before(text, sign)).Value;
        return name.Length > 0 &&
            (MailboxNames.Contains(name) ||
             (OrdinaryEnglishWords.Shared.Value is { } words && !OrdinaryEnglishWords.Contains(words, name)));
    }

    // The few words before a sign, never the whole of a long take.
    private static string Before(string text, int index) => text[Math.Max(0, index - 80)..index];

    // The take is such an address and at most two words before it.
    private static bool IsBarelyMoreThanAWrittenAddress(string text)
    {
        var written = Compiled(WrittenForeignHost, ignoreCase: true).Match(text);
        return written.Success &&
            Compiled(@"[\p{L}\p{M}\p{N}_-]+", ignoreCase: false).Count(text.AsSpan(0, written.Index)) <= 2 &&
            NamesAWrittenHost(text, written.Groups["sign"].Index);
    }

    /// <summary>
    /// The text with the addresses of <paramref name="reading"/> written, each held in <paramref name="held"/> and
    /// stood in for by an opaque mark, so that no English rule reads inside it.
    /// </summary>
    internal static string HoldForeignAddresses(
        string text, ForeignAddressReading reading, IReadOnlySet<string> saved, List<string> held)
    {
        if (reading == ForeignAddressReading.Off || !ContainsAnyIgnoreCase(text, ForeignSignNeedles))
        {
            return text;
        }

        var noLanguage = reading == ForeignAddressReading.NoLanguage;
        var signs = noLanguage ? NoLanguageSigns : HeardEnglishSigns;
        var said = Compiled(ForeignSign, ignoreCase: true).Matches(text)
            .Where(sign => SaysItsDot(text, sign, signs))
            .Select(static sign => sign.Index)
            .ToHashSet();
        if (said.Count == 0 && !(noLanguage && IsBarelyMoreThanAWrittenAddress(text)))
        {
            return text;
        }

        // Each sign is judged on its own, so one address does not open the rest of the take to the sign rules. An
        // address the engine wrote itself stays out of them too, and goes to the English rules as before.
        var aside = new List<string>();
        var judged = Replace(text, WrittenAddress + "|" + ForeignSign, match =>
        {
            var isSign = !match.Value.Contains('@', StringComparison.Ordinal);
            if (isSign && (said.Contains(match.Index) || (noLanguage &&
                !match.Value.Equals("at", StringComparison.OrdinalIgnoreCase) && NamesAWrittenHost(text, match.Index))))
            {
                return match.Value;
            }

            if (!aside.Contains(match.Value))
            {
                aside.Add(match.Value);
            }

            return ((char)(SetAside + aside.IndexOf(match.Value))).ToString();
        });

        var read = Replace(NeutralAtWordAddresses(judged, german: false, saved), WrittenAddress, match =>
        {
            held.Add(match.Value);
            return HeldMark(held.Count - 1);
        });

        for (var index = 0; index < aside.Count; index++)
        {
            read = read.Replace(((char)(SetAside + index)).ToString(), aside[index], StringComparison.Ordinal);
        }

        // Nothing written: the take goes on exactly as it came.
        return held.Count == 0 ? text : read;
    }

    internal static string RestoreForeignAddresses(string text, List<string> held)
    {
        for (var index = 0; index < held.Count; index++)
        {
            text = text.Replace(HeldMark(index), held[index], StringComparison.Ordinal);
        }

        return text;
    }

    private static string HeldMark(int index) => $"{(char)(HeldAddress + index)}{PlaceholderEnd}";
}
