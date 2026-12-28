using System.Globalization;
using System.Text;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>The languages that have a word list. Any other language is never laid out.</summary>
public enum EmailLanguage
{
    English,
    German,
    French,
    Spanish,
}

/// <param name="Text">The email with its greeting and sign-off on their own lines.</param>
/// <param name="HasSignOff">This text got its sign-off lines from us, so the email is finished.</param>
public sealed record EmailLayout(string Text, bool HasSignOff);

/// <summary>
/// Puts a spoken greeting and a spoken sign-off of an email on their own lines. Port of the macOS
/// <c>EmailEnvelope</c>; the two keep the same word lists and the same answers.
/// </summary>
/// <remarks>
/// It never adds, drops or reorders a word. It changes white space, the punctuation at the two joins,
/// and the first letter of the body and of the sign-off, which now start a line. When a greeting or a
/// sign-off is not certain, that end of the text stays as it was. A sign-off is certain when it is a
/// sentence of its own. AI cleanup often glues it to the last sentence ("before Friday thanks Owen"),
/// so a glued one counts too, unless the words before it make it part of the sentence ("tell them
/// thanks"). A greeting ends with a mark or is followed by words that open a message.
/// Behaviour contract: the macOS <c>docs/eval-policy/POLICY-EMAIL-v1.md</c> E1 to E4.
/// </remarks>
public static partial class EmailEnvelope
{
    private const string Marks = ",.!:";

    /// <summary>A bare code or a regional one ("en-GB"). False for a language with no word list.</summary>
    public static bool TryLanguage(string? code, out EmailLanguage language)
    {
        language = default;
        var parts = code?.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (parts is not { Length: > 0 })
        {
            return false;
        }

        var found = parts[0].ToLowerInvariant() switch
        {
            "en" => (EmailLanguage?)EmailLanguage.English,
            "de" => EmailLanguage.German,
            "fr" => EmailLanguage.French,
            "es" => EmailLanguage.Spanish,
            _ => null,
        };
        language = found ?? default;
        return found is not null;
    }

    /// <summary>
    /// Null when the text has nothing to lay out. <paramref name="startsLine"/> and
    /// <paramref name="endsLine"/> say whether the text goes in at the start and the end of a line: a
    /// greeting or a sign-off in the middle of a line is part of what is already written there.
    /// </summary>
    public static EmailLayout? Layout(string text, EmailLanguage language, bool startsLine = true, bool endsLine = true)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = Phrases.Of(language);
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        var body = trimmed;
        var greeted = startsLine ? FindGreeting(body, words) : null;
        var greeting = greeted is { IsAlreadySet: true } ? null : greeted;
        if (greeting is not null)
        {
            body = greeting.Rest;
        }

        var signOff = endsLine
            ? FindSignOff(body, new Reader(greeted is not null, greeted?.Name ?? Addressee(body, words)), words)
            : null;
        if (signOff is not null)
        {
            body = signOff.Before;
        }

        if ((greeting is null && signOff is null) || !body.Any(IsLetter))
        {
            return null;
        }

        var result = new StringBuilder();
        if (greeting is not null)
        {
            result.Append(greeting.Line).Append("\n\n");
            result.Append(words.LowercasesAfterGreeting && greeting.Line.EndsWith(',') ? body : Capitalized(body));
        }
        else
        {
            result.Append(body);
        }

        if (signOff is not null)
        {
            result.Append("\n\n").Append(signOff.Lines);
        }

        var laid = result.ToString();
        if (!SameWords(trimmed, laid))
        {
            return null;
        }

        // The seam owns the white space around the text.
        var lead = text[..(text.Length - text.TrimStart().Length)];
        var tail = text[text.TrimEnd().Length..];
        return new EmailLayout(lead + laid + tail, signOff is not null);
    }

    // Greeting.

    /// <summary>
    /// The first letter after a greeting that already has its own line: AI polish writes "Hi Maria," and may start
    /// the next line in lower case. German keeps lower case after a comma. The macOS app leaves the polish as written.
    /// </summary>
    public static string CapitalizeAfterGreeting(string text, EmailLanguage language)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = Phrases.Of(language);
        var trimmed = text.TrimStart();
        if (FindGreeting(trimmed, words) is not { } greeting ||
            CountBreaks(trimmed[..^greeting.Rest.Length]) == 0 ||
            (words.LowercasesAfterGreeting && greeting.Line.EndsWith(',')))
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, text.Length - greeting.Rest.Length), Capitalized(greeting.Rest));
    }

    private sealed record Greeting(string Line, string Rest, string? Name, bool IsAlreadySet);

    private static Greeting? FindGreeting(string text, Phrases words)
    {
        var start = text.TrimStart('¡');
        foreach (var phrase in words.Greetings)
        {
            if (Matching(phrase.Text, start) is not { } after)
            {
                continue;
            }

            return ReadGreeting(phrase, after, text, words);
        }

        return null;
    }

    private static Greeting? ReadGreeting(GreetingPhrase phrase, string after, string text, Phrases words)
    {
        // `end` and every other piece below is the end of `text`, so its place is text.Length - end.Length.
        Greeting? Made(string end, string? name)
        {
            var rest = DropInline(end);
            // "Hi Maria... can you call me": never cut between two marks.
            // "Liebe Maria, lieber Tom", "Hi! Hi Tom": the greeting goes on.
            if (rest.Length == 0 || ".,!?:;…".Contains(rest[0]) ||
                words.Greetings.Any(greeting => Matching(greeting.Text, rest.TrimStart('¡')) is not null))
            {
                return null;
            }

            var line = text[..(text.Length - end.Length)];
            if (line.Length > 0 && IsLetter(line[^1]))
            {
                line += ",";
            }

            var space = rest[..(rest.Length - rest.TrimStart().Length)];
            return new Greeting(line, rest.TrimStart(), name, CountBreaks(space) > 1);
        }

        // The person or group is known. Null when the greeting may go on after `end`.
        Greeting? Closed(string end, string? name)
        {
            var next = end.Length == 0 ? string.Empty : DropInline(end[1..]);
            switch (end.Length == 0 ? '\0' : end[0])
            {
                case ',':
                    // "Maria, Tom and Priya", "à tous, et à toutes".
                    if (Matching(words.And, next) is not null)
                    {
                        return null;
                    }

                    if (NameRun(next, words) is { } second)
                    {
                        var more = DropInline(second.Rest);
                        if (more.StartsWith(','))
                        {
                            return null;
                        }

                        if (Matching(words.And, more) is { } last && NameRun(DropInline(last), words) is not null)
                        {
                            return null;
                        }
                    }

                    return Made(end[1..], name);
                case '.':
                    // "M. Dupont,", "John F. Kennedy": the stop belongs to the name.
                    var lastWord = name is null ? null : SplitSpace(name).LastOrDefault();
                    if (lastWord is { Length: 1 })
                    {
                        return null;
                    }

                    if (NameRun(next, words) is { } after2 &&
                        ((after2.Rest.Length > 0 && Marks.Contains(after2.Rest[0])) || words.OpensMessage(after2.Rest)))
                    {
                        return null;
                    }

                    return Made(end[1..], name);
                case '!' or ':':
                    return Made(end[1..], name);
                default:
                    // No pause was heard: only words that open a message make the end of the greeting clear.
                    return !phrase.NeedsMark && words.OpensMessage(end) ? Made(end, name) : null;
            }
        }

        var rest = after;
        var pausesFirst = rest.StartsWith(',');
        if (rest.Length > 0 && rest[0] != ',' && Marks.Contains(rest[0]))
        {
            // "Hi. Sorry, I missed your call": the capital only starts a sentence.
            return phrase.NeedsName ? null : Made(rest[1..], null);
        }

        if (pausesFirst)
        {
            rest = rest[1..];
        }

        rest = DropInline(rest);

        foreach (var group in words.Groups)
        {
            if (Matching(group, rest) is not { } end)
            {
                continue;
            }

            // "Hi all I need is the invoice", "Hi, team leads, the office is closed".
            return (end.Length > 0 && Marks.Contains(end[0])) || words.OpenGroups.Contains(group)
                ? Closed(end, null)
                : null;
        }

        var comma = rest.IndexOf(',', StringComparison.Ordinal);
        if (phrase.AnyAddressee && comma >= 0)
        {
            var addressee = rest[..comma];
            var count = SplitSpace(addressee).Length;
            var first = new string(addressee.TakeWhile(IsLetter).ToArray()).ToLowerInvariant();
            if (count is >= 1 and <= 5 && !words.NotNames.Contains(first) &&
                addressee.IndexOfAny(['.', '!', '?', ':', '\n']) < 0)
            {
                return Closed(rest[comma..], addressee);
            }
        }

        if (NameRun(rest, words) is not { } run)
        {
            return pausesFirst && !phrase.NeedsName ? Made(after[1..], null) : null;
        }

        // "Hi Maria and Tom,": both are greeted.
        var joined = false;
        if (Matching(words.And, DropInline(run.Rest)) is { } both && NameRun(DropInline(both), words) is { } other)
        {
            run = other;
            joined = true;
        }

        // "Hi, Oscar finished": a greeting to Oscar, or news about Oscar. "Hi Oscar Petra": one or two.
        if (!(run.Rest.Length > 0 && Marks.Contains(run.Rest[0])) && (pausesFirst || joined || run.Count > 1))
        {
            return null;
        }

        return Closed(run.Rest, rest[..(rest.Length - run.Rest.Length)]);
    }

    // Sign-off.

    private sealed record SignOff(string Before, string Lines);

    private sealed record Reader(bool IsGreeted, string? Name)
    {
        public bool IsKnown => IsGreeted || Name is not null;
    }

    /// <summary>"Selma, we will leave at eight": the email is for Selma.</summary>
    private static string? Addressee(string text, Phrases words) =>
        NameRun(text, words) is { Count: 1 } run && run.Rest.StartsWith(',')
            ? text[..(text.Length - run.Rest.Length)]
            : null;

    private static SignOff? FindSignOff(string text, Reader reader, Phrases words)
    {
        // A sign-off is short, so only the last few words can hold one.
        var starts = new List<int>();
        for (var index = text.Length - 1; index >= 0 && starts.Count < 9; index--)
        {
            if (!char.IsWhiteSpace(text[index]) && (index == 0 || char.IsWhiteSpace(text[index - 1])))
            {
                starts.Add(index);
            }
        }

        // "Send my kind regards": when "kind regards" is refused, "regards" is not tried.
        var refusedUpTo = 0;
        for (var i = starts.Count - 1; i >= 0; i--)
        {
            var start = starts[i];
            if (start < refusedUpTo)
            {
                continue;
            }

            foreach (var phrase in words.SignOffs)
            {
                if (words.Closing(phrase, text[start..]) is not { } after)
                {
                    continue;
                }

                refusedUpTo = Math.Max(refusedUpTo, text.Length - after.Length);
                if (ReadSignOff(phrase, start, after, text, reader, words) is { } signOff)
                {
                    return signOff;
                }
            }
        }

        return null;
    }

    private static SignOff? ReadSignOff(
        SignOffPhrase phrase, int start, string after, string text, Reader reader, Phrases words)
    {
        var tail = after;
        string? name = null;
        char? pauseAfter = tail.Length > 0 && ",.!".Contains(tail[0]) ? tail[0] : null;
        if (tail.Any(IsLetter))
        {
            if (pauseAfter is not null)
            {
                tail = tail[1..];
            }

            tail = tail.TrimStart();
            if (NameRun(tail, words) is not { } run || TrimInline(run.Rest) is not ("" or "." or "!" or "?"))
            {
                return null;
            }

            var signature = tail[..(tail.Length - run.Rest.Length)];
            // "Best Buy", "Love Island", "Goodbye Yellow Brick Road".
            if (pauseAfter != ',' && phrase.Kind is SignOffKind.OrdinaryWord or SignOffKind.Goodbye && run.Count > 2)
            {
                return null;
            }

            if (pauseAfter != ',' && WordsIn(signature).Any(words.Brands.Contains))
            {
                return null;
            }

            // "Hi Maria Lopez ... thanks, Maria": still speaking to Maria, not signed by her.
            if (reader.Name is { } to && SharesWord(to, signature))
            {
                return null;
            }

            // "See you tomorrow, Maria" says goodbye to Maria, unless someone else was greeted.
            if (phrase.Kind == SignOffKind.Goodbye && reader.Name is null)
            {
                return null;
            }

            name = signature;
        }
        else if (!tail.All(c => ".!,?".Contains(c) || char.IsWhiteSpace(c)) || phrase.Kind == SignOffKind.OrdinaryWord)
        {
            return null;
        }

        var lead = text[..start];
        var end = lead.Length - 1;
        while (end >= 0 && char.IsWhiteSpace(lead[end]))
        {
            end--;
        }

        if (end < 0)
        {
            return null;
        }

        // Already on its own line.
        var breaks = CountBreaks(lead[end..]);
        if (breaks >= 2)
        {
            return null;
        }

        // "Thanks,\nBye": the line above is the sign-off already.
        if (breaks == 1 &&
            lead[..(end + 1)].Split(Breaks, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() is { } line &&
            SplitSpace(line).Length <= 4 &&
            words.SignOffs.Any(signOff => Matching(signOff.Text, line) is not null))
        {
            return null;
        }

        // "Tom, could you send it? Thanks, Tom", "Tom and Maria, could you": Tom is the reader.
        var sentences = lead.Split(['.', '!', '?', '…', .. Breaks], StringSplitOptions.RemoveEmptyEntries);
        if (name is not null && sentences.Any(value =>
            {
                var sentence = value.TrimStart();
                var comma = sentence.IndexOf(',', StringComparison.Ordinal);
                if (comma < 0)
                {
                    return false;
                }

                var opening = sentence[..comma];
                return SplitSpace(opening).Length <= 5 && NameRun(opening, words) is not null && SharesWord(opening, name);
            }))
        {
            return null;
        }

        var before = lead[..(end + 1)];
        var last = lead[end];
        var hasNoStop = breaks == 0 && (last == ',' || IsLetter(last) || char.IsNumber(last));
        // "Could you send it, thanks?": the question mark belongs to the sentence.
        var wasAsked = text.TrimEnd().EndsWith('?');
        if (!hasNoStop && wasAsked)
        {
            return null;
        }

        // "Pueden enviar los cambios, hasta mañana": a deadline, unless it stands alone or is signed.
        if (name is null && words.Deadlines.Contains(phrase.Text) && !".!?…".Contains(last))
        {
            return null;
        }

        // "Omar fixed it, thanks Omar" thanks Omar.
        if (name is not null && phrase.Kind is SignOffKind.Thanks or SignOffKind.Goodbye &&
            !".!?…".Contains(last) && SharesWord(before, name))
        {
            return null;
        }

        switch (last)
        {
            case '!' or '?' or '…':
                break;
            case '.':
                // "the report to Dr. Best, Elena": the stop belongs to a title or an initial.
                var word = SplitNotLetters(before[..^1]).LastOrDefault() ?? string.Empty;
                if ((word.Length == 1 && char.IsUpper(word[0])) || words.Titles.Contains(word.ToLowerInvariant()))
                {
                    return null;
                }

                break;
            default:
                if (breaks == 1)
                {
                    if ("-•*".Contains(last))
                    {
                        return null;
                    }

                    break;
                }

                if (!hasNoStop)
                {
                    return null;
                }

                var hasPause = last == ',';
                var sentence = sentences.LastOrDefault() ?? string.Empty;
                if (!IsGlued(phrase, sentence, hasPause, name, pauseAfter, reader, words))
                {
                    return null;
                }

                if (hasPause)
                {
                    before = before[..^1];
                }

                before += wasAsked || words.Asks(sentence) ? "?" : ".";
                break;
        }

        var lines = new StringBuilder(Capitalized(text[start..(text.Length - after.Length)]));
        if (name is not null)
        {
            var keepsBare = words.NoCommaAfterSignOff && (after.Length == 0 || !",.!".Contains(after[0]));
            var withBang = lines.Length > 0 && lines[0] == '¡' && tail.Contains('!');
            lines.Append(keepsBare ? string.Empty : ",").Append('\n').Append(name);
            if (withBang)
            {
                lines.Append('!');
            }
        }
        else
        {
            var mark = TrimInline(after);
            lines.Append(mark is "," or "?" ? string.Empty : mark);
        }

        return new SignOff(before, lines.ToString());
    }

    /// <summary>
    /// The closing words follow the last sentence with only a comma or with no pause at all: is it a
    /// sign-off, or the end of that sentence?
    /// </summary>
    private static bool IsGlued(
        SignOffPhrase phrase, string sentence, bool hasPause, string? name, char? pauseAfter, Reader reader, Phrases words)
    {
        var spoken = WordsIn(sentence);
        if (spoken.Length == 0 || spoken.Length < (reader.IsKnown ? 4 : 5))
        {
            return false;
        }

        var last = spoken[^1];
        if (words.Refusals.Contains(last) || words.QuotesClosing(spoken, hasPause ? 2 : 8) ||
            (phrase.Kind == SignOffKind.Regards && spoken.TakeLast(3).Any(words.Sends.Contains)))
        {
            return false;
        }

        if (!hasPause)
        {
            // "Everyone's best wishes" are not the writer's.
            if (!words.SplitsWithoutPause || words.OwnsClosing.Contains(last) || last.EndsWith("'s", StringComparison.Ordinal))
            {
                return false;
            }

            switch (phrase.Kind)
            {
                case SignOffKind.Thanks:
                    if (!reader.IsKnown)
                    {
                        return false;
                    }

                    break;
                // "The other template uses kind regards" is as likely as a sign-off.
                case SignOffKind.Regards:
                    if (name is null || spoken.TakeLast(4).Any(words.Signs.Contains))
                    {
                        return false;
                    }

                    break;
                case SignOffKind.Goodbye or SignOffKind.Formal:
                    if (reader.Name is null || name is null)
                    {
                        return false;
                    }

                    break;
                case SignOffKind.OrdinaryWord:
                    // "On Monday best Elena" is signed, "whatever works best, Elena" is not.
                    if (phrase.Text != "best" || reader.Name is null || name is null ||
                        spoken.TakeLast(5).Any(words.TakesBest.Contains))
                    {
                        return false;
                    }

                    break;
                default:
                    return false;
            }
        }

        if (name is null)
        {
            return phrase.Kind is SignOffKind.Thanks or SignOffKind.Regards || reader.IsKnown;
        }

        // "That works for me, thanks Maria" thanks Maria. It is a sign-off when someone else is the
        // reader, or when a group is ("Hi team, ... by three, thanks, Glenn").
        return phrase.Kind != SignOffKind.Thanks || reader.Name is not null || (reader.IsGreeted && pauseAfter == ',');
    }

    // Shared.

    private static readonly char[] Breaks = ['\n', '\r', '\v', '\f', '\u0085', '\u2028', '\u2029'];

    /// <summary>A name at the start of a text: how many words, and what follows them.</summary>
    private readonly record struct Run(int Count, string Rest);

    /// <summary>The capitalised words at the start, one to three, with an optional title before them.</summary>
    private static Run? NameRun(string text, Phrases words)
    {
        var rest = text;
        // "Herr Prof. Dr. Müller".
        while (FirstTitle(rest, words) is { } after)
        {
            rest = DropInline(after.StartsWith('.') ? after[1..] : after);
        }

        var count = 0;
        while (count < 3)
        {
            var start = count == 0 ? rest : DropInline(rest);
            if (count > 0 && start.Length == rest.Length)
            {
                break;
            }

            var length = 0;
            while (length < start.Length && (IsLetter(start[length]) || start[length] is '-' or '\'' or '’'))
            {
                length++;
            }

            var word = start[..length];
            if (word.Length == 0 || !char.IsUpper(word[0]))
            {
                break;
            }

            var lower = word.ToLowerInvariant();
            if (words.NotNames.Contains(lower) || lower.StartsWith("i'", StringComparison.Ordinal) ||
                lower.StartsWith("i’", StringComparison.Ordinal) ||
                (length < start.Length && char.IsNumber(start[length])))
            {
                break;
            }

            count++;
            rest = start[length..];
        }

        return count == 0 ? null : new Run(count, rest);
    }

    private static string? FirstTitle(string text, Phrases words)
    {
        foreach (var title in words.Titles)
        {
            if (Matching(title, text) is { } after)
            {
                return after;
            }
        }

        return null;
    }

    /// <summary>The text after <paramref name="phrase"/>, when the text starts with it as whole words. Ignores case.</summary>
    private static string? Matching(string phrase, string text)
    {
        if (text.Length < phrase.Length)
        {
            return null;
        }

        for (var i = 0; i < phrase.Length; i++)
        {
            var wanted = phrase[i];
            var got = text[i];
            var same = wanted == ' '
                ? IsInline(got)
                : wanted == '\'' ? got is '\'' or '’' : char.ToLowerInvariant(got) == char.ToLowerInvariant(wanted);
            if (!same)
            {
                return null;
            }
        }

        var rest = text[phrase.Length..];
        return rest.Length > 0 && (IsLetter(rest[0]) || char.IsNumber(rest[0]) || "'’-@_".Contains(rest[0]))
            ? null
            : rest;
    }

    private static string Capitalized(string text)
    {
        var lead = 0;
        while (lead < text.Length && "¿¡\"“«(".Contains(text[lead]))
        {
            lead++;
        }

        var rest = text[lead..];
        // "iPhone", "example.com", "maria@example.com" keep their own first letter.
        var word = TrimPunctuation(new string(rest.TakeWhile(c => !char.IsWhiteSpace(c)).ToArray()));
        if (word.Skip(1).Any(c => char.IsUpper(c) || ".@/_".Contains(c)) || rest.Length == 0)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, lead), char.ToUpperInvariant(rest[0]).ToString(), rest.AsSpan(1));
    }

    private static bool SharesWord(string first, string second)
    {
        // Letters only: "Maya's notes" name Maya.
        var known = SplitNotLetters(first.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        return SplitNotLetters(second.ToLowerInvariant()).Any(known.Contains);
    }

    private static string[] WordsIn(string text) =>
        Split(text.ToLowerInvariant().Replace('’', '\''), c => !IsLetter(c) && c != '\'');

    /// <summary>Same words in the same order, ignoring case. Punctuation inside a word counts.</summary>
    private static bool SameWords(string first, string second)
    {
        static IEnumerable<string> Of(string text) =>
            SplitSpace(text.ToLowerInvariant()).Select(word => word.Trim(',', '.', ';', '?')).Where(word => word.Length > 0);
        return Of(first).SequenceEqual(Of(second), StringComparer.Ordinal);
    }

    private static bool IsLetter(char c) =>
        char.IsLetter(c) || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    private static bool IsInline(char c) => char.IsWhiteSpace(c) && Array.IndexOf(Breaks, c) < 0;

    private static string DropInline(string text)
    {
        var i = 0;
        while (i < text.Length && IsInline(text[i]))
        {
            i++;
        }

        return text[i..];
    }

    private static string TrimInline(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsInline(text[start]))
        {
            start++;
        }

        while (end > start && IsInline(text[end - 1]))
        {
            end--;
        }

        return text[start..end];
    }

    private static string TrimPunctuation(string word)
    {
        var start = 0;
        var end = word.Length;
        while (start < end && char.IsPunctuation(word[start]))
        {
            start++;
        }

        while (end > start && char.IsPunctuation(word[end - 1]))
        {
            end--;
        }

        return word[start..end];
    }

    /// <summary>Line breaks in a piece of text; "\r\n" is one.</summary>
    private static int CountBreaks(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (Array.IndexOf(Breaks, text[i]) >= 0 && !(text[i] == '\n' && i > 0 && text[i - 1] == '\r'))
            {
                count++;
            }
        }

        return count;
    }

    private static string[] SplitSpace(string text) => Split(text, char.IsWhiteSpace);

    private static string[] SplitNotLetters(string text) => Split(text, c => !IsLetter(c));

    private static string[] Split(string text, Func<char, bool> separates)
    {
        var parts = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && !separates(text[i]))
            {
                if (start < 0)
                {
                    start = i;
                }
            }
            else if (start >= 0)
            {
                parts.Add(text[start..i]);
                start = -1;
            }
        }

        return [.. parts];
    }
}
