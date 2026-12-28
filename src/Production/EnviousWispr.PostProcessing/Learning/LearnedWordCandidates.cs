using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.PostProcessing.Learning;

/// <summary>
/// Extracts observed-misspelling candidates owned by auto-learned entries and builds bounded A/B
/// context windows for the runtime learned-word checker. Mirrors macOS <c>LearnedWordCandidates</c>.
/// </summary>
public static class LearnedWordCandidates
{
    public const int DefaultMaxSpots = 16;
    public const int MaxContextUtf16 = 400;
    private const int ContextSideUtf16 = 200;
    private const int MaxBoundaryOverhang = 20;
    public static readonly TimeSpan DefaultSearchBudget = TimeSpan.FromSeconds(5); // 200 ms ran out on a busy PC (#582); dictation passes its own time

    private readonly record struct RawCandidate(
        int RangeStart,
        int RangeLength,
        string Canonical,
        bool Taught);

    public static IReadOnlyList<LearnedWord> ExtractLearnedWords(IReadOnlyList<CustomWordEntry> customWords)
    {
        ArgumentNullException.ThrowIfNull(customWords);
        if (customWords.Count == 0)
        {
            return [];
        }

        var result = new List<LearnedWord>();
        foreach (var entry in customWords)
        {
            if (entry is null || !entry.HasCheckerAliases || string.IsNullOrWhiteSpace(entry.Replacement))
            {
                continue;
            }

            var misspellings = entry.EffectiveLearnedAliases();
            var cleaned = misspellings
                .Select(CustomWordCorrector.CollapseSpaces)
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (cleaned.Length > 0)
            {
                result.Add(new LearnedWord(entry.Replacement.Trim(), cleaned)
                {
                    // Only the built-in word's own entry, edited or not, carries the forms we ship.
                    ShippedMisspellings = BuiltinWords.FindByEntryId(entry.Id)?.Entry.LearnedAliases ?? [],
                });
            }
        }

        return result;
    }

    public static IReadOnlyList<string> ExtractKnownSpellings(IReadOnlyList<CustomWordEntry> customWords)
    {
        ArgumentNullException.ThrowIfNull(customWords);
        if (customWords.Count == 0)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var spellings = new List<string>();
        foreach (var entry in customWords)
        {
            if (entry is null || entry.IsPureAutoLearned || string.IsNullOrWhiteSpace(entry.Replacement))
            {
                continue;
            }

            var trimmed = entry.Replacement.Trim();
            if (seen.Add(trimmed))
            {
                spellings.Add(trimmed);
            }
        }

        return spellings;
    }

    public static bool CheckerWouldAsk(string canonical, string spelling)
    {
        if (string.IsNullOrWhiteSpace(canonical) || string.IsNullOrWhiteSpace(spelling))
        {
            return false;
        }

        var cleanCanonical = CustomWordCorrector.CollapseSpaces(canonical);
        var cleanSpelling = CustomWordCorrector.CollapseSpaces(spelling);
        if (cleanCanonical.Length == 0 || cleanSpelling.Length == 0)
        {
            return false;
        }

        return SavedEmailAddresses.IsReadByAddressPass(cleanSpelling, cleanCanonical) ||
            Search(cleanSpelling, [new LearnedWord(cleanCanonical, [cleanSpelling])], maxSpots: 1).Count > 0;
    }

    public static IReadOnlyList<LearnedWordCheckQuestion> Search(
        string text,
        IReadOnlyList<LearnedWord> learnedWords,
        int maxSpots = DefaultMaxSpots,
        TimeSpan? searchBudget = null,
        IReadOnlyList<TextSpan>? hardSwapSpans = null,
        IReadOnlyList<string>? knownSpellings = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(learnedWords);

        if (text.Length == 0 || learnedWords.Count == 0 || maxSpots <= 0)
        {
            return [];
        }

        var budget = searchBudget ?? DefaultSearchBudget;
        if (budget <= TimeSpan.Zero)
        {
            return [];
        }

        var budgetTimer = Stopwatch.StartNew();
        var settled = SettledRanges(text, knownSpellings);
        var raw = new List<RawCandidate>();
        var seen = new Dictionary<(int Start, int Length, string Word), int>();

        foreach (var word in learnedWords)
        {
            if (budgetTimer.Elapsed >= budget)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(word.Canonical))
            {
                continue;
            }

            // A learned name is also found before a possessive ("Quentin's"), leaving the ending
            // outside the replacement span; skip for words whose own spelling ends in 's ("Nando's").
            var allowPossessive = EditAlignment.PossessiveStem(word.Canonical) is null;

            foreach (var misspelling in word.ObservedMisspellings)
            {
                if (budgetTimer.Elapsed >= budget)
                {
                    break;
                }

                var surface = CustomWordCorrector.CollapseSpaces(misspelling);
                // An address with its sign lost is the address pass's to read: it can tell a website apart. Ref: #748.
                if (string.IsNullOrEmpty(surface) || !ContainsAllSurfaceTokens(text, surface) ||
                    SavedEmailAddresses.IsReadByAddressPass(surface, word.Canonical))
                {
                    continue;
                }

                var remaining = budget - budgetTimer.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                var taught = !word.ShippedMisspellings.Contains(surface, StringComparer.OrdinalIgnoreCase);
                var pattern = SurfaceBodyPattern(surface);
                try
                {
                    var regex = new Regex(
                        pattern,
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                        remaining);
                    var match = regex.Match(text);
                    while (match.Success)
                    {
                        if (match.Length > 0 &&
                            IsWholeWord(text, match.Index, match.Length, allowPossessive) &&
                            (!surface.Contains('@') || SavedEmailAddresses.StandsAlone(text, match.Index, match.Length)) &&
                            !string.Equals(match.Value, word.Canonical, StringComparison.Ordinal) &&
                            !OverlapsSpan(match.Index, match.Length, hardSwapSpans) &&
                            !OverlapsSpan(match.Index, match.Length, settled))
                        {
                            var key = (match.Index, match.Length, word.Canonical);
                            if (!seen.TryGetValue(key, out var at))
                            {
                                seen[key] = raw.Count;
                                raw.Add(new RawCandidate(match.Index, match.Length, word.Canonical, taught));
                            }
                            else if (taught)
                            {
                                raw[at] = raw[at] with { Taught = true };
                            }
                        }

                        var nextStart = NextScalarIndex(text, match.Index);
                        if (nextStart >= text.Length || budgetTimer.Elapsed >= budget)
                        {
                            break;
                        }

                        match = regex.Match(text, nextStart);
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    break;
                }
            }
        }

        if (raw.Count == 0)
        {
            return [];
        }

        raw.Sort(static (a, b) =>
        {
            var cmp = a.RangeStart.CompareTo(b.RangeStart);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = b.RangeLength.CompareTo(a.RangeLength);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Canonical, b.Canonical);
        });

        var count = Math.Min(raw.Count, maxSpots);
        var questions = new List<LearnedWordCheckQuestion>(count);
        for (var i = 0; i < count; i++)
        {
            var candidate = raw[i];
            var (contextStart, contextLength) = SentenceWindow(text, candidate.RangeStart, candidate.RangeLength);
            questions.Add(new LearnedWordCheckQuestion(
                id: i + 1,
                sentence: text,
                rangeStart: candidate.RangeStart,
                rangeLength: candidate.RangeLength,
                contextStart: contextStart,
                contextLength: contextLength,
                word: candidate.Canonical)
            {
                Taught = candidate.Taught,
            });
        }

        return questions;
    }

    /// <summary>
    /// The sentence around the words at <paramref name="rangeStart"/>, the text every word check reads: the
    /// dictionary model learned on sentences. A sentence longer than <see cref="MaxContextUtf16"/> is cut to
    /// 200 characters on each side of the words, then out to whole words. Mirrors macOS
    /// <c>LearnedWordCandidates.contextRange</c>.
    /// </summary>
    internal static (int ContextStart, int ContextLength) SentenceWindow(string text, int rangeStart, int rangeLength)
    {
        var rangeEnd = rangeStart + rangeLength;
        var lower = 0;
        for (var index = 0; index < rangeStart; index++)
        {
            if (IsSentenceEnd(text, index))
            {
                lower = index + 1;
            }
        }

        var upper = text.Length;
        for (var index = rangeEnd; index < text.Length; index++)
        {
            if (IsSentenceEnd(text, index))
            {
                upper = text[index] is '\n' or '\r' ? index : index + 1;
                break;
            }
        }

        while (lower < rangeStart && char.IsWhiteSpace(text[lower]))
        {
            lower++;
        }

        while (upper > rangeEnd && char.IsWhiteSpace(text[upper - 1]))
        {
            upper--;
        }

        if (upper - lower <= MaxContextUtf16)
        {
            return (lower, upper - lower);
        }

        var available = Math.Max(0, MaxContextUtf16 - rangeLength);
        var leftCount = Math.Min(ContextSideUtf16, available / 2);
        var rightCount = Math.Min(ContextSideUtf16, available - leftCount);
        var left = Math.Max(lower, rangeStart - leftCount);
        var right = Math.Min(upper, rangeEnd + rightCount);
        if (left > 0 && char.IsLowSurrogate(text[left]))
        {
            left++;
        }

        if (right < text.Length && char.IsLowSurrogate(text[right]))
        {
            right--;
        }

        var cutLeft = left;
        var cutRight = right;
        // Whole edge words, when a cut lands inside one.
        while (left > lower && left < rangeStart && IsWordCharacter(text[left]) && IsWordCharacter(text[left - 1]))
        {
            left--;
        }

        while (right < upper && right > rangeEnd && IsWordCharacter(text[right]) && IsWordCharacter(text[right - 1]))
        {
            right++;
        }

        // One very long token has no word boundary near: keep the bounded window.
        return right - left > MaxContextUtf16 + MaxBoundaryOverhang
            ? (cutLeft, cutRight - cutLeft)
            : (left, right - left);
    }

    private static bool IsSentenceEnd(string text, int index) => text[index] switch
    {
        '\n' or '\r' => true,
        '.' => IsSentencePeriod(text, index),
        '!' or '?' or '\u2026' => index + 1 == text.Length || char.IsWhiteSpace(text[index + 1]),
        _ => false,
    };

    private static bool IsWordCharacter(char value) =>
        char.IsSurrogate(value)
        || char.GetUnicodeCategory(value)
            is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark
        || IsWordScalar(new Rune(value));

    private static bool ContainsAllSurfaceTokens(string text, string surface)
    {
        var span = surface.AsSpan();
        while (!span.IsEmpty)
        {
            var space = span.IndexOf(' ');
            var token = space < 0 ? span : span[..space];
            if (!token.IsEmpty &&
                text.AsSpan().IndexOf(token, StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }

            if (space < 0)
            {
                break;
            }

            span = span[(space + 1)..];
        }

        return true;
    }

    /// <summary>
    /// Shared whole-word boundary check used across learned aliases, settled known spellings, and
    /// custom-word/phrase matching: rejects word-like neighbors, allows sentence-ending periods
    /// (including before closing quotes/brackets), handles paired outer single quotes, and when
    /// <paramref name="allowPossessive"/> is true accepts a word right before <c>'s</c>/<c>’s</c>.
    /// </summary>
    public static bool IsWholeWord(string text, int start, int length, bool allowPossessive = true)
    {
        if (string.IsNullOrEmpty(text) || start < 0 || length <= 0 || start + length > text.Length)
        {
            return false;
        }

        var end = start + length;
        if (!TryGetLeftBoundary(text, start, out var pairedClosingQuote, out var requiresClosingQuote))
        {
            return false;
        }

        return HasRightBoundary(text, end, allowPossessive, pairedClosingQuote, requiresClosingQuote);
    }

    /// <summary>
    /// Returns every exact-case whole-word occurrence in <paramref name="text"/> of spellings the
    /// user already has (including before a possessive ending such as <c>EnviousWispr's</c>).
    /// </summary>
    public static IReadOnlyList<TextSpan> SettledRanges(
        string text,
        IReadOnlyList<string>? knownSpellings)
    {
        if (string.IsNullOrEmpty(text) || knownSpellings is null || knownSpellings.Count == 0)
        {
            return [];
        }

        var ranges = new List<TextSpan>();
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spelling in knownSpellings)
        {
            if (string.IsNullOrEmpty(spelling) || !distinct.Add(spelling))
            {
                continue;
            }

            var searchStart = 0;
            while (searchStart < text.Length)
            {
                var found = text.IndexOf(spelling, searchStart, StringComparison.Ordinal);
                if (found < 0)
                {
                    break;
                }

                if (IsWholeWord(text, found, spelling.Length, allowPossessive: true))
                {
                    ranges.Add(new TextSpan(found, spelling.Length));
                }

                searchStart = NextScalarIndex(text, found);
            }
        }

        return ranges;
    }

    private static bool TryGetLeftBoundary(string text, int start, out char? pairedClosingQuote, out bool requiresClosingQuote)
    {
        pairedClosingQuote = null;
        requiresClosingQuote = false;
        if (start == 0)
        {
            return true;
        }

        var prevChar = text[start - 1];
        if (prevChar is '\'' or '\u2018')
        {
            var leftIndex = start - 1;
            if (leftIndex == 0 ||
                (TryDecodeLastRune(text.AsSpan(0, leftIndex), out var beforeQuote) && !IsWordScalar(beforeQuote)))
            {
                pairedClosingQuote = prevChar == '\'' ? '\'' : '\u2019';
                requiresClosingQuote = prevChar == '\'';
                return true;
            }
        }

        return TryDecodeLastRune(text.AsSpan(0, start), out var prevRune) && !IsWordScalar(prevRune);
    }

    private static bool HasRightBoundary(
        string text,
        int end,
        bool allowPossessive,
        char? pairedClosingQuote,
        bool requiresClosingQuote)
    {
        if (pairedClosingQuote is { } close)
        {
            if (MatchesClosingQuoteAfterOptionalPunctuation(text, end, close))
            {
                return true;
            }

            if (allowPossessive && EndsBeforePossessive(text, end, pairedClosingQuote, requiresClosingQuote))
            {
                return true;
            }

            if (requiresClosingQuote)
            {
                return false;
            }
        }

        if (end == text.Length)
        {
            return true;
        }

        if (TryDecodeFirstRune(text.AsSpan(end), out var nextRune) && !IsWordScalar(nextRune))
        {
            return true;
        }

        if (IsSentencePeriod(text, end))
        {
            return true;
        }

        return allowPossessive && EndsBeforePossessive(text, end, pairedClosingQuote, requireClosingQuote: false);
    }

    private static bool MatchesClosingQuoteAfterOptionalPunctuation(string text, int index, char closeQuote)
    {
        if (index >= text.Length)
        {
            return false;
        }

        var closeIndex = index;
        if (text[closeIndex] == '.')
        {
            if (!IsSentencePeriod(text, closeIndex))
            {
                return false;
            }

            closeIndex++;
        }
        else if (text[closeIndex] is ',' or '!' or '?' or ';' or ':')
        {
            closeIndex++;
        }

        return closeIndex < text.Length &&
            text[closeIndex] == closeQuote &&
            HasUnquotedTerminalBoundary(text, closeIndex + 1);
    }

    private static bool HasUnquotedTerminalBoundary(string text, int index)
    {
        if (index == text.Length)
        {
            return true;
        }

        return (TryDecodeFirstRune(text.AsSpan(index), out var nextRune) && !IsWordScalar(nextRune)) ||
            IsSentencePeriod(text, index);
    }

    private static bool EndsBeforePossessive(
        string text,
        int index,
        char? expectedClosingQuote,
        bool requireClosingQuote)
    {
        if (index + 1 >= text.Length)
        {
            return false;
        }

        var apos = text[index];
        var s = text[index + 1];
        if ((apos != '\'' && apos != '\u2019') || (s != 's' && s != 'S'))
        {
            return false;
        }

        var after = index + 2;
        if (expectedClosingQuote is { } close && MatchesClosingQuoteAfterOptionalPunctuation(text, after, close))
        {
            return true;
        }

        if (requireClosingQuote)
        {
            return false;
        }

        return HasUnquotedTerminalBoundary(text, after);
    }

    internal static bool IsWordScalar(Rune scalar) =>
        Rune.IsLetterOrDigit(scalar) || scalar.Value is '\'' or '\u2019' or '.' or '-';

    internal static bool IsSentencePeriod(string text, int index)
    {
        if (index < 0 || index >= text.Length || text[index] != '.')
        {
            return false;
        }

        if (index >= 2 &&
            TryDecodeLastRune(text.AsSpan(0, index), out var letterRune) &&
            Rune.IsUpper(letterRune))
        {
            var beforeLetter = index - letterRune.Utf16SequenceLength;
            if (beforeLetter > 0 && text[beforeLetter - 1] == '.')
            {
                return false;
            }
        }

        var next = index + 1;
        while (next < text.Length && IsClosingSentenceWrapper(text[next]))
        {
            next++;
        }

        return next == text.Length ||
            (TryDecodeFirstRune(text.AsSpan(next), out var nextRune) && Rune.IsWhiteSpace(nextRune));
    }

    private static bool IsClosingSentenceWrapper(char c) =>
        c is '"' or '\'' or '\u201D' or '\u2019' or ')' or ']' or '}' or '\u00BB';

    private static string SurfaceBodyPattern(string surface) =>
        string.Join(@"[\s,.!?\u2014\u2013-]+", surface.Split(' ').Select(Regex.Escape));

    private static int NextScalarIndex(string text, int index) =>
        index + 1 < text.Length && char.IsHighSurrogate(text[index]) && char.IsLowSurrogate(text[index + 1])
            ? index + 2
            : index + 1;

    private static bool TryDecodeFirstRune(ReadOnlySpan<char> span, out Rune rune) =>
        Rune.DecodeFromUtf16(span, out rune, out _) == OperationStatus.Done;

    private static bool TryDecodeLastRune(ReadOnlySpan<char> span, out Rune rune) =>
        Rune.DecodeLastFromUtf16(span, out rune, out _) == OperationStatus.Done;

    private static bool OverlapsSpan(
        int start,
        int length,
        IReadOnlyList<TextSpan>? spans)
    {
        if (spans is null || spans.Count == 0 || length <= 0)
        {
            return false;
        }

        foreach (var span in spans)
        {
            if (span.Overlaps(start, length))
            {
                return true;
            }
        }

        return false;
    }
}
