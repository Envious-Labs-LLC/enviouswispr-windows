using System.Text.RegularExpressions;

namespace EnviousWispr.PostProcessing;

/// <summary>
/// "name at host.tld" on a take that is not English, where the website part already has its dot, as in the macOS app
/// (`joinedNeutralAddresses`). "at" is an everyday word in some of these languages (Danish "jeg tror at gmail.com er
/// nede"), so it joins only on the name's own shape or when the whole dictation is the address. A German take also
/// reads "ät", and joins after an address cue, and for a first name at a mail service. macOS also joins every German
/// word that is not ordinary English and every mailbox word, which turns "habe ich at lufthansa.com gebucht" and
/// "mehr Info at bundestag.de" into addresses.
/// Ref: #734.
/// </summary>
public static partial class InverseTextNormalizer
{
    private const string GermanFunctionWordList = """
        ist sind war nicht mehr mich dich uns euch mir dir ihn ihm sie er es wir ihr auf unter von
        vom zum zur im am hier da dort dann auch noch nur jetzt heute morgen gibt den dem des einen
        einem einer kein keine mein meine dein deine sein seine bin bist hat habe haben steht stehen
        läuft laufen liegt finde findest findet arbeite arbeitet arbeiten mal dazu
        """;

    private static readonly HashSet<string> GermanCommandWords = WordSet("""
        schreib schreibe schreiben tippe gib setz setze füge nimm nutze benutze lösche erst zuerst
        danach besuche besuch öffne lies schau kauf bestell e-mail email mail adresse website
        webseite seite konto zeichen symbol
        """);

    private const string GermanCuePattern =
        // "an" and "unter" also lead to a part of a website, so a verb of writing or reaching must stand before them.
        @"(?<![\p{L}\p{N}])(?:(?:(?:(?:zu|weiter)?(?:schreib|schick|send|leit)|mail|e-?mail|erreich|kontaktier|meld|wend)" +
        @"(?:e|st|t|en|et)?|antworte(?:st|t|n)?)(?![\p{L}-])(?:\s+[^\s.!?;:]+){0,4}?\s+(?:an|unter)" +
        @"|(?:(?:e-?mail|mail)(?:-?adresse)?|adresse)(?:\s+(?:ist|lautet))?)\s*[:(]?\s*\z";

    // What may stand before a whole name. Wider than the cue, because here it only refuses.
    private const string GermanNameLeadPattern =
        @"(?<![\p{L}\p{N}])(?:an|unter|(?:(?:e-?mail|mail)(?:-?adresse)?|adresse)(?:\s+(?:ist|lautet))?)\s*:?\s*\z";

    // Built on first use: the refused words of the other languages are fields of another file.
    private static HashSet<string>? neutralFunctionWords;
    private static HashSet<string>? germanFunctionWords;
    private static HashSet<string>? germanWordsBeforeName;
    private static string? joinedNeutralPattern;

    private static HashSet<string> NeutralFunctionWords => neutralFunctionWords ??= new HashSet<string>(
        NeutralNameRefusedWords.Concat(RussianNameRefusedWords).Concat(PortugueseNameRefusedWords).Concat(ItalianNameRefusedWords),
        StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> GermanFunctionWords =>
        germanFunctionWords ??= WordSet(GermanFunctionWordList, NeutralNameRefusedWords);

    private static HashSet<string> GermanWordsBeforeName => germanWordsBeforeName ??= new HashSet<string>(
        GermanCommandWords.Concat(GermanFunctionWords), StringComparer.OrdinalIgnoreCase);

    private static string JoinedNeutralPattern => joinedNeutralPattern ??=
        $@"(?<![\p{{L}}\p{{M}}\p{{N}}_.@+'’/-])(?<name>{ULabel}(?:(?:\.|\s+{NeutralAddressDotAlt}\s+){ULabel}){{0,5}})" +
        $@"\s+(?<atw>at|ät)\s+(?<host>(?:{ULabel}\.)+(?:{Alternation(JoinedAddressEndings)}))" +
        @"(?![\p{L}\p{M}\p{N}_@-]|\.[\p{L}\p{N}])";

    /// <param name="input">The text, on a route that is not English.</param>
    /// <param name="german">The take is on the German route.</param>
    /// <param name="words">The ordinary-word list. Without it every name counts as ordinary.</param>
    internal static string JoinedNeutralAddresses(
        string input, bool german, Lazy<HashSet<string>?> words, IReadOnlySet<string> saved)
    {
        // Most dictations name no website: a cheap search spares them the pattern below.
        if (!Compiled(@"\s(?:at|ät)\s+[\p{L}\p{M}\p{N}_-]+\.[\p{L}\p{N}]", ignoreCase: true).IsMatch(input))
        {
            return input;
        }

        return Compiled(JoinedNeutralPattern, ignoreCase: true).Replace(input, match =>
        {
            // "ät" is read as the sign only in German.
            if (!german && !match.Groups["atw"].Value.Equals("at", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            var host = match.Groups["host"].Value.ToLowerInvariant();
            if (RefusesNeutralHost(host, input, match.Index + match.Length))
            {
                return match.Value;
            }

            var name = Replace(match.Groups["name"].Value, $@"\s+{NeutralAddressDotAlt}\s+", _ => ".").ToLowerInvariant();
            var address = name + "@" + host;
            return JoinsSaved(saved, address, input, match.Index, match.Index + match.Length) ||
                JoinsNeutral(input, match, name, host, german, words) ? address : match.Value;
        });
    }

    // The user saved exactly this address, which is proof before every check but two: the host refusals, and a match
    // that is only part of what was said ("john dash rose at", "team-rose at", "12 rose at").
    private static bool JoinsSaved(IReadOnlySet<string> saved, string address, string text, int start, int end) =>
        saved.Count > 0 && saved.Contains(address.ToLowerInvariant()) && IsWholeAtBothEnds(text, start, end) &&
        !RefusesNeutralHost(address[(address.IndexOf('@', StringComparison.Ordinal) + 1)..].ToLowerInvariant(), text, end) &&
        !StartsAfterSpokenDot(text, start) && !StartsAfterSpokenDash(text, start) &&
        !(WordBeforeStart(text, start) is { IsAfterPunctuation: false } before && IsPartOfAMailbox(before.Text.ToLowerInvariant()));

    // A number or a spoken sign before the name is the start of the mailbox.
    private static bool IsPartOfAMailbox(string previous) =>
        SymbolWords.Contains(previous) || NumberWordsBeforeName.Contains(previous) ||
        (previous.Length > 0 && previous.All(char.IsDigit));

    private static bool IsWholeAtBothEnds(string text, int start, int end) =>
        (start == 0 || !(char.IsLetterOrDigit(text[start - 1]) || "_.@+-'’".Contains(text[start - 1], StringComparison.Ordinal))) &&
        (end >= text.Length || !(char.IsLetterOrDigit(text[end]) || text[end] is '_' or '@' or '-'));

    // The host refusals of an address on these routes: the English ones, and a slash or a further dot word of any
    // language after it.
    private static bool RefusesNeutralHost(string host, string text, int end) =>
        host.Contains('_') || RefusesAroundHost(host, text, end);

    private static bool RefusesAroundHost(string written, string text, int end) =>
        RefusesJoinedHost(written, text.Substring(end, Math.Min(30, text.Length - end))) ||
        NeutralEmailFollowedBySlash(text, end) || HasFurtherSpokenLabel(text, end);

    private static bool JoinsNeutral(
        string text, Match match, string name, string host, bool german, Lazy<HashSet<string>?> words)
    {
        if (IsHalfNeutralName(text, match, name, german) || IsFileOrVersionName(name))
        {
            return false;
        }

        var ordinary = words.Value is not { } list || OrdinaryEnglishWords.Contains(list, name);
        var before = WordBeforeStart(text, match.Index);
        if (german)
        {
            if (GermanFunctionWords.Contains(name) || GermanCommandWords.Contains(name))
            {
                return false;
            }

            if (GermanCueStands(text, match.Index) || (FirstNames.Contains(name) && PersonalMailHosts.Contains(host)))
            {
                return true;
            }
        }

        // The name's own shape says mailbox: a dot, an underscore, or letters then digits.
        if (name.Contains('.') || name.Contains('_') || Compiled(@"\A\p{L}+\d{1,4}\z", ignoreCase: false).IsMatch(name))
        {
            return true;
        }

        var end = match.Index + match.Length;
        var alone = before is null && !text.Substring(end, Math.Min(60, text.Length - end)).Any(char.IsLetterOrDigit);
        return alone && !NeutralFunctionWords.Contains(name) && JoinsAlone(name, host, ordinary);
    }

    // Whether a dictation that is only "name at host" is an address. An ordinary word needs a reason to be a mailbox.
    private static bool JoinsAlone(string name, string host, bool ordinary) =>
        !NotMailboxWords.Contains(name) && !WebVerbs.Contains(name) &&
        (!ordinary || MailboxNames.Contains(name) || SystemMailboxWords.Contains(name) ||
         DepartmentWords.Contains(name) || FirstNames.Contains(name) || PersonalMailHosts.Contains(host));

    // The name began before what was matched.
    private static bool IsHalfNeutralName(string text, Match match, string name, bool german)
    {
        if (name.Length == 1 || StartsAfterSpokenDot(text, match.Index) || StartsAfterSpokenDash(text, match.Index))
        {
            return true;
        }

        if (WordBeforeStart(text, match.Index) is not { } before)
        {
            return false;
        }

        var previous = before.Text.ToLowerInvariant().Trim(PreviousWordTrim.ToCharArray());

        // A dash or bracket standing alone is not a word of the name.
        if (!previous.Any(char.IsLetterOrDigit))
        {
            return false;
        }

        var functionWords = german ? GermanFunctionWords : NeutralFunctionWords;
        if (SymbolWords.Contains(previous) || previous.All(char.IsDigit) ||
            (previous.Length == 1 && !functionWords.Contains(previous)))
        {
            return true;
        }

        // Punctuation ends what was before the name. Only for the check below: an initial written with its period
        // is still part of the name. German takes read a full name too.
        if (".!?:;,\u2013\u2014".Contains(before.Text[^1], StringComparison.Ordinal) || !german)
        {
            return false;
        }

        return EndsGermanFullName(text, match) ||
            (!functionWords.Contains(previous) && previous != "lautet" && LeadsAName(text, before.Start));
    }

    // Two capitalised words before "at", in a row or around a surname's particles: a full name of which only the
    // last word was matched. A name with its dot is whole.
    private static bool EndsGermanFullName(string text, Match match)
    {
        var name = match.Groups["name"].Value;
        if (!char.IsUpper(name[0]) || name.Contains('.') || WordBeforeParticles(text, match.Index) is not { } previous)
        {
            return false;
        }

        return char.IsUpper(previous[0]) && char.IsLetter(previous[^1]) && !GermanWordsBeforeName.Contains(previous) &&
            !NeutralNameRefusedWords.Contains(previous) && !IsAddressWord(previous);
    }

    private static bool LeadsAName(string text, int end)
    {
        var lead = Math.Min(end, 40);
        return Compiled(GermanNameLeadPattern, ignoreCase: true).IsMatch(text.AsSpan(end - lead, lead));
    }

    private static bool GermanCueStands(string text, int end)
    {
        var lead = Math.Min(end, 60);
        return Compiled(GermanCuePattern, ignoreCase: true).IsMatch(text.AsSpan(end - lead, lead));
    }
}
