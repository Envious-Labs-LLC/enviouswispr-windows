using EnviousWispr.Core.History;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Presentation.TranscribeFile;

/// <summary>
/// The finished transcript as paragraphs on screen. For the screen only: Copy and subtitles keep their own owners.
/// Ref: #924.
/// </summary>
public static class FileTranscriptLines
{
    /// <summary>A one-voice paragraph ends at the first end of a sentence from this many words on.</summary>
    public const int ParagraphWords = 40;

    /// <summary>The same length for Japanese and Chinese, which put no spaces between words.</summary>
    public const int ParagraphCharacters = 100;

    // A polished paragraph is found in the original by its first words; a match further in would start it late.
    private const int AnchorWithin = 8;
    private const int AnchorWords = 3;

    /// <param name="unpolished">The words before AI polish: what the timing and the speaker turns index.</param>
    /// <param name="shown">The words as cleaned up; the same as <paramref name="unpolished"/> when they were not.</param>
    public static IReadOnlyList<FileTranscriptLine> Build(
        string unpolished,
        string shown,
        TranscriptTimingSidecar? timing,
        SpeakerLabels? speakers,
        TranscribeFileTextView view)
    {
        ArgumentNullException.ThrowIfNull(unpolished);
        ArgumentNullException.ThrowIfNull(shown);
        if (speakers is not null && speakers.Describes(unpolished, shown))
        {
            return Turns(speakers, unpolished, view);
        }

        var spans = timing?.ValidatedForText(unpolished)?.Spans;
        if (view == TranscribeFileTextView.Original || string.Equals(unpolished, shown, StringComparison.Ordinal))
        {
            return AsHeard(unpolished, spans);
        }

        return Polished(unpolished, shown, spans, view == TranscribeFileTextView.MarkedUp);
    }

    /// <summary>The paragraph being heard: the last one with a time at or before the position, or -1.</summary>
    public static int LineAt(IReadOnlyList<FileTranscriptLine> lines, TimeSpan position)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var at = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartMs is { } start && start <= position.TotalMilliseconds)
            {
                at = i;
            }
        }

        return at;
    }

    private static FileTranscriptLine[] Turns(SpeakerLabels speakers, string unpolished, TranscribeFileTextView view) =>
    [
        .. speakers.Turns.Select(turn =>
        {
            var heard = unpolished[turn.Start..turn.End];
            return new FileTranscriptLine(
                turn.Voice,
                speakers.ShownNameOf(turn.Voice),
                turn.Voice == SpeakerTurn.Both ? null : SpeakerTranscriptPresentation.ColourOf(turn.Voice),
                turn.StartMs,
                turn.EndMs,
                view == TranscribeFileTextView.Original ? heard : turn.Text,
                view == TranscribeFileTextView.MarkedUp ? HistoryEditsPresentation.ComputeDiff(heard, turn.Text).Runs : null);
        }),
    ];

    private static List<FileTranscriptLine> AsHeard(string text, IReadOnlyList<TranscriptTimingSpan>? spans)
    {
        var lines = new List<FileTranscriptLine>();
        long latest = 0;
        foreach (var (start, end) in Paragraphs(text))
        {
            long? from = null;
            long? to = null;
            for (var i = FirstEndingAfter(spans, start); i < spans?.Count && spans[i].Utf16Start < end; i++)
            {
                from ??= spans[i].StartMs;
                to = spans[i].EndMs;
            }

            if (from < latest)
            {
                from = to = null;
            }

            latest = from ?? latest;
            lines.Add(new FileTranscriptLine(null, null, null, from, to, text[start..end].Trim()));
        }

        return lines;
    }

    // Validated spans are in the order of the text and do not overlap, so a recording of hours is not read from its
    // start for every paragraph.
    private static int FirstEndingAfter(IReadOnlyList<TranscriptTimingSpan>? spans, int offset)
    {
        var low = 0;
        var high = spans?.Count ?? 0;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (spans![middle].Utf16End > offset)
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        return low;
    }

    private static List<FileTranscriptLine> Polished(
        string unpolished,
        string shown,
        IReadOnlyList<TranscriptTimingSpan>? spans,
        bool markedUp)
    {
        var paragraphs = Paragraphs(shown);
        var edits = markedUp ? Edits(unpolished, shown, paragraphs) : null;
        var original = Words(unpolished);
        var places = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < original.Count; i++)
        {
            if (!places.TryGetValue(original[i].Key, out var at))
            {
                places[original[i].Key] = at = [];
            }

            at.Add(i);
        }

        var lines = new List<FileTranscriptLine>();
        var after = -1;
        long latest = 0;
        for (var i = 0; i < paragraphs.Count; i++)
        {
            var (start, end) = paragraphs[i];
            var text = shown[start..end];
            long? from = null;
            if (spans is not null && Anchor(WordDiff.Tokenize(text), original, places) is { } anchor && anchor > after)
            {
                var word = original[anchor];
                var heard = FirstEndingAfter(spans, word.Start);
                from = heard < spans.Count && spans[heard].Utf16Start < word.End ? spans[heard].StartMs : null;
                after = anchor;
            }

            if (from < latest)
            {
                from = null;
            }

            latest = from ?? latest;
            lines.Add(new FileTranscriptLine(null, null, null, from, null, text.Trim(), edits?[i]));
        }

        return lines;
    }

    // The first run of three or more of the paragraph's words that the original says exactly once: where it starts there.
    private static int? Anchor(
        IReadOnlyList<WordDiffToken> paragraph,
        List<(string Key, int Start, int End)> original,
        Dictionary<string, List<int>> places)
    {
        for (var first = 0; first < AnchorWithin && first + AnchorWords <= paragraph.Count; first++)
        {
            if (!places.TryGetValue(paragraph[first].Key, out var found))
            {
                continue;
            }

            var candidates = found;
            for (var length = 2; first + length <= paragraph.Count && candidates.Count > 0; length++)
            {
                var offset = length - 1;
                var key = paragraph[first + offset].Key;
                candidates = [.. candidates.Where(at => at + offset < original.Count && original[at + offset].Key == key)];
                if (length >= AnchorWords && candidates.Count == 1)
                {
                    return candidates[0];
                }
            }
        }

        return null;
    }

    private static List<(string Key, int Start, int End)> Words(string text)
    {
        var words = new List<(string, int, int)>();
        var at = text.Length - text.TrimStart().Length;
        foreach (var token in WordDiff.Tokenize(text))
        {
            words.Add((token.Key, at, at + token.Surface.Length));
            at += token.FullText.Length;
        }

        return words;
    }

    // One comparison of the whole text, dealt out to the paragraphs, so a missing time never loses an edit.
    private static List<MarkedUpRun>[] Edits(string unpolished, string shown, List<(int Start, int End)> paragraphs)
    {
        var edits = paragraphs.Select(_ => new List<MarkedUpRun>()).ToArray();
        var at = shown.Length - shown.TrimStart().Length;
        var index = 0;
        foreach (var run in HistoryEditsPresentation.ComputeDiff(unpolished, shown).Runs)
        {
            var rest = run.Text;
            while (rest.Length > 0 && edits.Length > 0)
            {
                while (index + 1 < paragraphs.Count && at >= paragraphs[index + 1].Start)
                {
                    index++;
                }

                // Removed words take no room in the cleaned text.
                var room = run.Kind == MarkedUpRunKind.Removed || index + 1 >= paragraphs.Count
                    ? rest.Length
                    : Math.Min(rest.Length, paragraphs[index + 1].Start - at);
                edits[index].Add(run with { Text = rest[..room] });
                rest = rest[room..];
                at += run.Kind == MarkedUpRunKind.Removed ? 0 : room;
            }
        }

        foreach (var runs in edits)
        {
            TrimEnd(runs);
        }

        return edits;
    }

    // The blank line before the next paragraph is not part of this one.
    private static void TrimEnd(List<MarkedUpRun> runs)
    {
        while (runs.Count > 0)
        {
            var text = runs[^1].Text.TrimEnd();
            if (text.Length > 0)
            {
                runs[^1] = runs[^1] with { Text = text };
                return;
            }

            runs.RemoveAt(runs.Count - 1);
        }
    }

    // Blank lines always end a paragraph; inside one, a sentence end does once it is long enough.
    private static List<(int Start, int End)> Paragraphs(string text)
    {
        var paragraphs = new List<(int, int)>();
        var start = -1;
        var words = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            var from = i;
            var wideStop = false;
            while (!wideStop && i < text.Length && !char.IsWhiteSpace(text[i]))
            {
                wideStop = IsWideStop(text[i++]);
            }

            // A Japanese or Chinese sentence ends with no space after it; its closing marks stay with it.
            while (wideStop && i < text.Length && (IsWideStop(text[i]) || IsClosingMark(text[i])))
            {
                i++;
            }

            start = start < 0 ? from : start;
            words++;
            var next = i;
            var breaks = 0;
            while (next < text.Length && char.IsWhiteSpace(text[next]))
            {
                breaks += text[next++] == '\n' ? 1 : 0;
            }

            var longSentence = wideStop
                ? i - start >= ParagraphCharacters
                : words >= ParagraphWords && EndsSentence(text[from..i]);
            if (next == text.Length || breaks > 1 || longSentence)
            {
                paragraphs.Add((start, i));
                start = -1;
                words = 0;
            }
        }

        return paragraphs;
    }

    private static bool EndsSentence(string word)
    {
        var end = word.Length;
        while (end > 0 && IsClosingMark(word[end - 1]))
        {
            end--;
        }

        return end > 0 && word[end - 1] is '.' or '!' or '?' or '\u2026';
    }

    private static bool IsWideStop(char c) => c is '\u3002' or '\uff01' or '\uff1f';

    private static bool IsClosingMark(char c) =>
        c is '"' or '\'' or ')' or ']' or '\u2019' or '\u201d' or '\u00bb' or '\u300d' or '\u300f' or '\uff09';
}
