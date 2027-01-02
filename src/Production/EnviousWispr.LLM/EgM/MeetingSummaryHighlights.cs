using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EnviousWispr.LLM.EgM;

/// <summary>
/// Deterministic transcript-excerpt fallback (#5049 / #4443) used when EG-M cannot produce a full summary.
/// Selects up to eight unchanged transcript lines, one per chronological span, scored by alphanumeric density
/// so space-free scripts rank accurately without rewriting speakers, numbers, or negations.
/// </summary>
public static partial class MeetingSummaryHighlights
{
    public const int MaxLines = 8;
    public const int MinimumScore = 12;
    public const int MaxLineBytes = 240;

    public const string DefaultHeading = "Highlights";
    public const string DefaultExplanation =
        "Key moments from the transcript. This model could not write a full summary of this meeting.";

    private const string Ellipsis = "\u2026";
    private const int MaxScoredCharacters = 64;
    private const int MaxSpeakerLabelLength = 80;

    [GeneratedRegex(@" ?\[[^\[\]]*\d:\d\d[^\[\]]*\]", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GapMarkerPattern();

    public static IReadOnlyList<string> Select(string transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        if (string.IsNullOrWhiteSpace(transcript))
        {
            return [];
        }

        var candidates = new List<(string Line, int Score)>();
        foreach (var original in EnumerateNonEmptyLines(transcript))
        {
            var line = WithoutGapMarkers(original);
            // Only a removed marker can leave a speaker label alone ("Call:"); speech that merely
            // ends in a colon stays.
            if (!string.Equals(line, original, StringComparison.Ordinal) &&
                line.EndsWith(':') &&
                !line.Contains(": ", StringComparison.Ordinal) &&
                line.Length <= MaxSpeakerLabelLength + 1)
            {
                continue;
            }

            if (line.Length == 0)
            {
                continue;
            }

            var lineScore = Score(line);
            if (lineScore <= 0)
            {
                continue;
            }

            candidates.Add((Excerpt(line), lineScore));
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        var substantive = candidates.Where(candidate => candidate.Score >= MinimumScore).ToList();
        if (substantive.Count == 0)
        {
            var best = candidates[0];
            for (var i = 1; i < candidates.Count; i++)
            {
                if (candidates[i].Score > best.Score)
                {
                    best = candidates[i];
                }
            }

            return [best.Line];
        }

        var spanCount = Math.Min(MaxLines, substantive.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var selected = new List<string>(spanCount);
        for (var span = 0; span < spanCount; span++)
        {
            var start = span * substantive.Count / spanCount;
            var end = (span + 1) * substantive.Count / spanCount;
            (string Line, int Score)? best = null;
            for (var i = start; i < end; i++)
            {
                var candidate = substantive[i];
                if (seen.Contains(candidate.Line))
                {
                    continue;
                }

                if (best is null || candidate.Score > best.Value.Score)
                {
                    best = candidate;
                }
            }

            if (best is { } picked)
            {
                seen.Add(picked.Line);
                selected.Add(picked.Line);
            }
        }

        return selected;
    }

    public static string FormatMarkdown(
        IReadOnlyList<string> lines,
        string? heading = null,
        string? explanation = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var effectiveHeading = string.IsNullOrWhiteSpace(heading) ? DefaultHeading : heading.Trim();
        var effectiveExplanation = string.IsNullOrWhiteSpace(explanation)
            ? DefaultExplanation
            : explanation.Trim();
        var bullets = string.Join('\n', lines.Select(line => $"- {EscapeMarkdown(line)}"));
        return $"## {effectiveHeading}\n\n{effectiveExplanation}\n\n{bullets}";
    }

    /// <summary>
    /// Escapes Markdown syntax scalars so quoted speech renders literally without link, emphasis, or entity parsing.
    /// </summary>
    public static string EscapeMarkdown(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var builder = new StringBuilder(line.Length + 8);
        foreach (var rune in line.EnumerateRunes())
        {
            if (rune.IsBmp && IsEscapableMarkdownChar((char)rune.Value))
            {
                builder.Append('\\');
            }

            builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    private static bool IsEscapableMarkdownChar(char ch) =>
        ch is '\\' or '`' or '*' or '_' or '[' or ']' or '<' or '>' or '|' or '~' or '&';

    private static IEnumerable<string> EnumerateNonEmptyLines(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var start = 0;
        while (start <= normalized.Length)
        {
            var newline = normalized.IndexOf('\n', start);
            var end = newline >= 0 ? newline : normalized.Length;
            var trimmed = normalized.AsSpan(start, end - start).Trim();
            if (!trimmed.IsEmpty)
            {
                yield return trimmed.ToString();
            }

            if (newline < 0)
            {
                break;
            }

            start = newline + 1;
        }
    }

    private static int Score(string line)
    {
        var slice = line.AsSpan();
        var separator = slice.IndexOf(": ", StringComparison.Ordinal);
        if (separator >= 0 && separator <= MaxSpeakerLabelLength)
        {
            slice = slice[(separator + 2)..];
        }

        var count = 0;
        foreach (var rune in slice.EnumerateRunes())
        {
            if (Rune.IsLetter(rune) || Rune.IsNumber(rune))
            {
                count++;
                if (count >= MaxScoredCharacters)
                {
                    break;
                }
            }
        }

        return count;
    }

    private static string WithoutGapMarkers(string line)
    {
        if (!line.Contains('[', StringComparison.Ordinal))
        {
            return line;
        }

        try
        {
            return GapMarkerPattern().Replace(line, string.Empty).Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return line.Trim();
        }
    }

    private static string Excerpt(string line)
    {
        if (Encoding.UTF8.GetByteCount(line) <= MaxLineBytes)
        {
            return line;
        }

        var suffixBytes = Encoding.UTF8.GetByteCount(Ellipsis);
        var limit = Math.Max(1, MaxLineBytes - suffixBytes);
        var prefix = PrefixWithinUtf8Bytes(line, limit).Trim();
        return prefix + Ellipsis;
    }

    private static string PrefixWithinUtf8Bytes(string text, int byteLimit)
    {
        var builder = new StringBuilder(Math.Min(text.Length, byteLimit));
        var usedBytes = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            var element = enumerator.GetTextElement();
            var elementBytes = Encoding.UTF8.GetByteCount(element);
            if (usedBytes + elementBytes > byteLimit)
            {
                break;
            }

            builder.Append(element);
            usedBytes += elementBytes;
        }

        if (builder.Length > 0 || text.Length == 0)
        {
            return builder.ToString();
        }

        foreach (var rune in text.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (usedBytes + runeBytes > byteLimit && builder.Length > 0)
            {
                break;
            }

            builder.Append(rune.ToString());
            usedBytes += runeBytes;
        }

        return builder.ToString();
    }
}
