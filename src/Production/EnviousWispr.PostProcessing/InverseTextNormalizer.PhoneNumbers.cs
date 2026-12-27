using System.Globalization;
using PhoneNumbers;

namespace EnviousWispr.PostProcessing;

// A spoken plus before a telephone number: the signed path of the macOS LanguagePhonePrefixPass. Only the digits
// the engine wrote are read, never number words; only the plus word and the spacing change, never a digit. The
// macOS unsigned German path is not here: it only adds or moves spacing and carries the most risk. Ref #735.
public static partial class InverseTextNormalizer
{
    // What the rule asks of the numbering plan.
    internal interface INumberingPlan
    {
        bool IsCallingCode(string code);

        // How the plan writes "+digits", or null when it is not a number it knows.
        (string CallingCode, string Written)? Read(string digits);
    }

    // Where the plus word is the everyday word for "more", it is a plus sign only near a word about calling or
    // numbers: "necesito más 34 sillas" counts chairs. Stricter than macOS.
    private static readonly Dictionary<string, HashSet<string>> CallingWords = new(StringComparer.Ordinal)
    {
        ["fr"] = Calling("téléphone telephone portable numéro numero appelle appelez appeler rappelle rappelez " +
            "joindre joins joignez joignable contact contactez contacter whatsapp fax"),
        ["es"] = Calling("teléfono telefono móvil movil celular número numero llama llámame llamame llamar llámanos " +
            "marca marcar whatsapp fax contacto contáctame"),
        ["it"] = Calling("telefono cellulare numero chiama chiamami chiamare chiamaci contattami contattare " +
            "whatsapp fax recapito"),
        ["pt"] = Calling("telefone telemóvel telemovel celular número numero ligue liga ligar ligue-me liga-me " +
            "telefona telefone-me whatsapp fax contacto contato"),
    };

    // A number before one of these is a quantity, whatever the unit lists say.
    private static readonly HashSet<string> PhoneScaleWords = Calling("million millions milliard milliards mille " +
        "millón millon millones mil milione milioni miliardo miliardi mila milhão milhao milhões milhoes " +
        "bilhão bilhões tysiąc tysiące tysięcy milion miliony milionów miliard miliardy miliardów " +
        "miljon miljoner miljard miljarder tusen мільйон мільйони мільйонів мільярд мільярди мільярдів " +
        "тисяча тисячі тисяч");

    private const int CallingWordReach = 6;

    private static HashSet<string> Calling(string words) => new(words.Split(' '), StringComparer.Ordinal);

    private const int FewestSignedDigits = 7;
    private const int MostDigits = 15;
    private const int LongestRun = 128;

    private enum PhoneGap { Space, Comma, Dot, Slash, Hyphen }

    private sealed record DigitRun(string Digits, List<PhoneGap> Gaps, List<int> Groups, int End);

    // Google's numbering data, loaded the first time a plus stands before digits.
    private sealed class LibraryNumberingPlan : INumberingPlan
    {
        public bool IsCallingCode(string code) =>
            !code.StartsWith('0') && int.TryParse(code, CultureInfo.InvariantCulture, out var number) &&
            PhoneNumberUtil.GetInstance().GetSupportedCallingCodes().Contains(number);

        public (string CallingCode, string Written)? Read(string digits)
        {
            var library = PhoneNumberUtil.GetInstance();
            try
            {
                var number = library.Parse("+" + digits, "ZZ");
                return library.IsValidNumber(number) && library.Format(number, PhoneNumberFormat.E164) == "+" + digits
                    ? (number.CountryCode.ToString(CultureInfo.InvariantCulture),
                        library.Format(number, PhoneNumberFormat.INTERNATIONAL).Replace('-', ' '))
                    : null;
            }
            catch (NumberParseException)
            {
                return null;
            }
        }
    }

    private static readonly LibraryNumberingPlan Numbering = new();

    internal static string SpokenPhoneNumbers(string text, string language, INumberingPlan? plan = null)
    {
        // Most takes hold no digit, or neither a plus sign nor the plus word, and cost only this look.
        if (!SpokenPlusWords.TryGetValue(language, out var plusWords) || text.AsSpan().IndexOfAnyInRange('0', '9') < 0 ||
            (!text.Contains('+') && !plusWords.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase))))
        {
            return text;
        }

        try
        {
            return RewritePhoneNumbers(text, language, plusWords, plan ?? Numbering);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A number is a nicety: the text stays as the engine wrote it.
            return text;
        }
    }

    private static string RewritePhoneNumbers(string text, string language, string[] plusWords, INumberingPlan plan)
    {
        var words = ClockWords(text);
        var edits = new List<(int, int, string)>();
        var done = 0;
        for (var index = 0; index < words.Count; index++)
        {
            var word = words[index];
            if (word.ChunkStart >= done && PhoneEditAt(text, language, plusWords, plan, words, index, done) is { } edit)
            {
                edits.Add(edit);
                done = edit.Item2;
            }
        }

        return ReplaceRanges(text, edits);
    }

    private static (int, int, string)? PhoneEditAt(
        string text, string language, string[] plusWords, INumberingPlan plan, List<ClockWord> words, int index,
        int done)
    {
        var word = words[index];
        var chunkEnd = word.ChunkStart + word.Chunk.Length;
        var sign = word.Start;
        var written = sign + 1 < chunkEnd && text[sign] == '+' && char.IsAsciiDigit(text[sign + 1]);
        var markerEnd = sign + 1;
        if (!written)
        {
            markerEnd = sign;
            while (markerEnd < chunkEnd && char.IsLetter(text[markerEnd]))
            {
                markerEnd++;
            }

            if (markerEnd == sign || !plusWords.Contains(ClockFold(text[sign..markerEnd])))
            {
                return null;
            }
        }

        var spoken = !written && markerEnd == chunkEnd;
        var runStart = markerEnd;
        while (spoken && runStart < text.Length && IsFlatSpace(text[runStart]))
        {
            runStart++;
        }

        if ((spoken && runStart == markerEnd) || runStart >= text.Length || !char.IsAsciiDigit(text[runStart]) ||
            (NumberStandsBefore(language, words, index) && !FollowsARewrittenNumber(words, index, done)) ||
            ReadDigitRun(text, runStart, spoken ? plan : null) is not { } run ||
            (!written && !(index == 0 && IsTheWholeTake(text, run)) && !NamesACall(language, words, index)))
        {
            return null;
        }

        var last = words.FindIndex(index, candidate =>
            candidate.ChunkStart < run.End && run.End <= candidate.ChunkStart + candidate.Chunk.Length);
        if (last < 0 || UnitComesNext(text, words, last) ||
            // A written number grouped by spaces, or not at all, is already well formed.
            (written && run.Gaps.All(gap => gap == PhoneGap.Space)) ||
            // "plus 27 02 2027" is a date.
            IsShapedLikeADate(run) ||
            // "más 39, 40, 41" is a list. A number said one digit at a time may carry commas.
            (run.Gaps.Contains(PhoneGap.Comma) && run.Groups.Skip(1).Any(size => size > 1)))
        {
            return null;
        }

        var amount = IsThousandsGrouped(run);
        if (plan.Read(run.Digits) is { } reading && reading.Written.All(c => c is '+' or ' ' || char.IsAsciiDigit(c)) &&
            string.Concat(reading.Written.Where(char.IsAsciiDigit)) == run.Digits)
        {
            // "plus 79 161 234 567 votes" reads as a number of another country: an amount.
            if (spoken && amount && !run.Gaps.Any(gap => gap is PhoneGap.Slash or PhoneGap.Hyphen) &&
                reading.CallingCode != run.Digits[..Math.Min(run.Groups[0], run.Digits.Length)])
            {
                return null;
            }

            var end = words[last].ChunkStart + words[last].Chunk.Length;
            return (word.ChunkStart, end, text[word.ChunkStart..sign] + reading.Written + text[run.End..end]);
        }

        // A number the plan does not know (a misheard digit, a spoken leading zero): only the word becomes the
        // sign, and only after a real country code.
        if (amount || !spoken || CallingWords.ContainsKey(language) || run.Digits.Length < FewestSignedDigits ||
            LooksLikeAList(run) || !plan.IsCallingCode(run.Digits[..run.Groups[0]]))
        {
            return null;
        }

        // The edit reaches the end of the number, so a following number knows these digits were one.
        return (sign, run.End, "+" + text[runStart..run.End]);
    }

    // Nothing but punctuation follows: a number dictated alone into a field needs no calling word.
    private static bool IsTheWholeTake(string text, DigitRun run) =>
        !text.AsSpan(run.End).ToString().Any(char.IsLetterOrDigit);

    // "plus 49 ..., plus 43 ...": the digits before are a number already written, not a sum.
    private static bool FollowsARewrittenNumber(List<ClockWord> words, int index, int done) =>
        words[index - 1].ChunkStart < done && words[index - 1].Chunk[^1] is ',' or ';';

    // One of the calling words stands shortly before, in the same sentence: "appelez-moi", "m'appeler".
    private static bool NamesACall(string language, List<ClockWord> words, int index)
    {
        if (!CallingWords.TryGetValue(language, out var calling))
        {
            return true;
        }

        for (var at = index - 1; at >= 0 && at >= index - CallingWordReach; at--)
        {
            if (!words[at].SameLineAfter || words[at].Chunk.AsSpan().IndexOfAny('.', '!', '?') >= 0)
            {
                return false;
            }

            var said = words[at].Folded;
            said = said[(said.LastIndexOfAny(['\'', '’']) + 1)..];
            if (calling.Contains(said) || calling.Contains(said.Split('-')[0]))
            {
                return true;
            }
        }

        return false;
    }

    // "plus 40 50 60 70": short numbers in a row, with no leading zero said, are things being listed. A number
    // the plan does not know keeps its plus word then. Stricter than macOS.
    private static bool LooksLikeAList(DigitRun run)
    {
        var at = 0;
        foreach (var size in run.Groups)
        {
            if (size >= 3 || (size == 1 && run.Digits[at] == '0'))
            {
                return false;
            }

            at += size;
        }

        return true;
    }

    private static bool IsFlatSpace(char value) =>
        char.IsWhiteSpace(value) && value is not ('\n' or '\v' or '\f' or '\r' or '\u0085' or '\u2028' or '\u2029');

    // "7 plus 33 612 ..." and "sieben plus ..." are sums.
    private static bool NumberStandsBefore(string language, List<ClockWord> words, int index)
    {
        if (index == 0 || !words[index - 1].SameLineAfter)
        {
            return false;
        }

        var before = words[index - 1];
        if (before.Chunk.Any(char.IsNumber))
        {
            return true;
        }

        return language switch
        {
            "de" => GermanCardinal(before.Folded) is not null || before.Folded is "hundert" or "tausend",
            "nl" => DutchCardinal(before.Folded) is not null || before.Folded is "honderd" or "duizend",
            _ => HourFirstClocks.TryGetValue(language, out var clock) && clock.Hours.ContainsKey(before.Folded),
        };
    }

    private static bool UnitComesNext(string text, List<ClockWord> words, int last)
    {
        var at = words[last].ChunkStart + words[last].Chunk.Length;
        while (at < text.Length && (IsFlatSpace(text[at]) || ClockClosing.Contains(text[at])))
        {
            at++;
        }

        var next = words.FindIndex(last, candidate => candidate.ChunkStart == at);
        return next >= 0 && words[next].Folded is var unit && (PhoneHeatUnits.Contains(unit) ||
            PhoneOtherUnits.Contains(unit) || ClockUnitWords.Contains(unit) || PhoneScaleWords.Contains(unit));
    }

    private static bool IsShapedLikeADate(DigitRun run) =>
        run.Groups is [<= 2, <= 2, 2 or 4];

    // One to three digits, then groups of exactly three: "1.000.000", "2 500 000".
    private static bool IsThousandsGrouped(DigitRun run) =>
        run.Groups.Count >= 3 && run.Groups[0] is >= 1 and <= 3 && run.Groups.Skip(1).All(size => size == 3);

    // The whole run of digit groups from `start`, or null: it is read as a whole or not at all, so that part of a
    // longer number is never taken for one.
    private static DigitRun? ReadDigitRun(string text, int start, INumberingPlan? dotAfterCode)
    {
        var digits = new System.Text.StringBuilder();
        var gaps = new List<PhoneGap>();
        var groups = new List<int>();
        var position = start;
        while (true)
        {
            var groupEnd = position;
            while (groupEnd < text.Length && char.IsAsciiDigit(text[groupEnd]))
            {
                digits.Append(text[groupEnd]);
                groupEnd++;
            }

            groups.Add(groupEnd - position);
            if (digits.Length > MostDigits || groupEnd - start > LongestRun)
            {
                return null;
            }

            DigitRun Complete() => new(digits.ToString(), gaps, groups, groupEnd);

            // Nothing but punctuation and space may not hide a further number.
            DigitRun? EndAt(int from)
            {
                while (from < text.Length && !char.IsLetter(text[from]) && !char.IsNumber(text[from]))
                {
                    from++;
                }

                return from < text.Length && char.IsNumber(text[from]) ? null : Complete();
            }

            if (groupEnd >= text.Length)
            {
                return Complete();
            }

            bool DigitAt(int at) => at < text.Length && char.IsAsciiDigit(text[at]);
            int SkipSpaces(int at)
            {
                while (at < text.Length && IsFlatSpace(text[at]))
                {
                    at++;
                }

                return at;
            }

            static PhoneGap? Glued(char value) => value switch
            {
                '.' => PhoneGap.Dot,
                '/' => PhoneGap.Slash,
                '-' => PhoneGap.Hyphen,
                _ => null,
            };

            if (Glued(text[groupEnd]) is { } glued && DigitAt(groupEnd + 1))
            {
                gaps.Add(glued);
                position = groupEnd + 1;
                continue;
            }

            // An engine may put a period after the country code: "plus 44. 20 ...".
            if (gaps.Count == 0 && dotAfterCode is not null && text[groupEnd] == '.')
            {
                var after = SkipSpaces(groupEnd + 1);
                if (after > groupEnd + 1 && DigitAt(after) && dotAfterCode.IsCallingCode(digits.ToString()))
                {
                    gaps.Add(PhoneGap.Dot);
                    position = after;
                    continue;
                }
            }

            var next = SkipSpaces(groupEnd);
            var spaced = next > groupEnd;
            if (next >= text.Length)
            {
                return Complete();
            }

            if (char.IsDigit(text[next]))
            {
                if (!spaced || !char.IsAsciiDigit(text[next]))
                {
                    return null;
                }

                gaps.Add(PhoneGap.Space);
                position = next;
                continue;
            }

            // A spaced hyphen may be a minus, so only a spaced slash joins groups. Stricter than macOS.
            if (spaced && text[next] == '/' && DigitAt(SkipSpaces(next + 1)))
            {
                gaps.Add(PhoneGap.Slash);
                position = SkipSpaces(next + 1);
                continue;
            }

            if (text[next] == ',')
            {
                var after = SkipSpaces(next + 1);
                if (DigitAt(after))
                {
                    gaps.Add(PhoneGap.Comma);
                    position = after;
                    continue;
                }

                if (after >= text.Length)
                {
                    return Complete();
                }

                if (char.IsDigit(text[after]))
                {
                    return null;
                }

                if (!IsFlatSpace(text[after]) && char.IsWhiteSpace(text[after]))
                {
                    return EndAt(after);
                }

                // A comma may stand before prose after a space; glued text is not one number.
                return after > next + 1 && char.IsLetter(text[after]) ? Complete() : null;
            }

            if (spaced || char.IsWhiteSpace(text[next]))
            {
                return EndAt(next);
            }

            if (!".!?;:)]}\"'»”’“‘".Contains(text[next]))
            {
                return null;
            }

            var past = next;
            while (past < text.Length && (".!?;:)]}\"'»”’“‘".Contains(text[past]) || text[past] == ','))
            {
                past++;
            }

            if (past >= text.Length)
            {
                return Complete();
            }

            return char.IsWhiteSpace(text[past]) ? EndAt(past) : null;
        }
    }
}
