using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EnviousWispr.PostProcessing;

/// <summary>
/// "John Smith at gmail.com" is johnsmith@gmail.com, as in the macOS app (`fullNameAddresses`). Runs before every
/// other address rule: those read one word before "at", so for a full name they write only the surname. What stays
/// as said is a phrase about a website or a work ("Watch Harry Potter at ..."). A full name left as said has its
/// surname shielded, so no later rule gives the address to the surname alone. Ref: #734.
/// </summary>
public static partial class InverseTextNormalizer
{
    // Endings read on a host that already has its dot: wider than the spoken email list, because the recogniser
    // committed to the dot.
    private static readonly HashSet<string> JoinedAddressEndings = WordSet("""
        com org net io co dev me ai app edu gov uk de fr es it pl nl br pt eu ch at be ca au us in nz za
        jp cn kr mx ar se no dk fi cz ru ua info biz tech studio xyz company online shop store site
        website agency email cloud design group team live life world pro blog news media space digital
        solutions software systems services global health finance law academy education school church
        foundation gov int cat eus gal il tr th vn ph id my sg hk tw ae sa eg gr ro hu bg hr si sk ee
        lv lt is ie lu li mt cy rs by kz ge am az cl pe uy ec ve cr pa tv fm gg vc so sh gl la to im
        """);

    // Mail services where people hold personal mailboxes, so a name before one is a mailbox far more often than not.
    private static readonly HashSet<string> PersonalMailHosts = WordSet("""
        gmail.com googlemail.com yahoo.com yahoo.co.uk ymail.com hotmail.com hotmail.co.uk
        outlook.com live.com msn.com icloud.com me.com mac.com aol.com proton.me
        protonmail.com pm.me fastmail.com hey.com gmx.com gmx.de gmx.net web.de t-online.de
        mail.com zoho.com comcast.net verizon.net btinternet.com orange.fr wanadoo.fr
        laposte.net sfr.fr libero.it uol.com.br bol.com.br terra.com.br wp.pl o2.pl onet.pl
        interia.pl mail.ru yandex.ru qq.com 163.com naver.com rediffmail.com
        """);

    // Endings made of two labels, so "name.co.uk" is as short a host as "name.com".
    private static readonly HashSet<string> TwoLabelEndings = WordSet(
        "co.uk org.uk ac.uk gov.uk com.au net.au org.au co.nz co.in com.br co.za com.mx com.ar " +
        "co.jp com.sg com.pl co.il com.tr co.kr com.cn com.hk com.tw");

    private static readonly HashSet<string> MailboxNames = WordSet("""
        hello info support help contact sales billing jobs careers press admin office team orders
        enquiries inquiries feedback
        """);

    // The first label of a host that makes the phrase prose.
    private static readonly HashSet<string> ProseHostWords = WordSet(
        "the a an this that these those my your our his her its their one two any every each some no another");

    private static readonly HashSet<string> WebVerbs = WordSet("""
        watch download buy get order shop stream find read play book browse check see try search view
        install purchase sell grab rent hear follow explore discover use learn configure deploy run
        build host open visit print scan
        """);

    // Words before a full name that make it a work or a subject, at a host that is not a mail service.
    private static readonly HashSet<string> FullNameRefusedBefore = WordSet(
        "by about starring featuring watched watching streamed streaming bought buying ordered reading", WebVerbs);

    // The same, where the first name is on no list ("free returns on Nike Jordans at ...").
    private static readonly HashSet<string> UnlistedNameRefusedBefore = WordSet("on in into");

    // First names that open a sentence as a verb ("Mark Priya at northwind.com as done").
    private static readonly HashSet<string> NameVerbs = WordSet("mark bill will may grant chase sue rob skip pat");

    // Function words that are also names once an address cue stands before them.
    private static readonly HashSet<string> NamesAfterCue = WordSet("will may mark bill april june august");

    // The last word of an address cue after which "will" and "may" are names.
    private static readonly HashSet<string> CueEnds = WordSet("is to at on");

    // Function words that are surnames when written with a capital ("David He", "Priya May").
    private static readonly HashSet<string> FunctionSurnames = WordSet("he may will do so no can must back");

    // The first word of a place.
    private static readonly HashSet<string> PlaceWords = WordSet("san santa saint sao são los las");

    private const string FullNameWord = @"\p{L}[\p{L}\p{M}]*(?:['’-]\p{L}[\p{L}\p{M}]*)*";

    // Built on first use: it reads the address words of another file, whose fields may not be set before this one's.
    private static string? fullNamePattern;

    private static string FullNamePattern => fullNamePattern ??= BuildFullNamePattern();

    private static string BuildFullNamePattern()
    {
        return $@"(?<![\p{{L}}\p{{M}}\p{{N}}_.@+'’/-])(?<first>{FullNameWord})(?:(?<=[^\p{{L}}\p{{M}}]\p{{L}})\.)?" +
            $@"\s+(?<last>{FullNameWord})\s+(?<atw>at(?:\s+the\s+rate(?:\s+of)?)?|{NeutralAddressAtAlt})" +
            $@"\s+(?<host>(?:{ULabel}(?:\.|\s+(?:{NeutralAddressDotAlt})\s+)){{1,6}}(?<tld>{NeutralDottedTldAlt}))" +
            @"(?![\p{L}\p{M}\p{N}_@-]|\.[\p{L}\p{N}])";
    }

    // An address cue right before the name ("my email is", "send it to").
    private const string AddressCuePattern =
        @"(?:\be-?mail(?:s|ed|ing)?(?: address| id)?(?: is| me| us| him| her| them| to)?(?: at| on)?" +
        @"|\b(?:my|the|your|his|her|our) mail is|\bmail id(?: is)?|\baddress is" +
        @"|\b(?:send|sent|forward|cc|bcc|copy)(?: (?:it|this|that|them|me|us|an e-?mail|a copy))?(?: to)?" +
        @"|\bwrite(?: me| us)? to|\b(?:reach|contact)(?: (?:me|us|him|her|them|out))?(?: at| on| to)" +
        @"|\be-?mail(?:-adresse)?(?: ist| lautet)" +
        @"|\b(?:e-?mail|reach|contact|write|message|reply|questions|line|note)(?: [\p{L}\p{N}_'’]+){1,4} at" +
        @"|\b(?:send|sent|forward|submit|submitted|e-?mail|e-?mailed|directed|questions|comments|copy|reply|replies|replied|write|wrote)" +
        @"(?: [\p{L}\p{N}_'’]+){0,5} to)\s*[:,-]?\s*\z";

    // Every cue holds one of these, so a window without one skips the slower pattern.
    private static readonly string[] AddressCueTriggers =
        "mail address send sent forward cc copy write wrote reach contact message repl question line note submit directed comment"
            .Split(' ');

    // How far back a cue is read. The longest spans eight words, and this keeps a long dictation linear.
    private const int AddressCueWindowWords = 12;

    private enum FullNameReading
    {
        // Not a first name and a surname: the other rules decide.
        NotAName,

        // A full name, and not an address that this rule can write.
        Refused,

        Address,
    }

    private readonly record struct WordBefore(
        string Text, int Start, bool OpensSentence, bool IsAfterPunctuation, bool EndsSentence);

    /// <param name="input">The text.</param>
    /// <param name="protectedSpans">Where a refused surname is shielded until the last address rule has run.</param>
    /// <param name="words">The ordinary-word list, read only when a full-name shape is found.</param>
    /// <param name="english">The take is on the English route, where a word that is not ordinary English may be a name
    /// too. On the others a name must be on the list, because German writes every noun with a capital.</param>
    /// <param name="german">The take is on the German route, so "ü" in a mailbox is "ue".</param>
    internal static string FullNameAddresses(
        string input, List<string> protectedSpans, Lazy<HashSet<string>?> words, IReadOnlySet<string> saved,
        bool english = true, bool german = false)
    {
        // Most dictations hold no at-word: a cheap search spares them the pattern below.
        if (!Compiled($@"\s(?:at|{NeutralAddressAtAlt})\s", ignoreCase: true).IsMatch(input))
        {
            return input;
        }

        var output = new StringBuilder();
        var copied = 0;
        foreach (Match match in Compiled(FullNamePattern, ignoreCase: true).Matches(input))
        {
            var last = match.Groups["last"];

            // Without the list no answer is safe, so the words stay as said.
            var (reading, address, start) = words.Value is { } list
                ? ReadFullName(input, match, list, saved, english, german)
                : (FullNameReading.Refused, string.Empty, match.Index);
            if (reading == FullNameReading.Refused)
            {
                output.Append(input, copied, last.Index - copied).Append(ProtectValue(last.Value, protectedSpans));
                copied = last.Index + last.Length;
            }
            else if (reading == FullNameReading.Address && start >= copied)
            {
                output.Append(input, copied, start - copied).Append(address);
                copied = match.Index + match.Length;
            }
        }

        return copied == 0 ? input : output.Append(input, copied, input.Length - copied).ToString();
    }

    private static (FullNameReading, string Address, int Start) ReadFullName(
        string text, Match match, HashSet<string> words, IReadOnlySet<string> saved, bool english, bool german)
    {
        var notAName = (FullNameReading.NotAName, string.Empty, match.Index);
        var refused = (FullNameReading.Refused, string.Empty, match.Index);
        var first = match.Groups["first"].Value;
        var last = match.Groups["last"].Value;
        var atWord = match.Groups["atw"].Value.ToLowerInvariant();
        bool IsOrdinary(string word) => OrdinaryEnglishWords.Contains(words, word);
        static bool IsListed(string word) => FirstNames.Contains(word);

        var isCapitalised = char.IsUpper(first[0]) && char.IsUpper(last[0]);

        // "John Q. Smith at", "Vincent van Gogh at": not read, and never the surname alone.
        if (IsInsideName(first) && char.IsUpper(last[0]) && GivenName(text, match.Index) is { } given &&
            (IsListed(given) || (english && !IsOrdinary(given))))
        {
            return refused;
        }

        var start = match.Index;
        var isCued = english && AddressCueStands(text, start);

        // "Cc Priya at": the first word is the end of the cue.
        bool FirstEndsCue() => english && !IsListed(first) && AddressCueStands(text, match.Groups["last"].Index);

        // A name right after an address cue that this rule cannot read ("my email: al taylor at"). The other
        // rules would write only its surname.
        var isNameLeftWhole = isCued && !MailboxNames.Contains(last) &&
            (IsListed(first) || !IsOrdinary(first) || NameParticles.Contains(first)) && !FirstEndsCue();
        if (first.Length < 2 || last.Length < 2 || NameParticles.Contains(last) || NameParticles.Contains(first) ||
            (FunctionWords.Contains(last) &&
             !(isCapitalised && IsListed(first) && FunctionSurnames.Contains(last) && !NameVerbs.Contains(first))) ||
            NotMailboxWords.Contains(last) || MailboxNames.Contains(last) || PlaceWords.Contains(first) ||
            first.Contains('\'') || first.Contains('’') || (!IsListed(first) && IsAllCapitals(first)))
        {
            return isNameLeftWhole ? refused : notAName;
        }

        var names = new List<string> { first, last };
        var previous = WordBeforeStart(text, start);
        if (isCapitalised)
        {
            // Not on the list. These languages write no noun with a capital, so a capital inside the sentence is a
            // name. German does, so there an address cue must stand before it.
            var isNameByCapital = !english && !IsRefusedLanguageWord(atWord, first) && !IsAddressWord(first) &&
                (AtWordsNeverNamingAWebsite.Contains(atWord)
                    ? previous is { EndsSentence: false }
                    : GermanCueStands(text, start));

            // After an address cue the two words are the mailbox, whatever they are ("email Customer Care at").
            if (!(IsListed(first) || isNameByCapital || (english && (isCued || !IsOrdinary(first)))) || FirstEndsCue())
            {
                return notAName;
            }

            var opensAfterPunctuation = previous?.IsAfterPunctuation ?? true;

            // "Venmo Priya at gmail.com": the first word of the sentence is no name here.
            if (english && !isCued && !IsListed(first) && IsListed(last) && opensAfterPunctuation)
            {
                return refused;
            }

            // "Mark Priya at northwind.com as done": the first word is a verb here.
            if (english && !isCued && opensAfterPunctuation && IsListed(last) &&
                !last.Equals("smith", StringComparison.OrdinalIgnoreCase) && NameVerbs.Contains(first) &&
                (previous is not null || !NothingFollows(text, match)))
            {
                return refused;
            }

            // Whether the word before is more of the name. "the CEO John Smith" and "Will John Smith" are not.
            bool IsMoreOfTheName(WordBefore? before) =>
                before is { IsAfterPunctuation: false } word && char.IsUpper(word.Text[0]) && !IsAllCapitals(word.Text) &&
                (IsListed(word.Text) || (english && !IsOrdinary(word.Text))) &&
                !(word.OpensSentence && IsOrdinary(word.Text) && (!IsListed(word.Text) || NamesAfterCue.Contains(word.Text)));

            if (previous is { } middle && IsMoreOfTheName(previous))
            {
                if (IsListed(middle.Text) && IsListed(first))
                {
                    // A middle name ("Mary Jane Watson").
                    start = middle.Start;
                    names.Insert(0, middle.Text);
                    previous = WordBeforeStart(text, start);
                    isCued = english && AddressCueStands(text, start);
                    if (IsMoreOfTheName(previous))
                    {
                        return refused;
                    }
                }
                else
                {
                    // A longer name than this rule reads ("John Dodd Smith").
                    return refused;
                }
            }

            // "J. Michael Smith": the name started at the initial.
            if (previous?.Text is [var initial, '.'] && char.IsUpper(initial))
            {
                return refused;
            }
        }
        else
        {
            // Small letters say little: only right after an address cue ("my email is john smith at").
            if (!(isCued && IsListed(first)))
            {
                return isNameLeftWhole ? refused : notAName;
            }

            // "my email: will taylor at ...", but "my email will stay at ...".
            if (FunctionWords.Contains(first) && previous is { IsAfterPunctuation: false } word && !CueEnds.Contains(word.Text))
            {
                return refused;
            }
        }

        if (FullNameHost(text, match) is not { } host)
        {
            return refused;
        }

        var mailbox = PlainLetters(string.Concat(names).ToLowerInvariant()
            .Replace("'", string.Empty, StringComparison.Ordinal).Replace("’", string.Empty, StringComparison.Ordinal), german);
        if (SavedEmailAddresses.SameLetters(saved, mailbox, host) is { } known)
        {
            return (FullNameReading.Address, known, start);
        }

        if (english && !isCued && !PersonalMailHosts.Contains(host))
        {
            // A company host: not the person's own website, a work or a brand.
            var labels = host.Split('.');
            var isCompanyHost = labels.Length == (TwoLabelEndings.Contains(string.Join('.', labels.TakeLast(2))) ? 3 : 2);
            var before = previous?.Text ?? string.Empty;
            if (labels[0].Replace("-", string.Empty, StringComparison.Ordinal).Contains((first + last).ToLowerInvariant(), StringComparison.Ordinal) ||
                FullNameRefusedBefore.Contains(before) || WorkNouns.Contains(before) ||
                !(IsListed(first) || (isCompanyHost && !IsOrdinary(last) && !UnlistedNameRefusedBefore.Contains(before))))
            {
                return refused;
            }
        }

        // A company website with its dot after "at" is often only named ("... Harry Potter at netflix.com"), so these
        // routes want a cue before the name, or nothing but the address. The macOS rule joins it anywhere.
        if (!english && atWord == "at" && !PersonalMailHosts.Contains(host) &&
            !match.Groups["host"].Value.Any(char.IsWhiteSpace) && !GermanCueStands(text, start) &&
            !(previous is null && NothingFollows(text, match)))
        {
            return refused;
        }

        return (FullNameReading.Address, mailbox + "@" + host, start);
    }

    // The host as written, or null when this is not a whole address of one language.
    private static string? FullNameHost(string text, Match match)
    {
        var spoken = match.Groups["host"].Value;
        var tld = match.Groups["tld"].Value;
        var atWord = match.Groups["atw"].Value;
        var sign = atWord.StartsWith("at ", StringComparison.OrdinalIgnoreCase) ? "at" : atWord;
        if (!Compiled($@"\s({NeutralAddressDotAltRaw})(?=\s)", ignoreCase: true).Matches(spoken)
                .All(dot => IsPairedAddressWording(sign, dot.Groups[1].Value)))
        {
            return null;
        }

        var host = Replace(spoken[..^tld.Length], $@"\s+(?:{NeutralAddressDotAlt})\s+", _ => ".").ToLowerInvariant() +
            WrittenTld(tld.ToLowerInvariant());
        var label = host[..host.IndexOf('.', StringComparison.Ordinal)];
        return ProseHostWords.Contains(label) || host.Contains('_') || RefusesNeutralHost(host, text, match.Index + match.Length)
            ? null
            : host;
    }

    private static bool NothingFollows(string text, Match match)
    {
        var end = match.Index + match.Length;
        return !text.Substring(end, Math.Min(30, text.Length - end)).Any(char.IsLetterOrDigit);
    }

    // An initial, or a word such as "van": the name started before it.
    private static bool IsInsideName(string word) => word.Trim('.').Length == 1 || NameParticles.Contains(word);

    // The capitalised word that starts a name whose next words are initials or words such as "van".
    private static string? GivenName(string text, int start)
    {
        var word = WordBeforeStart(text, start);
        for (var step = 0; step < 2 && word is { } inside && IsInsideName(inside.Text); step++)
        {
            word = WordBeforeStart(text, inside.Start);
        }

        return word is { IsAfterPunctuation: false } given && char.IsUpper(given.Text[0]) ? given.Text : null;
    }

    // The run of non-white space that ends at or before `end`, or null when only white space is left.
    private static (int Start, int Length)? WordEndingBefore(string text, int end)
    {
        var upper = end;
        while (upper > 0 && char.IsWhiteSpace(text[upper - 1]))
        {
            upper--;
        }

        var lower = upper;
        while (lower > 0 && !char.IsWhiteSpace(text[lower - 1]))
        {
            lower--;
        }

        return upper > lower ? (lower, upper - lower) : null;
    }

    private static WordBefore? WordBeforeStart(string text, int start)
    {
        if (WordEndingBefore(text, start) is not var (from, length))
        {
            return null;
        }

        var opensSentence = WordEndingBefore(text, from) is not var (earlier, earlierLength) ||
            ".!?:".Contains(text[earlier + earlierLength - 1], StringComparison.Ordinal);
        var final = text[from + length - 1];
        return new WordBefore(
            text.Substring(from, length), from, opensSentence, !char.IsLetter(final), ".!?".Contains(final, StringComparison.Ordinal));
    }

    // Whether a cue phrase, or "cc" opening a sentence, stands right before `end`. An address just joined
    // passes its cue along a list ("cc priya at northwind.com and kamil at northwind.com").
    private static bool AddressCueStands(string text, int end, int previousJoinEnd = -1)
    {
        var start = end;
        for (var step = 0; step < AddressCueWindowWords && WordEndingBefore(text, start) is var (from, _); step++)
        {
            start = from;
        }

        var before = text[start..end];
        return (AddressCueTriggers.Any(trigger => before.Contains(trigger, StringComparison.OrdinalIgnoreCase)) &&
                Compiled(AddressCuePattern, ignoreCase: true).IsMatch(before)) ||
            (before.Contains('c', StringComparison.OrdinalIgnoreCase) &&
             Compiled(@"(?:\A\s*|[.!?]\s*)c\s?c\s+\z", ignoreCase: true).IsMatch(before)) ||
            (previousJoinEnd >= start &&
             Compiled(@"\A\s*(?:,|and|or|,\s*and|,\s*or)\s+\z", ignoreCase: true).IsMatch(text[previousJoinEnd..end]));
    }

    // Without accents: a mailbox almost never has one. Text that is not in Latin letters stays.
    private static string PlainLetters(string mailbox, bool german)
    {
        var composed = mailbox.Normalize(NormalizationForm.FormC);
        if (german)
        {
            composed = composed.Replace("ä", "ae", StringComparison.Ordinal).Replace("ö", "oe", StringComparison.Ordinal)
                .Replace("ü", "ue", StringComparison.Ordinal);
        }

        var text = composed
            .Replace("ß", "ss", StringComparison.Ordinal).Replace("ø", "o", StringComparison.Ordinal)
            .Replace("æ", "ae", StringComparison.Ordinal).Replace("œ", "oe", StringComparison.Ordinal)
            .Replace("ł", "l", StringComparison.Ordinal);
        var plain = string.Concat(text.Normalize(NormalizationForm.FormD)
            .Where(static c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
        return plain.All(char.IsAscii) ? plain : mailbox;
    }

    private static bool IsAllCapitals(string word) =>
        word.Length > 1 && string.Equals(word, word.ToUpperInvariant(), StringComparison.Ordinal);
}
