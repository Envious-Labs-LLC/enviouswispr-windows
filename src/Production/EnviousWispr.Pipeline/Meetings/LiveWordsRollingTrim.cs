using System.Globalization;
using System.Text;

namespace EnviousWispr.Pipeline.Meetings;

/// <summary>One tokenized word unit in a rolling Live Words hypothesis, carrying its preceding separator.</summary>
public readonly record struct LiveWordsUnit(string RawSegment, string Key);

/// <summary>
/// Pure rolling-window trim, overlap-cut alignment, and repeated-punctuation suppression
/// rules for EnviousMeet Live Words (macOS #5436 parity).
/// </summary>
public static class LiveWordsRollingTrim
{
    public const int MaxUnconfirmedWindowSeconds = 25;
    public const int DefaultBufferTrimSeconds = 15;
    public const int MinRetainedBufferSeconds = 8;

    private static readonly HashSet<char> PunctuationMarks =
    [
        '.', ',', '?', '!', ':', ';', '\u2026',
        '\u3002', '\u3001', '\uFF0C', '\uFF1F', '\uFF01', '\uFF1A', '\uFF1B',
        '\u060C', '\u061F', '\u061B', '\u0964',
    ];

    /// <summary>Returns whether <paramref name="ch"/> is a boundary punctuation mark covered by stitching guards.</summary>
    public static bool IsBoundaryPunctuationMark(char ch) => PunctuationMarks.Contains(ch);

    /// <summary>
    /// Tokenizes <paramref name="text"/> into ordered word units where each unit preserves
    /// preceding separators and leading punctuation (matching word-unit cut semantics across spaced and CJK scripts).
    /// </summary>
    public static IReadOnlyList<LiveWordsUnit> TokenizeWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<LiveWordsUnit>();
        }

        var ranges = FindWordRanges(text);
        if (ranges.Count == 0)
        {
            return Array.Empty<LiveWordsUnit>();
        }

        var units = new List<LiveWordsUnit>(ranges.Count);
        var cursor = 0;
        for (var i = 0; i < ranges.Count; i++)
        {
            var range = ranges[i];
            var end = i == ranges.Count - 1 ? text.Length : range.End;
            var raw = text[cursor..end];
            var key = text[range.Start..range.End].ToLowerInvariant();
            units.Add(new LiveWordsUnit(raw, key));
            cursor = end;
        }

        return units;
    }

    /// <summary>
    /// Computes the minimum-edit-distance overlap cut index in <paramref name="candidate"/> against
    /// committed anchor units still inside the rolling window.
    /// </summary>
    public static int ComputeCutIndex(
        IReadOnlyList<LiveWordsUnit> committed,
        IReadOnlyList<LiveWordsUnit> candidate,
        int limit = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(committed);
        ArgumentNullException.ThrowIfNull(candidate);

        var m = Math.Min(candidate.Count, Math.Max(0, limit));
        if (committed.Count == 0 || m == 0)
        {
            return 0;
        }

        var previous = new int[m + 1];
        for (var j = 0; j <= m; j++)
        {
            previous[j] = j;
        }

        var current = new int[m + 1];
        for (var i = 0; i < committed.Count; i++)
        {
            var wordKey = committed[i].Key;
            current[0] = i + 1;
            for (var j = 1; j <= m; j++)
            {
                var subCost = previous[j - 1] + (string.Equals(wordKey, candidate[j - 1].Key, StringComparison.Ordinal) ? 0 : 1);
                var delCost = previous[j] + 1;
                var insCost = current[j - 1] + 1;
                current[j] = Math.Min(subCost, Math.Min(delCost, insCost));
            }

            (previous, current) = (current, previous);
        }

        var best = 0;
        for (var j = 0; j <= m; j++)
        {
            if (previous[j] <= previous[best])
            {
                best = j;
            }
        }

        // Require at least one matching alignment improvement over deleting all committed tokens,
        // so unrelated new phrases are never accidentally cropped to zero.
        return best > 0 && previous[best] < committed.Count ? best : 0;
    }

    /// <summary>
    /// Drops leading punctuation marks from the first fresh unit after an overlap cut when the
    /// preceding committed word/line already ended with a boundary punctuation mark.
    /// </summary>
    public static IReadOnlyList<LiveWordsUnit> StripRepeatedLeadingPunctuation(
        string? committedTailText,
        IReadOnlyList<LiveWordsUnit> fresh,
        bool afterCut)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        if (!afterCut || fresh.Count == 0 || !EndsWithBoundaryPunctuation(committedTailText))
        {
            return fresh;
        }

        var first = fresh[0];
        var stripLength = 0;
        while (stripLength < first.RawSegment.Length && PunctuationMarks.Contains(first.RawSegment[stripLength]))
        {
            stripLength++;
        }

        if (stripLength == 0)
        {
            return fresh;
        }

        var updated = new List<LiveWordsUnit>(fresh.Count);
        var strippedSegment = first.RawSegment[stripLength..];
        if (strippedSegment.Length > 0)
        {
            updated.Add(first with { RawSegment = strippedSegment });
        }

        for (var i = 1; i < fresh.Count; i++)
        {
            updated.Add(fresh[i]);
        }

        return updated;
    }

    /// <summary>
    /// Cuts overlapped committed units from <paramref name="candidateUnits"/> and suppresses
    /// repeated leading punctuation against <paramref name="committedTailText"/>.
    /// </summary>
    public static IReadOnlyList<LiveWordsUnit> ExtractFreshAfterCut(
        IReadOnlyList<LiveWordsUnit> committedAnchorUnits,
        IReadOnlyList<LiveWordsUnit> candidateUnits,
        string? committedTailText)
    {
        ArgumentNullException.ThrowIfNull(committedAnchorUnits);
        ArgumentNullException.ThrowIfNull(candidateUnits);

        var cut = committedAnchorUnits.Count > 0
            ? ComputeCutIndex(committedAnchorUnits, candidateUnits, candidateUnits.Count)
            : 0;
        var fresh = new List<LiveWordsUnit>(Math.Max(0, candidateUnits.Count - cut));
        for (var i = cut; i < candidateUnits.Count; i++)
        {
            fresh.Add(candidateUnits[i]);
        }

        return StripRepeatedLeadingPunctuation(committedTailText, fresh, afterCut: cut > 0);
    }

    /// <summary>
    /// Splits <paramref name="fresh"/> at <paramref name="agreedCount"/> while keeping trailing
    /// punctuation marks attached to the end of the settled prefix instead of moving them to
    /// the start of the disputed tail.
    /// </summary>
    public static (IReadOnlyList<LiveWordsUnit> Settled, IReadOnlyList<LiveWordsUnit> Disputed) SplitSettledAndDisputed(
        IReadOnlyList<LiveWordsUnit> fresh,
        int agreedCount)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        if (agreedCount <= 0 || agreedCount >= fresh.Count)
        {
            return (Array.Empty<LiveWordsUnit>(), fresh);
        }

        var settled = new List<LiveWordsUnit>(agreedCount);
        for (var i = 0; i < agreedCount; i++)
        {
            settled.Add(fresh[i]);
        }

        var disputed = new List<LiveWordsUnit>(fresh.Count - agreedCount);
        for (var i = agreedCount; i < fresh.Count; i++)
        {
            disputed.Add(fresh[i]);
        }

        var firstDisputed = disputed[0];
        var moveLen = 0;
        while (moveLen < firstDisputed.RawSegment.Length && PunctuationMarks.Contains(firstDisputed.RawSegment[moveLen]))
        {
            moveLen++;
        }

        if (moveLen > 0)
        {
            var trailingMarks = firstDisputed.RawSegment[..moveLen];
            var lastSettled = settled[^1];
            settled[^1] = lastSettled with { RawSegment = lastSettled.RawSegment + trailingMarks };
            disputed[0] = firstDisputed with { RawSegment = firstDisputed.RawSegment[moveLen..] };
        }

        return (settled, disputed);
    }

    /// <summary>
    /// Stitches newly decoded rolling units onto already-committed anchor units and text,
    /// returning the combined clean text without repeated boundary punctuation.
    /// </summary>
    public static string StitchCommittedAndCandidate(string? committedText, string? candidateText)
    {
        if (string.IsNullOrWhiteSpace(committedText))
        {
            return candidateText ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(candidateText))
        {
            return committedText;
        }

        var cleaned = ExtractFreshAfterCut(TokenizeWords(committedText), TokenizeWords(candidateText), committedText);
        if (cleaned.Count == 0)
        {
            return committedText;
        }

        var builder = new StringBuilder(committedText);
        foreach (var unit in cleaned)
        {
            AppendUnitSegment(builder, unit.RawSegment);
        }

        return builder.ToString();
    }

    /// <summary>Formats fresh post-cut units cleanly for an active live-words line.</summary>
    public static string FormatFreshLine(IReadOnlyList<LiveWordsUnit> fresh)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        if (fresh.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var unit in fresh)
        {
            builder.Append(unit.RawSegment);
        }

        return builder.ToString().TrimStart();
    }

    /// <summary>Returns the last non-whitespace character of <paramref name="text"/>, if any, and whether it is a boundary mark.</summary>
    public static bool EndsWithBoundaryPunctuation(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var i = text.Length - 1; i >= 0; i--)
        {
            var ch = text[i];
            if (!char.IsWhiteSpace(ch))
            {
                return PunctuationMarks.Contains(ch);
            }
        }

        return false;
    }

    /// <summary>
    /// Selects the audio sample boundary to trim the rolling Live Words buffer to, keeping a prior
    /// committed sentence inside the window while trailing words remain in dispute up to
    /// <paramref name="maxUnconfirmedWindowSamples"/> (25 s), and releasing at once on pauses or settled audio.
    /// </summary>
    public static int? SelectTrimBoundary(
        IReadOnlyList<int> committedEndSamples,
        int bufferStartSample,
        int retentionLineSample,
        int latestSample,
        bool hasDisputedWords,
        int maxUnconfirmedWindowSamples)
    {
        ArgumentNullException.ThrowIfNull(committedEndSamples);
        if (committedEndSamples.Count == 0)
        {
            return null;
        }

        var lastCommittedEnd = committedEndSamples[^1];
        int? latestReachable = null;
        int? keptPreviousSentenceEnd = null;
        for (var i = 0; i < committedEndSamples.Count; i++)
        {
            var end = committedEndSamples[i];
            if (end <= bufferStartSample || end > retentionLineSample)
            {
                continue;
            }

            latestReachable = end;
            if (end < lastCommittedEnd)
            {
                keptPreviousSentenceEnd = end;
            }
        }

        if (!hasDisputedWords)
        {
            return latestReachable;
        }

        if (keptPreviousSentenceEnd is { } kept &&
            latestSample - kept <= maxUnconfirmedWindowSamples)
        {
            return kept;
        }

        return latestSample - bufferStartSample <= maxUnconfirmedWindowSamples
            ? null
            : latestReachable;
    }

    private static List<(int Start, int End)> FindWordRanges(string text)
    {
        var ranges = new List<(int Start, int End)>();
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if (IsUnspacedScriptChar(ch))
            {
                ranges.Add((i, i + 1));
                i++;
                continue;
            }

            if (IsSpacedWordCoreChar(ch))
            {
                var start = i;
                i++;
                while (i < text.Length)
                {
                    var next = text[i];
                    if (IsSpacedWordCoreChar(next))
                    {
                        i++;
                        continue;
                    }

                    if (IsWordJoiner(next) && i + 1 < text.Length && IsSpacedWordCoreChar(text[i + 1]))
                    {
                        i += 2;
                        continue;
                    }

                    break;
                }

                ranges.Add((start, i));
                continue;
            }

            i++;
        }

        return ranges;
    }

    private static bool IsSpacedWordCoreChar(char ch) =>
        !IsUnspacedScriptChar(ch) &&
        (char.IsLetterOrDigit(ch) || CharUnicodeInfo.GetUnicodeCategory(ch) is
            UnicodeCategory.NonSpacingMark or
            UnicodeCategory.SpacingCombiningMark or
            UnicodeCategory.EnclosingMark);

    private static bool IsWordJoiner(char ch) => ch is '\'' or '\u2019' or '-';

    private static bool IsUnspacedScriptChar(char ch) =>
        ch is (>= '\u3040' and <= '\u30FF') or
              (>= '\u3400' and <= '\u4DBF') or
              (>= '\u4E00' and <= '\u9FFF') or
              (>= '\uF900' and <= '\uFAFF') or
              (>= '\uAC00' and <= '\uD7AF') or
              (>= '\u1100' and <= '\u11FF');

    private static void AppendUnitSegment(StringBuilder builder, string segment)
    {
        if (builder.Length == 0 || segment.Length == 0)
        {
            builder.Append(segment);
            return;
        }

        var first = segment[0];
        if (char.IsWhiteSpace(first) || PunctuationMarks.Contains(first))
        {
            builder.Append(segment);
            return;
        }

        var prev = builder[^1];
        if (char.IsWhiteSpace(prev) || (IsUnspacedScriptChar(first) && (IsUnspacedScriptChar(prev) || PunctuationMarks.Contains(prev))))
        {
            builder.Append(segment);
            return;
        }

        builder.Append(' ').Append(segment);
    }
}
