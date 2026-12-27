using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EnviousWispr.PostProcessing;

public static partial class InverseTextNormalizer
{
    private static readonly IReadOnlyDictionary<string, long> Units =
        new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["zero"] = 0,
            ["oh"] = 0,
            ["o"] = 0,
            ["one"] = 1,
            ["two"] = 2,
            ["three"] = 3,
            ["four"] = 4,
            ["five"] = 5,
            ["six"] = 6,
            ["seven"] = 7,
            ["eight"] = 8,
            ["nine"] = 9,
            ["ten"] = 10,
            ["eleven"] = 11,
            ["twelve"] = 12,
            ["thirteen"] = 13,
            ["fourteen"] = 14,
            ["fifteen"] = 15,
            ["sixteen"] = 16,
            ["seventeen"] = 17,
            ["eighteen"] = 18,
            ["nineteen"] = 19,
        };

    private static readonly IReadOnlyDictionary<string, long> Tens =
        new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["twenty"] = 20,
            ["thirty"] = 30,
            ["forty"] = 40,
            ["fifty"] = 50,
            ["sixty"] = 60,
            ["seventy"] = 70,
            ["eighty"] = 80,
            ["ninety"] = 90,
        };

    private static readonly IReadOnlyDictionary<string, long> Scales =
        new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["hundred"] = 100,
            ["thousand"] = 1_000,
            ["million"] = 1_000_000,
            ["billion"] = 1_000_000_000,
        };

    private static readonly IReadOnlyDictionary<string, int> Months =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["january"] = 1,
            ["february"] = 2,
            ["march"] = 3,
            ["april"] = 4,
            ["may"] = 5,
            ["june"] = 6,
            ["july"] = 7,
            ["august"] = 8,
            ["september"] = 9,
            ["october"] = 10,
            ["november"] = 11,
            ["december"] = 12,
        };

    private static readonly string[] MonthNames =
        ["", "January", "February", "March", "April", "May", "June", "July",
            "August", "September", "October", "November", "December"];

    private static readonly IReadOnlyDictionary<string, int> Ordinals =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["first"] = 1,
            ["second"] = 2,
            ["third"] = 3,
            ["fourth"] = 4,
            ["fifth"] = 5,
            ["sixth"] = 6,
            ["seventh"] = 7,
            ["eighth"] = 8,
            ["ninth"] = 9,
            ["tenth"] = 10,
            ["eleventh"] = 11,
            ["twelfth"] = 12,
            ["thirteenth"] = 13,
            ["fourteenth"] = 14,
            ["fifteenth"] = 15,
            ["sixteenth"] = 16,
            ["seventeenth"] = 17,
            ["eighteenth"] = 18,
            ["nineteenth"] = 19,
            ["twentieth"] = 20,
            ["thirtieth"] = 30,
            ["fortieth"] = 40,
            ["fiftieth"] = 50,
            ["sixtieth"] = 60,
            ["seventieth"] = 70,
            ["eightieth"] = 80,
            ["ninetieth"] = 90,
            ["twenty first"] = 21,
            ["twenty second"] = 22,
            ["twenty third"] = 23,
            ["twenty fourth"] = 24,
            ["twenty fifth"] = 25,
            ["twenty sixth"] = 26,
            ["twenty seventh"] = 27,
            ["twenty eighth"] = 28,
            ["twenty ninth"] = 29,
            ["thirty first"] = 31,
        };

    private static readonly HashSet<string> UnitNouns = new(
        [
            "mile", "miles", "foot", "feet", "inch", "inches", "yard", "yards",
            "pound", "pounds", "ounce", "ounces", "kg", "kilogram", "kilograms",
            "gram", "grams", "km", "kilometer", "kilometers", "meter", "meters",
            "metre", "metres", "cm", "centimeter", "centimeters", "liter", "liters",
            "litre", "litres", "gallon", "gallons", "cup", "cups", "tablespoon",
            "tablespoons", "teaspoon", "teaspoons", "degree", "degrees", "mph",
            "percent", "milligram", "milligrams", "mg", "milliliter", "milliliters",
            "ml", "millimeter", "millimeters", "mm",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AgePeriods = new(
        ["year", "years", "month", "months", "week", "weeks", "day", "days"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> DurationNouns = new(
        [
            "second", "seconds", "video", "clip", "ad", "ads", "advert", "advertisement",
            "commercial", "timer", "countdown", "break", "intro", "introduction", "delay",
            "pause", "window", "interval", "mark", "segment", "spot", "trailer", "teaser",
            "rule", "gap", "lead", "burst", "sprint", "rest", "head",
            "warning",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly string NumberWordAlternation = Alternation(
        Units.Keys.Concat(Tens.Keys).Concat(Scales.Keys).Append("and"));
    private static readonly string NumberWordNoAndAlternation = Alternation(
        Units.Keys.Concat(Tens.Keys).Concat(Scales.Keys));
    private static readonly string DigitWordAlternation = Alternation(
        Units.Where(pair => pair.Value < 10).Select(pair => pair.Key));
    private static readonly string HourToken = $@"(?:{Alternation(Units.Keys.Concat(Tens.Keys))}|\d{{1,2}})";
    // A NUMBER RUN STARTS AND ENDS WITH A NUMBER, and "and" may sit between two of them. An "and" at
    // either end is the speaker's word and stays. A comma belongs to a digit token only as a thousands
    // separator, so "40, 20, 10" is three numbers and never one run added up to 70 (#656).
    private const string DigitNumber = @"(?:\d{1,3}(?:,\d{3})+|\d+)";
    private const string NumberGap = @"(?:\s+and)*\s+";
    private static readonly string NumberRun =
        $@"(?:{NumberWordNoAndAlternation})(?:{NumberGap}(?:{NumberWordNoAndAlternation}))*";
    private static readonly string NumberOrDigitRun =
        $@"(?:{NumberWordNoAndAlternation}|{DigitNumber})(?:{NumberGap}(?:{NumberWordNoAndAlternation}|{DigitNumber}))*";
    private static readonly string OrdinalAlternation = Alternation(Ordinals.Keys);
    private static readonly string SimpleOrdinalAlternation = Alternation(
        Ordinals.Keys.Where(key => !key.Contains(' ')));
    // A VERSION, AN IP ADDRESS OR A SECTION NUMBER IS WRITTEN WHOLE (#757). One part is digits, or number
    // words without "and", on one line. Ref: macOS dottedNumberChains (#3210).
    private static readonly string DottedWord = Alternation(Units.Keys.Concat(Tens.Keys).Append("hundred").Append("thousand"));
    // A run of number words is read from its first word only. Without that, every word of a long run is a
    // fresh start and the scan takes seconds.
    private static readonly string DottedPart = $@"(?:\d+|(?<!\b(?:{DottedWord})[^\S\r\n]+)(?:{DottedWord})(?:[^\S\r\n]+(?:{DottedWord}))*)";
    private const string DottedSeparator = @"[^\S\r\n]+(?:point|dot|punkt|punto|ponto)[^\S\r\n]+";
    // What a chain that does not read may hold ("one 6 eight"), so that it is still kept whole.
    private static readonly string DottedRun =
        $@"(?<!\b(?:\d+|{DottedWord})[^\S\r\n]+)(?:\d+|{DottedWord})(?:[^\S\r\n]+(?:\d+|{DottedWord}))*";
    // Two separators between numbers, or one after a number already written with its dot.
    private static readonly string DottedCandidate =
        $@"\b(?:{DottedRun}(?:{DottedSeparator}{DottedRun}){{2,}}|\d+(?:\.\d+)+(?:{DottedSeparator}{DottedRun})+)\b";
    // NO PATTERN GIVES UP BEFORE THE STEP DOES (#556). A pattern limit runs on wall-clock time, so a
    // thread that a busy PC holds for longer than the limit makes a pattern give up on healthy input,
    // and that dictation loses its number formatting while the step still has time left. Five seconds
    // is the longest limit the number step ever sets, so the step alone decides how long a dictation
    // waits, as on macOS. This limit only ends work that the step has already stopped waiting for.
    private const int RecognizerRegexTimeoutMilliseconds = 5_000;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(RecognizerRegexTimeoutMilliseconds);

    // A LOOKBEHIND WOULD KEEP THESE PATTERNS ON THE BACKTRACKING ENGINE, and these four are the ones
    // that open with a number run, which is exactly where the quadratic re-scan lived: measured on
    // the 800-word #91 input, the two money patterns cost 593 ms and the two time patterns 138 ms
    // while every non-backtracking pass cost nothing. So the character that must not precede the
    // match is CONSUMED as a named group instead of looked behind at, and each evaluator puts it
    // back in front of what it returns. A match that gives back match.Value is unchanged, because
    // the lead is already in it.
    private const string Lead = "lead";
    // Nor after a comma inside digits: the "50" of "5,50 dollars" is not an amount of its own.
    private static readonly string NotAfterDigitOrDot = $@"(?<{Lead}>^|[^\d.,]|(?:^|[^\d]),)";
    private static readonly string NotAfterDigitOrColon = $@"(?<{Lead}>^|[^\d:])";

    private const string CloserClass = @"[”’""'\)\]\}»]";
    private const string SeparatorSpace = @"[ \t\u00A0\u202F]";
    private static readonly SearchValues<char> WordBreakSpaces = SearchValues.Create([' ', '\t', '\r', '\n', '\u00A0', '\u202F']);
    private const string MarkFormsPattern = @"(?:exclamation (?:mark|point)|question mark|full stop|semicolon|period|comma|colon)";
    private const string MarkFormsWithoutPeriodPattern = @"(?:exclamation (?:mark|point)|question mark|full stop|semicolon|comma|colon)";
    private const string BreakFormsPattern = @"(?:new paragraph|new line)";
    private const string AllFormsPattern = @"(?:exclamation (?:mark|point)|question mark|new paragraph|full stop|new line|semicolon|period|comma|colon)";
    private const string AllFormsWithoutPeriodPattern = @"(?:exclamation (?:mark|point)|question mark|new paragraph|full stop|new line|semicolon|comma|colon)";

    private static readonly HashSet<string> CommonDotAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "dr", "prof", "hr", "fr", "sr", "sra", "sig", "dott", "jr", "st", "mt", "vs", "etc", "ii", "iii", "iv"
    };

    private static readonly Dictionary<string, HashSet<string>> LanguageDotAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "rev", "hon", "capt", "col", "lt", "sgt", "cmdr", "adm", "esq", "ave", "blvd", "rd", "ln", "hwy", "ste", "ft",
            "dept", "inc", "ltd", "corp", "co", "llc", "llp", "plc", "approx", "est", "fig", "vol", "pp", "cf", "viz"
        },
        ["de"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "str", "pl", "ca", "bzw", "usw", "vgl", "evtl", "inkl", "zzgl", "nr", "abs", "abb", "aufl", "bd", "gmbh"
        },
        ["fr"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "mme", "mlle", "mm", "av", "bd", "rte", "env", "approx", "réf", "ref", "fig", "vol", "éd", "ed", "sarl", "sas"
        },
        ["es"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "srta", "dra", "ud", "uds", "av", "avda", "ctra", "aprox", "pág", "pag", "págs", "pags", "núm", "num", "fig"
        },
        ["it"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "sig.ra", "sig.na", "dott.ssa", "ing", "avv", "arch", "rag", "geom", "ecc", "cfr", "pag", "pagg", "num", "art", "fig", "srl", "spa"
        }
    };

    [GeneratedRegex(@"^\p{Lu}$", RegexOptions.CultureInvariant, RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex SingleInitialRegex();

    [GeneratedRegex(@"\p{L}\.\p{L}$", RegexOptions.CultureInvariant, RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex DottedInitialismRegex();

    [GeneratedRegex(
        @"(?<!\S)(" + AllFormsPattern + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex PrimaryCommandRegex();

    [GeneratedRegex(
        @"(?<!\S)(" + AllFormsWithoutPeriodPattern + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex PrimaryCommandWithoutPeriodRegex();

    [GeneratedRegex(
        @"\G" + SeparatorSpace + @"*(?:[.,;:!?]|[.]{2}|,{2}|;{2}|:{2}|!{2}|[?]{2})(?![.,;:!?…])" + SeparatorSpace + @"*(" + AllFormsPattern + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex NextRepeatedCommandRegex();

    [GeneratedRegex(
        @"\G" + SeparatorSpace + @"*(?:[.,;:!?]|[.]{2}|,{2}|;{2}|:{2}|!{2}|[?]{2})(?![.,;:!?…])" + SeparatorSpace + @"*(" + AllFormsWithoutPeriodPattern + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex NextRepeatedCommandWithoutPeriodRegex();

    [GeneratedRegex(
        @"(?<=[\p{L}\p{N}]|[\p{N}%][ \t]{1,2}|[\uE001\x00][ \t]?)([.,;:!?])\1?(?![.,;:!?…])(?=" + CloserClass + @"{0,3}\s+(" + MarkFormsPattern + @")\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex R1Regex();

    [GeneratedRegex(
        @"(?<=[\p{L}\p{N}]|[\p{N}%][ \t]{1,2}|[\uE001\x00][ \t]?)([.,;:!?])\1?(?![.,;:!?…])(?=" + CloserClass + @"{0,3}\s+(" + MarkFormsWithoutPeriodPattern + @")\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex R1WithoutPeriodRegex();

    [GeneratedRegex(
        @"(?<!\S)(" + MarkFormsPattern + @")\b([.,;:!?])\2?(?=\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex R2Regex();

    [GeneratedRegex(
        @"(?<!\S)(" + MarkFormsWithoutPeriodPattern + @")\b([.,;:!?])\2?(?=\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex R2WithoutPeriodRegex();

    [GeneratedRegex(
        @"((?<!\S)(?:" + MarkFormsPattern + @")\s+(?:" + BreakFormsPattern + @"))\b([.,])\2?(?=\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex R3MarksBreakRegex();

    [GeneratedRegex(
        @"((?<!\S)(?:" + MarkFormsWithoutPeriodPattern + @")\s+(?:" + BreakFormsPattern + @"))\b([.,])\2?(?=\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex R3MarksBreakWithoutPeriodRegex();

    [GeneratedRegex(
        @"(\S[,;:]" + CloserClass + @"{0,3}\s+(?:" + BreakFormsPattern + @"))\b([.,])\2?(?=\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex R3PauseBreakRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex WhitespaceRunRegex();

    private const string SpokenFinalFullStopPatternText =
        @"(?:\s+period|\s+full stop)(?:[.]|[.]{2}|[?]|[!])?(?:\s+new (?:line\b[.]?|paragraph\b))*\s*$";

    private const string SpokenFinalFullStopWithoutPeriodWordPatternText =
        @"(?:\s+full stop)(?:[.]|[.]{2}|[?]|[!])?(?:\s+new (?:line\b[.]?|paragraph\b))*\s*$";

    public static bool HasSpokenFinalFullStop(string text, bool spokenPunctuation = true)
    {
        if (!spokenPunctuation || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var working = " " + text.Trim() + " ";
        working = ReconcileEnglishRecognizerMarks(working);
        return Compiled(SpokenFinalFullStopPatternText, ignoreCase: true).IsMatch(working);
    }

    public static bool SpokenFinalFullStop(string text, bool spokenPunctuation = true) =>
        HasSpokenFinalFullStop(text, spokenPunctuation);

    public static string Normalize(string text, bool spokenPunctuation = false) =>
        Normalize(text, spokenPunctuation, spokenSymbols: false, out _);

    public static string Normalize(string text, bool spokenPunctuation, out bool spokenFinalFullStop) =>
        Normalize(text, spokenPunctuation, spokenSymbols: false, out spokenFinalFullStop);

    public static string Normalize(
        string text,
        bool spokenPunctuation,
        bool spokenSymbols,
        out bool spokenFinalFullStop) =>
        Normalize(text, spokenPunctuation, spokenSymbols, englishPeriodWord: true, out spokenFinalFullStop);

    public static string Normalize(
        string text,
        bool spokenPunctuation,
        bool spokenSymbols,
        bool englishPeriodWord,
        out bool spokenFinalFullStop,
        IReadOnlySet<string>? savedAddresses = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var saved = savedAddresses ?? SavedEmailAddresses.None;
        if (string.IsNullOrWhiteSpace(text))
        {
            spokenFinalFullStop = false;
            return text.Trim();
        }

        var working = " " + text.Trim() + " ";
        if (spokenPunctuation)
        {
            working = ReconcileEnglishRecognizerMarks(working, englishPeriodWord);
        }

        var finalStopPattern = englishPeriodWord
            ? SpokenFinalFullStopPatternText
            : SpokenFinalFullStopWithoutPeriodWordPatternText;
        spokenFinalFullStop = spokenPunctuation && Compiled(finalStopPattern, ignoreCase: true).IsMatch(working);
        var alphabetic = new string(text.Where(char.IsLetter).ToArray());
        var shout = alphabetic.Length > 1 && string.Equals(
            alphabetic,
            alphabetic.ToUpperInvariant(),
            StringComparison.Ordinal);
        var protectedSpans = new List<string>();
        working = Protect(
            working,
            @"\b(?:a |an )?(?:quarter|half)\s+(?:past|to)\s+\w+|\beleventh hour\b|\bseventh heaven\b|\bthe fourth wall\b|\bthe fifth wheel\b|\bthe whole nine yards\b|\b(?:my|your|his|her|our|their)\s+(?:two|2)\s+cents\b",
            protectedSpans);
        working = Protect(
            working,
            @"\b(?:a |an )?(?:couple|few|several|many)\s+hundred\b",
            protectedSpans);
        // "a hundred people" is "100 people", at the start of a sentence too. A capital "A" inside one is
        // a label ("plan A hundred").
        working = Replace(
            working,
            @"\b(?:a|an|A|An)\s+(hundred\b)(?!-)",
            match => match.Value[0] == 'a' || StartsSentence(working, match.Index)
                ? match.Groups[1].Value
                : match.Value,
            ignoreCase: false);
        working = Replace(
            working,
            @"\b(a|an|the|this|that|another)\s+catch[\s-]+(?:twenty[\s-]+two|22)\b",
            match => match.Groups[1].Value + " " + ProtectValue("Catch-22", protectedSpans));
        working = Replace(
            working,
            $@"\b((?i:{NumberWordNoAndAlternation}))-(?=(?:{NumberWordNoAndAlternation}|{OrdinalAlternation})\b)",
            match => match.Groups[1].Value + " ",
            ignoreCase: false);
        working = ProtectSharedScales(working, protectedSpans);
        // "a thirty second birthday party" or "a thirty second jingle": only a length-of-time noun settles
        // which, so before any other noun the words stay.
        working = Replace(
            working,
            $@"\b(?<article>an?\s+)(?<phrase>(?:{Alternation(Tens.Keys)})\s+second)(?<gap>\s+)(?<noun>\p{{L}}+)",
            match => DurationNouns.Contains(match.Groups["noun"].Value)
                ? match.Value
                : match.Groups["article"].Value + ProtectValue(match.Groups["phrase"].Value, protectedSpans) +
                    match.Groups["gap"].Value + match.Groups["noun"].Value);

        // First, or the email rule writes only the surname of a full name.
        working = FullNameAddresses(working, protectedSpans, OrdinaryEnglishWords.Shared, saved);
        working = NormalizeEmails(working, saved);
        working = JoinedAddresses(working, OrdinaryEnglishWords.Shared, saved);
        working = NormalizeUrls(working);
        // Again: the link pass writes the dot of a host said as words.
        working = JoinedAddresses(working, OrdinaryEnglishWords.Shared, saved);
        working = LostAtSignAddresses(working, english: true, german: false, OrdinaryEnglishWords.Shared, saved);
        // "at one point two point three million" is the idiom and a decimal, not the start of a version.
        working = Protect(working, $@"\bat\s+one\s+point\b(?=\s+{DottedPart}\s+point\b)", protectedSpans);
        if (Compiled(DottedCandidate, ignoreCase: true).IsMatch(working))
        {
            working = DottedNumberChains(working, englishWords: true);
            // A chain with a part that does not read stays whole: never "2.5 point x".
            working = Protect(working, DottedCandidate, protectedSpans);
        }

        // Before the decimal, year and cardinal rules, which would read parts of these on their own.
        working = TwoPartVersions(working);
        working = NormalizeDecimals(working);
        working = DashedDates(working, englishWords: true);
        working = DashedCodes(working, englishWords: true);
        working = LocalhostPorts(working);
        working = NormalizeMoneyAndPercent(working);
        working = NormalizeTimes(working);
        working = NormalizeDates(working);
        working = NormalizeOrdinals(working);
        working = ApplyStreetAddresses(working, protectedSpans);
        working = NormalizeYears(working);
        working = NormalizeMoneyAndPercent(working);
        working = NormalizeDigitScales(working);
        working = Replace(
            working,
            $@"\b(?:o|oh|zero)\s+(?<digit>{Alternation(Units.Where(pair => pair.Value is >= 1 and <= 9).Select(pair => pair.Key))})\s+hundred\b",
            match => (Units[match.Groups["digit"].Value] * 100).ToString(CultureInfo.InvariantCulture));
        working = NormalizeDigitReads(working);
        working = NormalizeRangesAndDimensions(working);
        working = NormalizeCardinals(working, shout);
        working = Replace(
            working,
            @"\b[\d,]+(?:\s+slash\s+[\d,]+)+\b",
            match => string.Join('/', Regex.Split(match.Value, @"\s+slash\s+", RegexOptions.IgnoreCase)
                .Select(part => part.Replace(",", string.Empty, StringComparison.Ordinal).Trim())));
        var beforeDigitRanges = working;
        working = Replace(
            working,
            @"(?<![-\d.])\b(\d+)\s+to\s+(\d+)\b",
            match => TouchesDashedNumber(beforeDigitRanges, match) || FollowsFrom(beforeDigitRanges, match.Index)
                ? match.Value
                : $"{match.Groups[1].Value}-{match.Groups[2].Value}",
            ignoreCase: false);
        working = Replace(
            working,
            @"\b(\d[\d,]*\.\d+)\s+(?:percent|per\s+cent)\b",
            match => match.Groups[1].Value + "%");
        working = KeepMagnitude(working);
        working = ApplyPunctuation(working, spokenPunctuation, spokenSymbols, englishPeriodWord);

        for (var index = 0; index < protectedSpans.Count; index++)
        {
            working = working.Replace(
                Placeholder(index),
                protectedSpans[index].Trim(),
                StringComparison.Ordinal);
        }

        // A dot that opens a word or a number keeps its space: ".env", ".NET", ".5". Ref: #657.
        working = Replace(
            working,
            @"\s+([,!?;:]|\.(?![\p{L}\p{N}]))|(?<=\d)\s+(?=\.\d)",
            match => match.Groups[1].Value,
            ignoreCase: false);
        working = Replace(working, @"([(\[\u201c\u2018])\s+", match => match.Groups[1].Value, ignoreCase: false);
        working = Replace(working, @"\s+([)\]\u201d\u2019])", match => match.Groups[1].Value, ignoreCase: false);
        working = Replace(
            working,
            @"(\d(?:st|nd|rd|th)?)\s+-(\w)",
            match => $"{match.Groups[1].Value}-{match.Groups[2].Value}",
            ignoreCase: false);
        working = Replace(working, @"[ \t]+", _ => " ", ignoreCase: false);
        // Spaces only: a line break at an end is what "new line" said there wrote. Ref: #770.
        return working.Trim(' ', '\t');
    }

    internal static long? WordsToInteger(IEnumerable<string> source)
    {
        var words = source.Where(word => word.Length > 0).Select(word => word.ToLowerInvariant()).ToArray();
        if (words.Length == 0)
        {
            return null;
        }

        if (words.Length == 1 && (words[0] == "zero" || words[0] == "0"))
        {
            return 0;
        }

        long total = 0;
        long current = 0;
        string? last = null;
        var seen = false;
        var afterAnd = false;
        var lastScale = long.MaxValue;
        foreach (var word in words)
        {
            if (word == "and")
            {
                afterAnd = true;
                continue;
            }

            // "100 and 5" is one amount, as "one hundred and five" is; without "and", "100 20" is a list.
            var joinsHundreds = afterAnd && last == "big" && current % 100 == 0;
            afterAnd = false;
            if (long.TryParse(word.Replace(",", string.Empty, StringComparison.Ordinal),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var digits))
            {
                if (digits == 0)
                {
                    return null;
                }

                // A digit token obeys the order of the word it stands for, and 100 or more is whole.
                var kind = digits < 10 ? "unit" : digits < 20 ? "teen" : digits < 100 ? "ten" : "big";
                var fits = kind switch
                {
                    "unit" => last is not ("unit" or "teen") && (last != "big" || joinsHundreds),
                    "teen" or "ten" => last is not ("unit" or "teen" or "ten") && (last != "big" || joinsHundreds),
                    _ => last is null or "scale",
                };
                if (!fits)
                {
                    return null;
                }

                current += digits;
                // "45" is already whole: nothing smaller joins it, so "45 5" stays two numbers.
                last = kind == "ten" && digits % 10 != 0 ? "unit" : kind;
                seen = true;
            }
            else if (Units.TryGetValue(word, out var unit))
            {
                if (unit == 0)
                {
                    return null;
                }

                if (unit < 10)
                {
                    if (last is "unit" or "teen")
                    {
                        return null;
                    }

                    current += unit;
                    last = "unit";
                }
                else
                {
                    if (last is "unit" or "teen" or "ten")
                    {
                        return null;
                    }

                    current += unit;
                    last = "teen";
                }

                seen = true;
            }
            else if (Tens.TryGetValue(word, out var ten))
            {
                if (last is "unit" or "teen" or "ten")
                {
                    return null;
                }

                current += ten;
                last = "ten";
                seen = true;
            }
            else if (word == "hundred")
            {
                if (last is "unit" or "teen" or "ten" && current is >= 1 and <= 99)
                {
                    current *= 100;
                }
                else if (last is null or "scale")
                {
                    current = 100;
                }
                else
                {
                    return null;
                }

                last = "hundred";
                seen = true;
            }
            else if (Scales.TryGetValue(word, out var scale))
            {
                if (scale == 100)
                {
                    return null;
                }

                if (current == 0 && total == 0 && last is null)
                {
                    return null;
                }

                // A thousand or million that repeats or grows starts another amount.
                if (scale >= lastScale)
                {
                    return null;
                }

                lastScale = scale;
                total += (current == 0 ? 1 : current) * scale;
                current = 0;
                last = "scale";
                seen = true;
            }
            else
            {
                return null;
            }
        }

        return seen ? total + current : null;
    }

    // A name and a site may each have several parts ("john dot smith", "co dot uk"). A sentence about a website has
    // the same shape as an address, so the word before "at" and the site are both checked. Ref: #655.
    private const string EmailPattern =
        @"(?<![\w.@-])(?<name>[a-z][a-z0-9_]*(?:(?:\.|\s+(?:dot|underscore)\s+)[a-z0-9_]+){0,5})\s+at\s+" +
        @"(?<site>[a-z0-9][a-z0-9-]*(?:(?:\.|\s+dot\s+)[a-z0-9][a-z0-9-]*){0,4}?)(?:\s+dot\s+|\.)" +
        @"(?<tld>com|org|io|co|dev|me|net|edu|gov|de|nl|fr|es|pt|pl|se|dk|fi|hu|cz|sk|ru|ua|ch|gr|ie|uk|eu|si|hr|lt|lv|ee|bg|ro" +
        @"|au|nz|za|jp|cn|kr|mx|ar|sg|hk|tw|il|tr|ca)\b" +
        @"(?![.-][a-z0-9]|\s+dot\s+[a-z0-9])";

    private static string NormalizeEmails(string input, IReadOnlySet<string> saved) => Replace(input, EmailPattern, match =>
    {
        var name = Replace(match.Groups["name"].Value, @"\s+underscore\s+", _ => "_");
        name = Replace(name, @"\s+dot\s+", _ => ".");
        var site = Replace(match.Groups["site"].Value, @"\s+dot\s+", _ => ".");
        // An address the engine already wrote ("at gmail.com") stays: somewhere after "at" a dot must be spoken.
        var afterAt = match.Value[(match.Groups["site"].Index - match.Index)..];
        var address = $"{name}@{site.ToLowerInvariant()}.{match.Groups["tld"].Value.ToLowerInvariant()}";
        // "Read the docs at docs dot example dot com" is a website: a one-word name before a site of two or more
        // parts is an address only after an address cue ("email", "write to"). A saved address still wins.
        // Ref: macOS emails, which takes "email" alone as the cue.
        var website = site.Contains('.') && !name.Contains('.') && name == match.Groups["name"].Value &&
            !saved.Contains(address.ToLowerInvariant()) && !AddressCueStands(input, match.Index);
        return website || !Regex.IsMatch(afterAt, @"\sdot\s", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)) ||
               IsProseSite(site.Split('.')[0]) || IsNoAddressName(input[..match.Index], name)
            ? match.Value
            : address;
    });

    // A site said as words ("www dot example dot com slash help"), and a written site with a spoken path. The
    // whole address is written or none of it. Ref: macOS urls.
    private static string NormalizeUrls(string input)
    {
        var protocol = SpokenProtocolPrefix(input);
        var result = Replace(
            protocol,
            $@"(?<![@a-z0-9.-])\b(?<host>{HostLabel}(?:(?:\.|[^\S\r\n]+dot[^\S\r\n]+){HostLabel})*)\s+dot\s+(?<tld>{EmailTldAlt})\b(?<path>(?:\s+slash\s+[a-z0-9-]+)*)(?<stop>\.\s*$)?",
            match =>
            {
                var labels = HostLabels(match.Groups["host"].Value);
                var tld = match.Groups["tld"].Value;
                // "w w w dot example dot com": the host began in the letters before, so only part of it was read.
                var spelledOn = labels.Length > 1 && labels[0].Length == 1 &&
                    Regex.IsMatch(
                        protocol.AsSpan(Math.Max(0, match.Index - 8), Math.Min(8, match.Index)),
                        @"\b\p{L}\s+$", RegexOptions.CultureInvariant, RegexTimeout);
                if (spelledOn ||
                    (labels.Length == 1 && (!IsCommonTld(tld) || IsProsePhrase(protocol[..match.Index], labels[0]))) ||
                    SpokenAddressGoesOn(protocol, match, labels.Length) ||
                    ShouldDeclineUrl(protocol, match, checkSpokenAt: false, severalLabels: labels.Length > 1))
                {
                    return match.Value;
                }

                // The engine hears a spoken "w w w" as one "W".
                if (labels.Length > 1 && labels[0].Equals("w", StringComparison.OrdinalIgnoreCase))
                {
                    labels[0] = "www";
                }

                return BuildUrl(string.Join('.', labels) + "." + tld, match.Groups["path"].Value) + AddressStop(protocol, match);
            });
        return Replace(
            result,
            @"(?<![@a-z0-9.-])\b(?<host>(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+(?:com|org|io|co|dev|me|net|ai|app|xyz))\b(?<path>(?:\s+slash\s+[a-z0-9-]+)+)(?<stop>\.\s*$)?",
            match => ShouldDeclineUrl(result, match, checkSpokenAt: true, severalLabels: false)
                ? match.Value
                : BuildUrl(match.Groups["host"].Value, match.Groups["path"].Value) + AddressStop(result, match));
    }

    // macOS `englishProseDomainWords`: "he stared at the dot net" and "the dot com bubble" are sentences.
    private static readonly HashSet<string> ProseSiteWords = new(
        "the a an this that these those my your our his her its their one two three four five six seven eight nine ten"
            .Split(' '),
        StringComparer.OrdinalIgnoreCase);

    // macOS `functionWords` and `notMailboxWords`: none of these is a mailbox ("find us at acme dot com").
    private static readonly HashSet<string> FunctionWords = new(
        ("a an the this that these those i me you he him she her it we us they them my your his its our their mine " +
         "yours ours who which what whom whose and or but nor so if as than then there here in on at to of for from " +
         "by with about over under up out off down into onto only just also now today online available free more " +
         "less most is am are was were be been being do does did have has had will would can could may might must " +
         "shall should not no yes when where while because one two three four five six seven eight nine ten back " +
         "all any some each every both either live again once instead directly please too like").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> NotMailboxWords = new(
        ("people everyone anyone someone customers users folks addresses address account accounts everybody inbox " +
         "mail email emails website site page listed registered available shown found hosted posted located " +
         "published register look looking check webmail login signup password settings messages calendar drive " +
         "chat sold visit shop details tickets order orders sign log signed logged checkout launch scale cost work " +
         "home school lunch dinner").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> NoMailboxWords = new(FunctionWords.Concat(NotMailboxWords), StringComparer.OrdinalIgnoreCase);

    private static bool IsProseSite(string host) => ProseSiteWords.Contains(host);

    // "a dot com joke" is a sentence, while "a l l a f r i c a dot com" is a site being spelled.
    private static bool IsProsePhrase(string before, string host) =>
        IsProseSite(host) && (host.Length > 1 || before.TrimEnd() is not [.., ' ', _]);

    /// <summary>Whether the word before "at" is a word of the sentence, or only the end of a longer name.</summary>
    private static bool IsNoAddressName(string before, string name)
    {
        // "john dash smith at": the name began before what was read, so writing an address would cut it in half.
        var previous = before.TrimEnd();
        previous = previous[(previous.LastIndexOf(' ') + 1)..];
        if (previous.ToLowerInvariant() is "dot" or "dash" or "hyphen" or "underscore" or "plus")
        {
            return true;
        }

        if (name.Contains('.') || name.Contains('_'))
        {
            // "report.pdf at example dot com" names a file, not a mailbox.
            return name[(name.LastIndexOf('.') + 1)..].ToLowerInvariant() is
                "js" or "ts" or "py" or "md" or "txt" or "html" or "json" or "pdf" or "doc" or "docx" or "xls" or
                "xlsx" or "csv" or "png" or "jpg" or "zip" or "com" or "net" or "org";
        }

        // One letter is a spelled mailbox ("a at gmail dot com").
        return (name.Length > 1 && NoMailboxWords.Contains(name)) || IsVerbForm(name);
    }

    // "stared at", "looking at": an ordinary verb form says what somebody did, not who to write to.
    private static bool IsVerbForm(string name) =>
        name.Length > 4 &&
        (name.EndsWith("ing", StringComparison.OrdinalIgnoreCase) ||
         name.EndsWith("ed", StringComparison.OrdinalIgnoreCase)) &&
        OrdinaryWords.AllOrdinary(name, languageCode: null);

    private static bool ShouldDeclineUrl(string source, Match match, bool checkSpokenAt, bool severalLabels)
    {
        var beforeStart = Math.Max(0, match.Index - 30);
        var before = source[beforeStart..match.Index];
        if (Regex.IsMatch(
                before,
                @"(?:colon|:)\s{0,4}slash\s{0,4}slash\s{0,4}$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            Regex.IsMatch(
                before,
                @"(?:\b(?:dot|dash|hyphen|underscore|question\s+mark|equals|ampersand|percent|tilde|hash|pound)\s{1,4}|[._:?=&%~#-])$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            Regex.IsMatch(before, @"@\s{1,4}$", RegexOptions.CultureInvariant) ||
            checkSpokenAt && !EndsWithCommonWordTld(match.Groups["host"].Value) && Regex.IsMatch(
                before,
                @"\bat\s{1,4}$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return true;
        }

        var after = source[(match.Index + match.Length)..];
        // A lone site with no path is whole, whatever follows; a path or a longer host may have been cut.
        return (severalLabels || match.Groups["path"].Value.Length > 0) && Regex.IsMatch(
            after,
            @"^\s+(?:dot|dash|hyphen|underscore|colon|question\s+mark|equals|ampersand|percent|tilde|hash|pound|slash)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool EndsWithCommonWordTld(string host) =>
        host.EndsWith(".ai", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".xyz", StringComparison.OrdinalIgnoreCase);

    private static string BuildUrl(string host, string path)
    {
        var segments = Regex.Matches(path, @"slash\s+([a-z0-9-]+)", RegexOptions.IgnoreCase)
            .Select(match => match.Groups[1].Value);
        return host + string.Concat(segments.Select(segment => "/" + segment));
    }

    private static string NormalizeDecimals(string input)
    {
        var result = Replace(
            input,
            $@"\b(?<whole>{NumberOrDigitRun})\s+(?:point|dot)\s+(?<fraction>(?:{DigitWordAlternation})(?:\s+(?:{DigitWordAlternation}))*)(?:\s+(?<scale>thousand|million|billion))?\b",
            match =>
            {
                var words = SplitWords(match.Groups["whole"].Value);
                var whole = WordsToInteger(words)?.ToString(CultureInfo.InvariantCulture) ?? DigitString(words);
                if (whole is null)
                {
                    return match.Value;
                }

                var fraction = string.Concat(SplitWords(match.Groups["fraction"].Value)
                    .Select(word => Units[word].ToString(CultureInfo.InvariantCulture)));
                if (match.Groups["scale"].Success)
                {
                    var value = decimal.Parse(
                        $"{whole}.{fraction}",
                        CultureInfo.InvariantCulture) * Scales[match.Groups["scale"].Value];
                    return FormatInteger(decimal.ToInt64(decimal.Round(value, 0, MidpointRounding.ToEven)));
                }

                return $"{whole}.{fraction}";
            });
        return Replace(
            result,
            $@"\b(?<sign>negative\s+|minus\s+)?point\s+(?<fraction>(?:{DigitWordAlternation})(?:\s+(?:{DigitWordAlternation}))*)\b",
            match =>
            {
                var fraction = string.Concat(SplitWords(match.Groups["fraction"].Value)
                    .Select(word => Units[word].ToString(CultureInfo.InvariantCulture)));
                if (!match.Groups["sign"].Success && fraction.Length < 3)
                {
                    return match.Value;
                }

                var sign = match.Groups["sign"];
                var word = !sign.Success ? string.Empty
                    : IsAllCapitals(sign.Value.TrimEnd()) ? "NEGATIVE "
                    : char.IsUpper(sign.Value[0]) ? "Negative " : "negative ";
                return word + "0." + fraction;
            });
    }

    // "two four oh seven point one": two or more single digits read out are one number (2407.1). Nine at
    // most, so that a following "billion" still fits a long.
    private static string? DigitString(List<string> words) =>
        words.Count is >= 2 and <= 9 && words.All(word => Units.TryGetValue(word, out var value) && value < 10)
            ? string.Concat(words.Select(word => Units[word].ToString(CultureInfo.InvariantCulture)))
            : null;

    // "two or three hundred" and "between two and three hundred" share one "hundred" and can be read two
    // ways, so the words stay. "five to one hundred" cannot.
    private static string ProtectSharedScales(string input, List<string> protectedSpans)
    {
        var tensUnit = $@"(?:{Alternation(Tens.Keys)})(?:\s+(?:{Alternation(Units.Where(pair => pair.Value is >= 1 and <= 9).Select(pair => pair.Key))}))?";
        var left = $@"(?:{tensUnit}|{Alternation(Units.Where(pair => pair.Value is >= 1 and <= 19).Select(pair => pair.Key))}|\d{{1,2}})";
        var right = $@"(?:{tensUnit}|{Alternation(Units.Where(pair => pair.Value is >= 2 and <= 19).Select(pair => pair.Key))}|[2-9]|\d\d)";
        return Replace(
            input,
            $@"\b(?:between\s+(?<low>{left})\s+and|(?<low>{left})\s+(?:or|to))\s+(?<high>{right})\s+(?:hundred|thousand|million|billion)\b",
            // Only rising numbers can share it: "ten to two hundred" is 10 to 200. And in "one hundred and
            // five to two hundred" the "five" belongs to the hundred before it.
            match => WordsToInteger(SplitWords(match.Groups["low"].Value)) >= WordsToInteger(SplitWords(match.Groups["high"].Value)) ||
                Regex.IsMatch(
                    input.AsSpan(0, match.Index),
                    @"(?:hundred|thousand|million|billion)(?:\s+and)?\s*$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.RightToLeft)
                ? match.Value
                : ProtectValue(match.Value, protectedSpans));
    }

    private static bool StartsSentence(string text, int index)
    {
        var before = text.AsSpan(0, index).TrimEnd();
        return before.IsEmpty || before[^1] is '.' or '!' or '?';
    }

    private static string NormalizeMoneyAndPercent(string input)
    {
        var result = Replace(
            input,
            $@"{NotAfterDigitOrDot}\b(?<dollars>{NumberOrDigitRun})\s+dollars?(?:\s+and\s+(?<cents>{NumberOrDigitRun})\s+cents?)?\b",
            match =>
            {
                var dollars = WordsToInteger(SplitWords(match.Groups["dollars"].Value));
                if (dollars is null)
                {
                    return match.Value;
                }

                if (match.Groups["cents"].Success &&
                    WordsToInteger(SplitWords(match.Groups["cents"].Value)) is long cents)
                {
                    return match.Groups[Lead].Value + $"${FormatInteger(dollars.Value)}.{cents:00}";
                }

                return match.Groups[Lead].Value + "$" + FormatInteger(dollars.Value);
            });
        result = Replace(
            result,
            $@"{NotAfterDigitOrDot}\b(?<cents>{NumberRun})\s+cents?\b",
            match => WordsToInteger(SplitWords(match.Groups["cents"].Value)) is long cents
                ? match.Groups[Lead].Value + (cents / 100m).ToString("$0.00", CultureInfo.InvariantCulture)
                : match.Value);
        return Replace(
            result,
            $@"\b(?<amount>{NumberOrDigitRun})\s+(?:percent|per\s+cent)\b",
            match => WordsToInteger(SplitWords(match.Groups["amount"].Value)) is long amount
                ? amount.ToString(CultureInfo.InvariantCulture) + "%"
                : match.Value);
    }

    private static string NormalizeTimes(string input)
    {
        var result = Replace(
            input,
            $@"{NotAfterDigitOrColon}\b(?<hour>{HourToken})(?:\s+(?<minute>{NumberOrDigitRun}))?\s+(?<period>[ap])\s*m\b",
            match =>
            {
                var hour = WordsToInteger(SplitWords(match.Groups["hour"].Value));
                var minute = match.Groups["minute"].Success
                    ? ParseClockPart(SplitWords(match.Groups["minute"].Value))
                    : 0;
                if (hour is null || minute is null || hour is < 1 or > 12 || minute is < 0 or > 59)
                {
                    return match.Value;
                }

                // "Which one am I supposed to use?" is the verb. "at one am I ..." is the time.
                if (!match.Groups["minute"].Success &&
                    match.Value.EndsWith(" am", StringComparison.OrdinalIgnoreCase) &&
                    Regex.IsMatch(input.AsSpan(match.Index + match.Length), @"^\s+I\b", RegexOptions.CultureInvariant) &&
                    !Regex.IsMatch(
                        input.AsSpan(0, match.Groups["hour"].Index),
                        @"\b(?:at|by|until|till|from|around|about|before|after)\s+$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    return match.Value;
                }

                return match.Groups[Lead].Value +
                    $"{hour}:{minute:00} {match.Groups["period"].Value.ToUpperInvariant()}M";
            });
        return Replace(
            result,
            $@"{NotAfterDigitOrColon}\b(?<hour>{HourToken})\s+o'?clock\b",
            match => WordsToInteger(SplitWords(match.Groups["hour"].Value)) is long hour && hour is >= 1 and <= 12
                ? match.Groups[Lead].Value + $"{hour}:00"
                : match.Value);
    }

    private static long? ParseClockPart(IReadOnlyList<string> words)
    {
        var cardinal = WordsToInteger(words);
        if (cardinal is not null)
        {
            return cardinal;
        }

        if (words.All(word => Units.TryGetValue(word, out var value) && value < 10))
        {
            var digits = string.Concat(words.Select(word => Units[word].ToString(CultureInfo.InvariantCulture)));
            return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }

        return null;
    }

    private static string NormalizeDates(string input) => Replace(
        input,
        // The year never starts or ends with "and": that word is the speaker's. The first shape is the one
        // year of five words, "two thousand and twenty six".
        $@"\b(?<month>{Alternation(Months.Keys)})\s+(?<day>{OrdinalAlternation}|\d{{1,2}}),?\s+(?<year>two\s+thousand\s+and\s+(?:{Alternation(Tens.Keys)})\s+(?:{DigitWordAlternation})|(?:{NumberWordNoAndAlternation})(?:\s+(?:{NumberWordAlternation})){{0,2}}\s+(?:{NumberWordNoAndAlternation}))\b",
        match =>
        {
            var dayText = match.Groups["day"].Value;
            var day = int.TryParse(dayText, NumberStyles.None, CultureInfo.InvariantCulture, out var numericDay)
                ? numericDay
                : ParseOrdinal(dayText);
            var year = ParseYear(SplitWords(match.Groups["year"].Value));
            // "March third twenty five people came" counts people: a year here is 1000 to 2999.
            if (day is < 1 or > 31 || year is null or < 1000 or > 2999)
            {
                return match.Value;
            }

            return $"{MonthNames[Months[match.Groups["month"].Value]]} {day}, {year}";
        });

    private static string NormalizeYears(string input)
    {
        var century = Alternation(["fifteen", "sixteen", "seventeen", "eighteen", "nineteen", "twenty"]);
        // "the nineteen eighties" is the 1980s. "I deposited nineteen fifties" counts bank notes, so a decade
        // needs a word a date follows, or the start of a sentence; "twenty" needs one of the narrower four.
        var result = Replace(
            input,
            $@"\b(?<century>{century})\s+(?<decade>twenties|thirties|forties|fifties|sixties|seventies|eighties|nineties)\b",
            match => !(match.Groups["century"].Value.Equals("twenty", StringComparison.OrdinalIgnoreCase)
                    ? Regex.IsMatch(
                        input.AsSpan(0, match.Index),
                        @"\b(?:the|early|late|mid)[\s-]+$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                    : StartsSentence(input, match.Index) || Regex.IsMatch(
                        input.AsSpan(0, match.Index),
                        @"\b(?:the|early|late|mid|in|of|a|an|from|since|during|until|and|or|to|through)[\s-]+$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                ? match.Value
                : (Units.TryGetValue(match.Groups["century"].Value, out var hundreds)
                        ? hundreds * 100 + Tens[match.Groups["decade"].Value[..^3] + "y"]
                        : 2000 + Tens[match.Groups["decade"].Value[..^3] + "y"])
                    .ToString(CultureInfo.InvariantCulture) + "s");
        result = Replace(
            result,
            $@"\b(?<century>{century})\s+(?<low>(?:{Alternation(Tens.Keys)})(?:\s+(?:{Alternation(Units.Where(pair => pair.Value is >= 1 and <= 9).Select(pair => pair.Key))}))?|(?:{Alternation(Units.Where(pair => pair.Value is >= 10 and <= 19).Select(pair => pair.Key))})|(?:oh|o)\s+(?:{Alternation(Units.Where(pair => pair.Value is >= 1 and <= 9).Select(pair => pair.Key))}))\b",
            match => ParseYear(SplitWords(match.Value))?.ToString(CultureInfo.InvariantCulture) ?? match.Value);
        return Replace(
            result,
            $@"\btwo thousand(?:\s+and)?\s+(?<low>{NumberRun})\b",
            match =>
            {
                if (WordsToInteger(SplitWords(match.Groups["low"].Value)) is not long low ||
                    low is < 1 or > 99)
                {
                    return match.Value;
                }

                return (2000 + low).ToString(CultureInfo.InvariantCulture);
            });
    }

    private static string NormalizeDigitReads(string input) => Replace(
        input,
        $@"(?:\b(?:{DigitWordAlternation})\b(?!(?<=\bo)['’]\p{{L}})\s*|\b\d{{1,4}}\b\s*){{2,}}",
        match =>
        {
            var tokens = SplitWords(match.Value);
            var digits = new List<string>();
            foreach (var token in tokens)
            {
                if (Units.TryGetValue(token, out var value) && value < 10)
                {
                    digits.Add(value.ToString(CultureInfo.InvariantCulture));
                }
                else if (token.All(char.IsDigit) && token.Length <= 4)
                {
                    digits.Add(token);
                }
                else
                {
                    return match.Value;
                }
            }

            var joined = string.Concat(digits);
            if (joined.Length == 7 && IsGroupedAs(digits, 3, 4))
            {
                return $" {joined[..3]}-{joined[3..]} ";
            }

            if (joined.Length == 10 && IsGroupedAs(digits, 3, 3, 4))
            {
                return $" {joined[..3]}-{joined[3..6]}-{joined[6..]} ";
            }

            var hasWordZero = tokens.Any(token => token is "zero" or "oh" or "o");
            // "Oh one more thing." and "and oh two people called" are an exclamation, not 01 and 02.
            if (tokens is ["oh", _] &&
                char.IsLetter(input.AsSpan(match.Index + match.Length).TrimStart() is [var next, ..] ? next : '.') &&
                (StartsSentence(input, match.Index) || Regex.IsMatch(
                    input.AsSpan(0, match.Index),
                    @"(?:,|\b(?:and|but|so))\s*$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            {
                return match.Value;
            }

            return hasWordZero && joined.Length <= 6 ? " " + joined + " " : match.Value;
        });

    // A phone number's groups: each is one written block of the group's size, or that many digits said or
    // written one at a time. A number written in thousands ("1 250 000") never has this shape.
    private static bool IsGroupedAs(List<string> blocks, params ReadOnlySpan<int> groups)
    {
        var at = 0;
        foreach (var size in groups)
        {
            if (at < blocks.Count && blocks[at].Length == size)
            {
                at++;
                continue;
            }

            for (var digit = 0; digit < size; digit++)
            {
                if (at >= blocks.Count || blocks[at++].Length != 1)
                {
                    return false;
                }
            }
        }

        return at == blocks.Count;
    }

    private static string NormalizeDigitScales(string input) => Replace(
        input,
        $@"\b(?<value>\d[\d,]*)\s+(?<scale>hundred|thousand)(?:\s+(?<tail>{NumberRun}))?\b",
        match =>
        {
            var words = new List<string>
            {
                match.Groups["value"].Value,
                match.Groups["scale"].Value,
            };
            if (match.Groups["tail"].Success)
            {
                words.AddRange(SplitWords(match.Groups["tail"].Value));
            }

            return WordsToInteger(words) is long value ? FormatInteger(value) : match.Value;
        });

    private static string NormalizeRangesAndDimensions(string input)
    {
        var result = Replace(
            input,
            $@"\b(?<word>between)\s+(?<left>{NumberOrDigitRun})\s+and\s+(?<right>{NumberOrDigitRun})\b",
            match => match.Groups["left"].Value.Contains(" and ", StringComparison.OrdinalIgnoreCase) ||
                    TouchesDashedNumber(input, match) ||
                    // "between nine and 11:00 AM": the right end is a clock time.
                    input.AsSpan(match.Index + match.Length) is [':', var digit, ..] && char.IsAsciiDigit(digit)
                ? match.Value
                : TryRange(match.Groups["left"].Value, match.Groups["right"].Value, match.Groups["word"].Value + " ", "-") ??
                    match.Value);
        var beforeRanges = result;
        result = Replace(
            result,
            $@"\b(?<left>{NumberOrDigitRun})\s+(?<word>to|through)\s+(?<right>{NumberOrDigitRun})\b",
            match => TouchesDashedNumber(beforeRanges, match)
                ? match.Value
                : TryRange(
                    match.Groups["left"].Value,
                    match.Groups["right"].Value,
                    string.Empty,
                    FollowsFrom(beforeRanges, match.Index) ? $" {match.Groups["word"].Value} " : "-") ?? match.Value);
        result = Replace(
            result,
            $@"\b(?<values>{NumberOrDigitRun}(?:\s+slash\s+{NumberOrDigitRun})+)\b",
            match => TryJoinedValues(
                match.Groups["values"].Value,
                "slash",
                "/",
                groupThousands: false) ?? match.Value);
        return Replace(
            result,
            $@"\b(?<values>{NumberOrDigitRun}(?:\s+by\s+{NumberOrDigitRun})+)\b",
            match =>
            {
                var joined = TryJoinedValues(
                    match.Groups["values"].Value,
                    "by",
                    " by ",
                    groupThousands: true);
                return joined is "1 by 1" ? match.Value : joined ?? match.Value;
            });
    }

    // After "from", "to" is a change as often as a range ("upgrade from 16 to 17"), so the word stays. The
    // one word skipped covers "from version 16" and "from about 5"; the digits are the earlier groups of a
    // number such as "10 000".
    private static bool FollowsFrom(string text, int index) => Regex.IsMatch(
        text.AsSpan(0, index),
        @"\bfrom(?:\s+\p{L}+)?\s+(?:[\d,]+\s+)*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.RightToLeft);

    // A range joins two whole numbers, never a piece of a dashed one: "send 500 to 212-555-0147" stays.
    private static bool TouchesDashedNumber(string text, Match match)
    {
        var end = match.Index + match.Length;
        return (match.Index >= 2 && text[match.Index - 1] == '-' && char.IsAsciiDigit(text[match.Index - 2])) ||
            (end + 1 < text.Length && text[end] == '-' && char.IsAsciiDigit(text[end + 1]));
    }

    private static string NormalizeOrdinals(string input)
    {
        var result = Replace(
            input,
            $@"\b(?<lead>(?:(?:{NumberWordNoAndAlternation}){NumberGap})*(?:hundred|thousand|million|billion)(?:\s+and)?)\s+(?<tail>{SimpleOrdinalAlternation})\b",
            match =>
            {
                var next = Regex.Match(
                    input[(match.Index + match.Length)..],
                    @"^\s+(?<word>[\p{L}]+)",
                    RegexOptions.CultureInvariant).Groups["word"].Value;
                if (match.Groups["tail"].Value.Equals("second", StringComparison.OrdinalIgnoreCase) &&
                    DurationNouns.Contains(next))
                {
                    return match.Value;
                }

                var lead = WordsToInteger(SplitWords(match.Groups["lead"].Value));
                var tail = ParseOrdinal(match.Groups["tail"].Value);
                if (lead is null || tail is null)
                {
                    return match.Value;
                }

                var value = lead.Value + tail.Value;
                return FormatInteger(value) + OrdinalSuffix(value);
            });
        result = Replace(
            result,
            $@"\b(?<tens>{Alternation(Tens.Keys)})\s+(?<unit>first|second|third|fourth|fifth|sixth|seventh|eighth|ninth)\b",
            match =>
            {
                var next = Regex.Match(
                    input[(match.Index + match.Length)..],
                    @"^\s+(?<word>[\p{L}]+)",
                    RegexOptions.CultureInvariant).Groups["word"].Value;
                if (match.Groups["unit"].Value.Equals("second", StringComparison.OrdinalIgnoreCase) &&
                    DurationNouns.Contains(next))
                {
                    return match.Value;
                }

                var number = Tens[match.Groups["tens"].Value] + Ordinals[match.Groups["unit"].Value];
                return number + OrdinalSuffix(number);
            });
        result = Replace(
            result,
            $@"\b(?<lead>{NumberRun})\s+(?<scale>hundredth|thousandth|millionth|billionth)\b",
            match =>
            {
                var scaleWord = match.Groups["scale"].Value[..^2];
                var value = WordsToInteger(SplitWords(match.Groups["lead"].Value).Append(scaleWord));
                return value is null ? match.Value : FormatInteger(value.Value) + OrdinalSuffix(value.Value);
            });
        return Replace(
            result,
            $@"\b(?:{OrdinalAlternation})\b",
            match =>
            {
                var afterIndex = Math.Min(input.Length, match.Index + match.Length);
                var next = Regex.Match(
                    input[afterIndex..],
                    @"^\s+(?<word>[\p{L}]+)",
                    RegexOptions.CultureInvariant).Groups["word"].Value;
                if (match.Value.EndsWith(" second", StringComparison.OrdinalIgnoreCase) &&
                    DurationNouns.Contains(next))
                {
                    return match.Value;
                }

                return ParseOrdinal(match.Value) is int number && number >= 10
                    ? number + OrdinalSuffix(number)
                    : match.Value;
            });
    }

    private static string NormalizeCardinals(string input, bool shout) => Replace(
        input,
        $@"\b{NumberRun}\b",
        match =>
        {
            var words = SplitWords(match.Value);
            var value = WordsToInteger(words);
            if (value is null)
            {
                var afterFailure = input.AsSpan(match.Index + match.Length).TrimStart().ToString();
                var nextAfterFailure = Regex.Match(
                    afterFailure,
                    @"^[\p{L}]+",
                    RegexOptions.CultureInvariant).Value;
                if (words.Count >= 2 && Units.TryGetValue(words[^1], out var dosage) &&
                    dosage is >= 1 and < 10 && UnitNouns.Contains(nextAfterFailure))
                {
                    return string.Join(' ', words.Take(words.Count - 1)) + " " + dosage;
                }

                return match.Value;
            }

            var after = input.AsSpan(match.Index + match.Length).TrimStart();
            var next = Regex.Match(after.ToString(), @"^[\p{L}]+", RegexOptions.CultureInvariant).Value;
            var rawWords = Regex.Matches(match.Value, @"[\p{L}]+", RegexOptions.CultureInvariant)
                .Select(rawMatch => rawMatch.Value)
                .ToArray();
            var capitalizedWords = rawWords.Count(word => word.Length > 0 && char.IsUpper(word[0]));
            var runAllCaps = rawWords.Length > 0 && rawWords.All(word => string.Equals(
                word,
                word.ToUpperInvariant(),
                StringComparison.Ordinal));
            var before = input.AsSpan(0, match.Index).TrimEnd();
            var sentenceInitial = before.Length == 0 || ".!?\n\"'([".Contains(before[^1]);
            var nextAllCaps = next.Length > 0 && string.Equals(
                next,
                next.ToUpperInvariant(),
                StringComparison.Ordinal);
            if (runAllCaps && !shout && nextAllCaps)
            {
                return match.Value;
            }

            if (!runAllCaps &&
                (capitalizedWords > 1 ||
                capitalizedWords == 1 && rawWords.Length == 1 && next.Length > 0 && char.IsUpper(next[0]) ||
                capitalizedWords > 0 && !sentenceInitial))
            {
                return match.Value;
            }

            var afterText = after.ToString();
            if (afterText.Length > 1 && afterText[0] == '-' && char.IsUpper(afterText[1]))
            {
                return match.Value;
            }

            if (afterText.StartsWith('-') &&
                Regex.IsMatch(
                    afterText,
                    $@"^-(?:{NumberWordNoAndAlternation}|{OrdinalAlternation})\b",
                    RegexOptions.CultureInvariant))
            {
                return match.Value;
            }

            var force = UnitNouns.Contains(next) ||
                Regex.IsMatch(
                    afterText,
                    @"^(?:square|cubic)\s+[\p{L}]+\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
                UnitNouns.Contains(Regex.Match(
                    afterText,
                    @"^(?:square|cubic)\s+(?<unit>[\p{L}]+)\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Groups["unit"].Value) ||
                AgePeriods.Contains(next) && Regex.IsMatch(afterText, @"^[\p{L}]+\s+old\b", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(afterText, @"^-(?:year|month|week|day)s?-old\b", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(
                    afterText,
                    @"^-(?:mile|foot|feet|inch|yard|pound|ounce|kilogram|gram|meter|metre|liter|litre|gallon|cup|degree)s?\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return value >= 10 || force ? FormatInteger(value.Value) : match.Value;
        });

    private static string ApplyPunctuation(
        string input,
        bool enabled,
        bool spokenSymbols = false,
        bool englishPeriodWord = true)
    {
        var result = input;
        var joinerGap = enabled && spokenSymbols && !input.Contains(JoinerGapCharacter, StringComparison.Ordinal);
        if (enabled)
        {
            result = ReconcileEnglishRecognizerMarks(result, englishPeriodWord);
            if (spokenSymbols)
            {
                result = ApplyEnglishSymbolCommands(result, joinerGap, periodWord: englishPeriodWord);
            }

            // A spoken break after a finished sentence takes the engine's own mark after it, so
            // "there. New line. World" does not end in two full stops. Ref: macOS #3041, #4149.
            // At the start of a take there is no sentence before it, and the mark is as stray there. Ref: #770.
            const string AfterSentenceEnd =
                @"(?:^[ \t]*|(?<=[.!?\u2026][\u201d\u2019""')\]}\u00bb]{0,3})[ \t]+|(?<=[.!?\u2026][\u201d\u2019""')\]}\u00bb]{0,3}[\r\n]))";
            // Nothing follows a break that ends the take, so the engine's mark after it goes too: left, the
            // spacing before punctuation below would join it to the word and remove the break. Ref: #770.
            const string LastMark = @"(?:[.,](?=[ \t]*$))?";
            var replacements = new List<(string Pattern, string Value)>(11)
            {
                (AfterSentenceEnd + @"new paragraph\b[.,]?[ \t]*", "\n\n"),
                (AfterSentenceEnd + @"new line\b[.,]?[ \t]*", "\n"),
                // The spaces beside the words go with them, so no line starts or ends with one. Ref: macOS #4149.
                (@"[ \t]*\bnew paragraph\b" + LastMark + @"[ \t]*", "\n\n"),
                (@"[ \t]*\bnew line\b" + LastMark + @"[ \t]*", "\n"),
                (@"\s+comma\b", ","),
            };
            if (englishPeriodWord)
            {
                replacements.Add((@"\s+period\b", "."));
            }

            replacements.Add((@"\s+full stop\b", "."));
            replacements.Add((@"\s+question mark\b", "?"));
            replacements.Add((@"\s+exclamation (?:mark|point)\b", "!"));
            replacements.Add((@"\s+colon\b", ":"));
            replacements.Add((@"\s+semicolon\b", ";"));
            foreach (var replacement in replacements)
            {
                result = Replace(result, replacement.Pattern, _ => replacement.Value);
            }
        }

        if (spokenSymbols)
        {
            result = ApplyJoinerCommands(result, enabled, joinerGap);
        }

        // The capital after a sentence end, but not after "a.m.", "etc." or "...", and not on "iPhone". Ref: #657.
        return Replace(
            result,
            @"([.!?]\s+)([a-z])(?!\p{L}*\p{Lu})",
            match => match.Value[0] == '.' && IsDotThatEndsNoSentence(result[..match.Index])
                ? match.Value
                : match.Groups[1].Value + match.Groups[2].Value.ToUpperInvariant(),
            ignoreCase: false);
    }

    private static bool IsDotThatEndsNoSentence(string before) =>
        before.EndsWith('.') || IsProtectedDotToken(PrecedingToken(before));

    internal static string ReconcileEnglishRecognizerMarks(string text, bool englishPeriodWord = true)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var merged = MergeRepeatedCommands(text, englishPeriodWord);
        return AbsorbRecognizerMarks(merged, englishPeriodWord);
    }

    internal static string MergeRepeatedCommands(string text, bool englishPeriodWord = true)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var primaryRegex = englishPeriodWord ? PrimaryCommandRegex() : PrimaryCommandWithoutPeriodRegex();
        var nextRegex = englishPeriodWord ? NextRepeatedCommandRegex() : NextRepeatedCommandWithoutPeriodRegex();
        var matches = primaryRegex.Matches(text);
        if (matches.Count == 0)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        var cursor = 0;

        foreach (Match match in matches)
        {
            var start = match.Index;
            if (start < cursor)
            {
                continue;
            }

            var end = match.Index + match.Length;
            var key = CommandKey(match.Groups[1].Value);

            while (end < text.Length)
            {
                var nextMatch = nextRegex.Match(text, end);
                if (nextMatch.Success && nextMatch.Index == end && CommandKey(nextMatch.Groups[1].Value) == key)
                {
                    end += nextMatch.Length;
                }
                else
                {
                    break;
                }
            }

            if (end > match.Index + match.Length)
            {
                sb.Append(text, cursor, (match.Index + match.Length) - cursor);
                cursor = end;
            }
        }

        if (cursor == 0)
        {
            return text;
        }

        sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    internal static string AbsorbRecognizerMarks(string text, bool englishPeriodWord = true)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var t = ApplyR1(text, englishPeriodWord);
        var r2 = englishPeriodWord ? R2Regex() : R2WithoutPeriodRegex();
        var r3Marks = englishPeriodWord ? R3MarksBreakRegex() : R3MarksBreakWithoutPeriodRegex();
        t = r2.Replace(t, match => match.Groups[1].Value);
        t = r3Marks.Replace(t, match => match.Groups[1].Value);
        t = R3PauseBreakRegex().Replace(t, match => match.Groups[1].Value);
        return t;
    }

    private static string ApplyR1(string text, bool englishPeriodWord = true)
    {
        var r1 = englishPeriodWord ? R1Regex() : R1WithoutPeriodRegex();
        return r1.Replace(text, match =>
        {
            var mark = match.Groups[1].Value;
            var command = match.Groups[2].Value;

            if (mark == "." && !IsPeriodCommand(command, englishPeriodWord))
            {
                var prefix = text[..match.Index];
                if (IsProtectedDotToken(PrecedingToken(prefix), digitIsOrdinal: false, language: "en"))
                {
                    return match.Value;
                }
            }

            return string.Empty;
        });
    }

    private static bool IsPeriodCommand(string phrase, bool englishPeriodWord = true)
    {
        var key = CommandKey(phrase);
        return englishPeriodWord ? key is "period" or "full stop" : key == "full stop";
    }

    private static string CommandKey(string phrase) =>
        WhitespaceRunRegex().Replace(phrase.ToLowerInvariant().Replace('\u2019', '\''), " ").Trim();

    private static string PrecedingToken(string prefix)
    {
        var end = prefix.TrimEnd();
        if (string.IsNullOrEmpty(end))
        {
            return string.Empty;
        }

        var lastSpace = end.AsSpan().LastIndexOfAny(WordBreakSpaces);
        return lastSpace >= 0 ? end[(lastSpace + 1)..] : end;
    }

    private static bool IsProtectedDotToken(string token, bool digitIsOrdinal = false, string language = "en")
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var last = token[^1];
        if (char.IsAsciiDigit(last) || char.IsDigit(last))
        {
            return digitIsOrdinal;
        }

        var start = 0;
        while (start < token.Length && !char.IsLetterOrDigit(token[start]))
        {
            start++;
        }

        if (start >= token.Length)
        {
            return false;
        }

        var trimmed = token[start..];
        var key = trimmed.ToLowerInvariant();
        if (CommonDotAbbreviations.Contains(key))
        {
            return true;
        }

        if (LanguageDotAbbreviations.TryGetValue(language, out var set) && set.Contains(key))
        {
            return true;
        }

        if (SingleInitialRegex().IsMatch(trimmed))
        {
            return true;
        }

        if (DottedInitialismRegex().IsMatch(trimmed))
        {
            return true;
        }

        return false;
    }

    private static string KeepMagnitude(string input) => Replace(
        input,
        @"(?<currency>\$)?(?<number>\d{1,3}(?:,\d{3})+)\b(?!\.\d)(?!,\d)",
        match =>
        {
            if (!long.TryParse(
                match.Groups["number"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var number))
            {
                return match.Value;
            }

            foreach (var (name, scale) in new[]
            {
                ("trillion", 1_000_000_000_000L),
                ("billion", 1_000_000_000L),
                ("million", 1_000_000L),
            })
            {
                if (number < scale || number % (scale / 1_000) != 0)
                {
                    continue;
                }

                var coefficient = (decimal)number / scale;
                if (coefficient >= 1_000)
                {
                    continue;
                }

                return match.Groups["currency"].Value +
                    coefficient.ToString("0.###", CultureInfo.InvariantCulture) + " " + name;
            }

            return match.Value;
        },
        ignoreCase: false);

    private static int? ParseOrdinal(string value)
    {
        var words = SplitWords(value);
        if (words.Count == 1)
        {
            return Ordinals.TryGetValue(words[0], out var ordinal) ? ordinal : null;
        }

        if (words.Count == 2 && Tens.TryGetValue(words[0], out var tens) &&
            Ordinals.TryGetValue(words[1], out var unit) && unit < 10)
        {
            return checked((int)(tens + unit));
        }

        return null;
    }

    private static long? ParseYear(IReadOnlyList<string> source)
    {
        var words = source.Select(word => word.Equals("o", StringComparison.OrdinalIgnoreCase) ? "oh" : word).ToArray();
        if (words.Any(word => word is "thousand" or "hundred"))
        {
            return WordsToInteger(words);
        }

        if (words.Length == 3 && words[1] == "oh" &&
            WordsToInteger([words[0]]) is long first &&
            WordsToInteger([words[2]]) is long last)
        {
            return first * 100 + last;
        }

        for (var split = 1; split < words.Length; split++)
        {
            var left = WordsToInteger(words[..split]);
            var right = WordsToInteger(words[split..]);
            if (left is >= 10 and <= 99 && right is >= 10 and <= 99)
            {
                return left * 100 + right;
            }
        }

        return WordsToInteger(words);
    }

    // An end the engine already wrote in digits stays as written, so a year gets no comma ("1920-1995").
    private static string? TryRange(string leftText, string rightText, string prefix, string join)
    {
        var left = WordsToInteger(SplitWords(leftText));
        var right = WordsToInteger(SplitWords(rightText));
        static string Write(string text, long value) =>
            text.All(c => char.IsAsciiDigit(c) || c == ',') ? text : FormatInteger(value);
        return left is not null && right is not null
            ? $"{prefix}{Write(leftText, left.Value)}{join}{Write(rightText, right.Value)}"
            : null;
    }

    private static string? TryJoinedValues(
        string value,
        string separatorWord,
        string outputSeparator,
        bool groupThousands)
    {
        var parts = Regex.Split(
            value,
            $@"\s+{Regex.Escape(separatorWord)}\s+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var values = parts.Select(part => WordsToInteger(SplitWords(part))).ToArray();
        return values.All(item => item is not null)
            ? string.Join(
                outputSeparator,
                values.Select(item => groupThousands
                    ? FormatInteger(item!.Value)
                    : item!.Value.ToString(CultureInfo.InvariantCulture)))
            : null;
    }

    private static string Protect(string input, string pattern, List<string> protectedSpans) =>
        Replace(input, pattern, match =>
        {
            var placeholder = Placeholder(protectedSpans.Count);
            protectedSpans.Add(match.Value);
            return placeholder;
        });

    private static string ProtectValue(string value, List<string> protectedSpans)
    {
        var placeholder = Placeholder(protectedSpans.Count);
        protectedSpans.Add(value);
        return placeholder;
    }

    private static string Placeholder(int index) => $"\uE000{index}\uE001";

    private static List<string> SplitWords(string value) => Regex
        .Matches(value.ToLowerInvariant(), @"[a-z]+|\d[\d,]*", RegexOptions.CultureInvariant)
        .Select(match => match.Value)
        .ToList();

    private static string Alternation(IEnumerable<string> values) => string.Join(
        '|',
        values.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(value => value.Length)
            .ThenBy(value => value, StringComparer.Ordinal)
            .Select(Regex.Escape));

    private static string FormatInteger(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string OrdinalSuffix(long value)
    {
        var lastTwo = Math.Abs(value) % 100;
        if (lastTwo is >= 11 and <= 13)
        {
            return "th";
        }

        return (Math.Abs(value) % 10) switch
        {
            1 => "st",
            2 => "nd",
            3 => "rd",
            _ => "th",
        };
    }

    private static string Replace(
        string input,
        string pattern,
        MatchEvaluator evaluator,
        bool ignoreCase = true) => Compiled(pattern, ignoreCase).Replace(input, evaluator);

    // EVERY PATTERN IS BUILT ONCE, AND BUILT NON-BACKTRACKING WHEREVER THE ENGINE ALLOWS IT.
    //
    // The cost that opened #91 was never one pattern: a run of spoken numbers is re-derived from
    // every starting position by every pattern that begins with a number run, and a backtracking
    // engine pays that quadratically to FAIL, which is the common case because most text is not a
    // number. Atomic grouping was measured and left the exponent alone, because it removes retries
    // inside the run and not the re-scan of the run per position. The non-backtracking engine
    // guarantees linear time in the input; the same alternations then cost what they read.
    //
    // It refuses lookarounds, backreferences and atomic groups by throwing at construction, so a
    // pattern that uses one is built the ordinary way and keeps the timeout as its guard. The choice
    // is made once per pattern and remembered; the static Regex cache holds fifteen entries and this
    // file has more patterns than that, so it was re-parsing them on every dictation.
    private static readonly ConcurrentDictionary<(string Pattern, bool IgnoreCase), Regex> Patterns = new();

    private static Regex Compiled(string pattern, bool ignoreCase) =>
        Patterns.GetOrAdd((pattern, ignoreCase), static key =>
        {
            var options = RegexOptions.CultureInvariant |
                (key.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
            if (!RequiresBacktrackingEngine(key.Pattern))
            {
                try
                {
                    return new Regex(key.Pattern, options | RegexOptions.NonBacktracking, RegexTimeout);
                }
                catch (NotSupportedException)
                {
                }
            }

            return new Regex(key.Pattern, options, RegexTimeout);
        });

    private static bool RequiresBacktrackingEngine(string pattern) =>
        pattern.Contains("(?<=", StringComparison.Ordinal) ||
        pattern.Contains("(?<!", StringComparison.Ordinal) ||
        pattern.Contains("(?!", StringComparison.Ordinal) ||
        pattern.Contains("(?=", StringComparison.Ordinal) ||
        pattern.Contains("(?>", StringComparison.Ordinal) ||
        pattern.Contains("(?i:", StringComparison.Ordinal);

    /// <summary>The patterns that still run on the backtracking engine, for the test that keeps that list short.</summary>
    // BUILDING THE NON-BACKTRACKING PATTERNS COSTS ~257 ms, PAID ONCE PER PROCESS ON THE FIRST CALL.
    // That construction must never fall inside the pipeline's 500 ms ITN stage: on a loaded CI runner
    // it crossed the timeout, the stage returned un-normalised text, and the macOS parity oracle
    // mismatched. Worse for a user, their first dictation on a busy machine could lose ITN the same
    // way. So the pipeline calls this from its constructor, which runs off every timed path and off
    // the hotkey path, and the Lazy makes a second pipeline free. Ref: #91, #112.
    private static readonly Lazy<bool> WarmOnce = new(() =>
    {
        RunWarmPasses(
            () => _ = Normalize(WarmRepresentative),
            () => _ = Normalize(WarmCodesRepresentative),
            () => _ = Normalize(WarmSpokenPunctuationRepresentative, spokenPunctuation: true, spokenSymbols: true, out _),
            () => _ = NormalizeLanguageNeutral(WarmNeutralRepresentative));
        return true;
    }, LazyThreadSafetyMode.PublicationOnly);

    private const int WarmAttempts = 3;

    /// <summary>
    /// Runs each warm-up pass, retrying one that hits the pattern time limit and then leaving it.
    /// </summary>
    /// <remarks>
    /// Warming is only ever a saving, and it runs while the app is being constructed: a thread stalled
    /// for longer than <see cref="RegexTimeout"/> on a busy PC must not stop the app from opening. The
    /// patterns a timed-out pass built are kept, so a retry gets further, and whatever is still cold is
    /// paid for by the first dictation.
    /// </remarks>
    internal static void RunWarmPasses(params Action[] passes)
    {
        foreach (var pass in passes)
        {
            for (var attempt = 0; attempt < WarmAttempts; attempt++)
            {
                try
                {
                    pass();
                    break;
                }
                catch (RegexMatchTimeoutException)
                {
                }
            }
        }
    }

    private const string WarmRepresentative =
        "one point five dollars and two cents at half past three on the fourth of july nineteen ninety nine version two point five point zero";

    private const string WarmCodesRepresentative =
        "Python three point twelve GPT dash four twenty twenty six dash nine dash six localhost colon three thousand https colon slash slash www dot example dot com slash help";

    private const string WarmSpokenPunctuationRepresentative =
        WarmRepresentative + " Mr. comma J. comma U.S. comma hello. comma, comma period. period new line. wait, new paragraph. open paren alpha close paren slash beta";

    private const string WarmNeutralRepresentative =
        "hans at beispiel punkt de www punto ejemplo punto es localhost dos puntos 3000 2 Punkt 5 Punkt 0";

    /// <summary>Builds the patterns once, so no later call pays construction inside a timed stage. Never fails on the time limit.</summary>
    public static void Warm() => _ = WarmOnce.Value;

    internal static IReadOnlyList<string> BacktrackingPatterns()
    {
        Warm();
        return Patterns
            .Where(pair => (pair.Value.Options & RegexOptions.NonBacktracking) == 0)
            .Select(pair => pair.Key.Pattern)
            .OrderBy(pattern => pattern, StringComparer.Ordinal)
            .ToArray();
    }
}
