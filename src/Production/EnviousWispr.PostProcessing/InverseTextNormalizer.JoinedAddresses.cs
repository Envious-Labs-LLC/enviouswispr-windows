using System.Text.RegularExpressions;

namespace EnviousWispr.PostProcessing;

/// <summary>
/// "priya at northwind.com", a spoken email whose website part already has its dot, is written as an address on
/// the English route, as in the macOS app (`joinedAddresses`). The shape alone cannot tell an address from a
/// sentence about a website, so an ordered list of checks decides and the first one that answers wins. The order
/// is part of the behaviour: moving a check changes what joins. Ref: #734.
/// </summary>
public static partial class InverseTextNormalizer
{
    // Words after which the next word is a thing, not a mailbox ("is there storage at gmail.com").
    private static readonly HashSet<string> Determiners = WordSet(
        "a an the this that these those my your our his her its their any every each some no another " +
        "there more less most free enough extra");

    private static readonly HashSet<string> PersonWords = WordSet("""
        met meet meeting saw see seeing with from know knows knew interviewed hired ask asked tell told
        give gave remind pay paid call called visit visited join joined joining by work worked
        """);

    private static readonly HashSet<string> SymbolWords = WordSet(
        "dot dash hyphen underscore plus minus point period slash dat punkt punto ponto punt kropka");

    private static readonly HashSet<string> NumberWordsBeforeName = WordSet("""
        zero oh eleven twelve thirteen fourteen fifteen sixteen seventeen eighteen nineteen twenty
        thirty forty fifty sixty seventy eighty ninety hundred thousand
        """);

    private static readonly HashSet<string> DayWords = WordSet("""
        monday tuesday wednesday thursday friday saturday sunday january february march april june july
        august september october november december tonight tomorrow yesterday midnight noon
        """);

    // Departments. Everyday words in a sentence, so they count only when the phrase stands alone.
    private static readonly HashSet<string> DepartmentWords = WordSet("""
        service marketing management privacy security legal finance media events editor admissions
        training recruitment booking bookings reservations commercial
        """);

    // Mailboxes a system writes from.
    private static readonly HashSet<string> SystemMailboxWords = WordSet("noreply no-reply webmaster postmaster");

    private static readonly HashSet<string> SayWords = WordSet("say says said saying");

    private static readonly HashSet<string> Prepositions = WordSet("""
        about across against among around before behind between by for in into inside near of on onto
        over than through to toward towards under versus vs within
        """);

    // "Watch the movie Inception at ..." is about a work. The macOS rule has no such list.
    private static readonly HashSet<string> WorkNouns = WordSet(
        "movie film novel show series song album game episode documentary video podcast trailer");

    // File endings that are not a mailbox, beside the ones every address rule refuses.
    private static readonly HashSet<string> MoreFileSuffixes = WordSet("ppt pptx jpeg gif mp3 mp4 mov dmg htm log exe pkg env local");

    private const string PreviousWordTrim = ".,;:!?\"()“”";

    private static string? joinedAddressPattern;

    private static string JoinedAddressPattern => joinedAddressPattern ??=
        @"(?<![\p{L}\p{N}_.@+'’/-])(?<name>[\p{L}\p{N}][\p{L}\p{N}_+-]*(?:" +
        // Not "the underscores at": a plural is one word, never "underscore" and the letter s.
        @"(?:\.|\s+(?:dot\s+|underscore(?!s(?![\p{L}\p{N}_]))\s*))" +
        @"[\p{L}\p{N}][\p{L}\p{N}_+-]*){0,5})(?<comma>,?)\s+at(?<rate>\s+the\s+rate(?:\s+of)?)?" +
        @"(?:(?<=rate)\s*|\s+)(?<host>(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+(?:" + Alternation(JoinedAddressEndings) +
        @"))(?![\p{L}\p{N}_@-]|\.[\p{L}\p{N}_])";

    /// <param name="input">The text, on the English route.</param>
    /// <param name="words">The ordinary-word list. Without it the word before "at" counts as ordinary.</param>
    internal static string JoinedAddresses(string input, Lazy<HashSet<string>?> words, IReadOnlySet<string> saved)
    {
        // Most dictations name no website: a cheap search spares them the pattern below.
        if (!Compiled(@"\sat(?:\s+the\s+rate(?:\s+of)?)?\s*[a-z0-9-]+\.[a-z0-9]", ignoreCase: true).IsMatch(input))
        {
            return input;
        }

        var output = new System.Text.StringBuilder();
        var copied = 0;
        var previousJoinEnd = -1;
        foreach (Match match in Compiled(JoinedAddressPattern, ignoreCase: true).Matches(input))
        {
            if (!Joins(input, match, previousJoinEnd, words, saved))
            {
                continue;
            }

            var address = WrittenName(match.Groups["name"].Value) + "@" + match.Groups["host"].Value;
            output.Append(input, copied, match.Index - copied).Append(address.ToLowerInvariant());
            copied = previousJoinEnd = match.Index + match.Length;
        }

        return copied == 0 ? input : output.Append(input, copied, input.Length - copied).ToString();
    }

    // A spoken "underscore" or "dot" between name labels, written.
    private static string WrittenName(string raw) => !raw.Any(char.IsWhiteSpace)
        ? raw
        : Replace(Replace(raw, @"\s+underscore\s*", _ => "_"), @"\s+dot\s+", _ => ".");

    // A www. or glued "therate" host, a path, query or port, an apostrophe, or a further spoken "slash", "dot" or
    // "underscore": the text is not a whole address.
    private static bool RefusesJoinedHost(string host, string tail)
    {
        var label = host[..host.IndexOf('.', StringComparison.Ordinal)];
        return label.Equals("www", StringComparison.OrdinalIgnoreCase) ||
            label.StartsWith("therate", StringComparison.OrdinalIgnoreCase) ||
            Compiled(@"\A(?:/|\?[\w%/&=#-]|#[\w%/!?&=-]|:[\w/]|['’]\w|\s+slash\s+\w|\s+(?:dot|underscore)\s+\w)", ignoreCase: true)
                .IsMatch(tail);
    }

    private static bool Joins(
        string text, Match match, int previousJoinEnd, Lazy<HashSet<string>?> words, IReadOnlySet<string> saved)
    {
        var start = match.Index;
        var end = start + match.Length;
        var raw = match.Groups["name"].Value;
        var host = match.Groups["host"].Value.ToLowerInvariant();
        var labels = host.Split('.');
        var tail = text.Substring(end, Math.Min(30, text.Length - end));
        var name = WrittenName(raw);
        var lower = name.ToLowerInvariant();

        // The word before the name, and the one before that.
        var previousRange = WordEndingBefore(text, start);
        var secondRange = previousRange is var (from, _) ? WordEndingBefore(text, from) : null;
        var previousToken = previousRange is var (at, length) ? text.Substring(at, length) : string.Empty;
        var previous = previousToken.ToLowerInvariant().Trim(PreviousWordTrim.ToCharArray());
        var secondLast = secondRange is var (second, secondLength) ? text.Substring(second, secondLength) : null;

        // A host that is not a whole address.
        if (RefusesJoinedHost(host, tail))
        {
            return false;
        }

        // A saved address, unless it is the end of a longer one ("john dash rose at", "12 rose at").
        if (saved.Contains(lower + "@" + host))
        {
            return !IsPartOfAMailbox(previous);
        }

        // A comma after the name, or a function word where the host should be.
        if (match.Groups["comma"].Length > 0 || ProseHostWords.Contains(labels[0]))
        {
            return false;
        }

        var broke = previousToken.Length == 0 || ".!?:;,\u2013\u2014-".Contains(previousToken[^1], StringComparison.Ordinal);

        // "Do you want more? dad77 at gmail.com": a new sentence is not the thing the word counts.
        var followsDeterminer = !broke && Determiners.Contains(previous);
        var nothingFollows = !tail.Any(static c => char.IsLetterOrDigit(c) || c == '_');

        // Read only by the checks that need it: it is the slow part.
        bool? cue = null;
        bool HasCue() => cue ??= AddressCueStands(text, start, previousJoinEnd);
        bool IsOrdinary(string word) => words.Value is not { } list || OrdinaryEnglishWords.Contains(list, word);

        if (match.Groups["rate"].Success && !HasCue())
        {
            return false;
        }

        // Half a name: the name began before what was matched.
        if (lower.Length == 1 || SymbolWords.Contains(previous) || NumberWordsBeforeName.Contains(previous) ||
            (previous.Length == 1 && previous is not ("a" or "i" or "-" or "&") && !HasCue()) ||
            (previous.Length > 0 && previous.All(char.IsDigit)) ||
            (NameParticles.Contains(previous) && !FunctionWords.Contains(previous)))
        {
            return false;
        }

        if (previous.Length > 0 && !broke && !HasCue())
        {
            // Two capitals in a row are a full name, but not when the first one opens a sentence, unless the
            // dictation is only that ("Charlie Brown at gmail.com").
            var capitalMeansName = secondLast is null ? nothingFollows : !".!?:;".Contains(secondLast[^1], StringComparison.Ordinal);
            var isCapitalisedPair = capitalMeansName && char.IsUpper(previousToken[0]) && char.IsUpper(raw[0]);

            // "Will" and "May" are names too ("ask Will Smith at gmail.com").
            if ((!FunctionWords.Contains(previous) || (NamesAfterCue.Contains(previous) && isCapitalisedPair)) &&
                (FirstNames.Contains(previous) || !IsOrdinary(previous) || isCapitalisedPair))
            {
                return false;
            }

            // The cue stands before the rest of the name ("my email is grace hope smith at").
            var extra = previousRange;
            for (var step = 0; step < 3 && extra is var (earlier, earlierLength); step++)
            {
                var word = text.Substring(earlier, earlierLength).ToLowerInvariant();
                if (char.IsPunctuation(word[^1]) || (FunctionWords.Contains(word) && !NamesAfterCue.Contains(word)))
                {
                    break;
                }

                if (AddressCueStands(text, earlier))
                {
                    return false;
                }

                extra = WordEndingBefore(text, earlier);
            }
        }

        // Not a name: a function or number word, a day with no cue, a version, a clock form or a file.
        if ((FunctionWords.Contains(lower) && !(NamesAfterCue.Contains(lower) && HasCue())) ||
            NumberWordsBeforeName.Contains(lower) || (DayWords.Contains(lower) && !HasCue()) || IsFileOrVersionName(lower))
        {
            return false;
        }

        // With no cue, the site's own name ("Kubernetes at kubernetes.io").
        if (string.Concat(lower.Where(static c => char.IsLetterOrDigit(c) || c == '_')) ==
                labels[0].Replace("-", string.Empty, StringComparison.Ordinal) && !HasCue())
        {
            return false;
        }

        // A written shape, then an address cue.
        if (name.Contains('.') || name.Contains('_'))
        {
            // "download my.notes at ..." asks for a thing at a website.
            return HasCue() || !WebVerbs.Contains(previous);
        }

        if (HasCue())
        {
            return !NotMailboxWords.Contains(lower);
        }

        // A host with more labels than a company's own.
        if (labels.Length != (TwoLabelEndings.Contains(string.Join('.', labels.TakeLast(2))) ? 3 : 2))
        {
            return false;
        }

        var isOrdinaryName = IsOrdinary(lower);

        // The whole dictation is this phrase. An ordinary word needs a reason to be a mailbox.
        if (previousRange is null && nothingFollows)
        {
            return !NotMailboxWords.Contains(lower) && !WebVerbs.Contains(lower) &&
                (!isOrdinaryName || MailboxNames.Contains(lower) || SystemMailboxWords.Contains(lower) ||
                 DepartmentWords.Contains(lower) || FirstNames.Contains(lower) ||
                 (PersonalMailHosts.Contains(host) && !IsVerbForm(lower)));
        }

        // A second "at" before the name.
        if (previous == "at" && (MailboxNames.Contains(lower) || !isOrdinaryName))
        {
            return true;
        }

        if (lower == "hello")
        {
            return !(SayWords.Contains(previous) || (secondLast is not null && SayWords.Contains(secondLast)));
        }

        // Letters then digits.
        if (!followsDeterminer && Compiled(@"\A[a-z]{2,}[a-z_]*\d{1,4}\z", ignoreCase: false).IsMatch(lower) &&
            !Compiled("[A-Z]{2}", ignoreCase: false).IsMatch(name))
        {
            return true;
        }

        if (SystemMailboxWords.Contains(lower))
        {
            return !followsDeterminer;
        }

        // A sentence about a person.
        if (PersonWords.Contains(previous) ||
            (previous is "is" or "was" or "are" or "were" &&
             (secondLast is null || ".!?".Contains(secondLast[^1], StringComparison.Ordinal))))
        {
            return false;
        }

        if (PersonalMailHosts.Contains(host))
        {
            // "I applied at gmail.com" is what somebody did.
            return !(followsDeterminer || NotMailboxWords.Contains(lower) || WebVerbs.Contains(lower) ||
                MailboxNames.Contains(lower) || IsVerbForm(lower));
        }

        // Not an ordinary word. Otherwise it stays as said.
        return !name.Contains('-') && !isOrdinaryName && !followsDeterminer && !WebVerbs.Contains(previous) &&
            !Prepositions.Contains(previous) && !WorkNouns.Contains(previous) && name.Count(char.IsAsciiLetterUpper) < 2;
    }

    // A file name ("report.pdf"), a version or a clock form. `name` is lower-case.
    private static bool IsFileOrVersionName(string name)
    {
        var dot = name.LastIndexOf('.');
        var suffix = name[(dot + 1)..];
        return (dot >= 0 && (DottedNameRefusedSuffixes.Contains(suffix) || MoreFileSuffixes.Contains(suffix))) ||
            (name.Any(static c => char.IsDigit(c) || c == '.') &&
             Compiled(@"\A(?:v?\d+(?:\.\d+)*|(?:[a-z]\.)+[a-z])\z", ignoreCase: true).IsMatch(name));
    }
}
