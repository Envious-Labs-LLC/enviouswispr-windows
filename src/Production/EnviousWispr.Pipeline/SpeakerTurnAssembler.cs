using EnviousWispr.Core.History;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Pipeline;

public enum SpeakerAssemblyOutcome
{
    /// <summary>Two or more voices, and the words are divided between them.</summary>
    Labelled,

    /// <summary>One voice: the transcript is shown as it always was.</summary>
    OneVoice,

    /// <summary>Two or more voices, but the speech engine gave no time for each word.</summary>
    NoWordTimes,

    /// <summary>No voice was found at all.</summary>
    NoVoices,
}

public sealed record SpeakerAssembly(SpeakerAssemblyOutcome Outcome, IReadOnlyList<SpeakerTurn> Turns);

/// <summary>Divides a transcript's words between the voices heard, by the macOS rules. Ref: #836, macOS TurnAssembler.</summary>
/// <remarks>
/// A word belongs to the voice speaking during most of it, or else to one speaking within a quarter of a second of it.
/// A short run of words that belongs to nobody joins a neighbour, a longer one only when the same voice is on both
/// sides, and what is left is marked as both rather than guessed. Every character of the transcript ends up in exactly
/// one turn.
/// </remarks>
public static class SpeakerTurnAssembler
{
    public const int NearestToleranceMs = 250;
    public const int FoldMaxWords = 4;
    public const int FoldSameVoiceMaxWords = 20;

    /// <summary>A voice heard for less than this in the whole recording is a cough or an echo, not a speaker.</summary>
    /// <remarks>
    /// WINDOWS ONLY: the model used here sometimes reports an extra voice of under a second. Chosen on 35 public
    /// recordings, then checked unchanged on 15 four-person meetings (issue 836): the voice count was right in 14
    /// of them and 0.5% of words were on a wrong voice (5.9% in the worst meeting).
    /// </remarks>
    public const long ShortestVoiceMs = 2_000;

    private const int Unknown = -1;

    public static SpeakerAssembly Assemble(
        string rawText,
        TranscriptTimingSidecar? timing,
        IReadOnlyList<SpeakerSegment> heard)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        ArgumentNullException.ThrowIfNull(heard);
        var segments = WithoutShortVoices(heard);
        var voices = segments.Select(segment => segment.Voice).Distinct().Count();
        if (voices == 0)
        {
            return new SpeakerAssembly(SpeakerAssemblyOutcome.NoVoices, []);
        }

        if (voices == 1)
        {
            return new SpeakerAssembly(SpeakerAssemblyOutcome.OneVoice, []);
        }

        if (timing is null || !timing.Spans.Any(span => span.Provenance == TranscriptTimingProvenance.Word) ||
            timing.Spans.Any(span => span.Utf16End > rawText.Length))
        {
            return new SpeakerAssembly(SpeakerAssemblyOutcome.NoWordTimes, []);
        }

        var groups = Coalesce(Group(rawText, timing.Spans, segments));
        Fold(groups);
        foreach (var group in groups.Where(group => group.Voice == Unknown))
        {
            group.Voice = SpeakerTurn.Both;
        }

        groups = Coalesce(groups);
        return groups.Where(group => group.Voice != SpeakerTurn.Both).Select(group => group.Voice).Distinct().Count() < 2
            ? new SpeakerAssembly(SpeakerAssemblyOutcome.OneVoice, [])
            : new SpeakerAssembly(SpeakerAssemblyOutcome.Labelled, Turns(rawText, groups));
    }

    public static IReadOnlyList<SpeakerSegment> WithoutShortVoices(IReadOnlyList<SpeakerSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var kept = segments
            .GroupBy(segment => segment.Voice)
            .Where(voice => voice.Sum(segment => segment.EndMs - segment.StartMs) >= ShortestVoiceMs)
            .Select(voice => voice.Key)
            .ToHashSet();
        return segments.Where(segment => kept.Contains(segment.Voice)).ToArray();
    }

    private static List<Run> Group(
        string rawText,
        IReadOnlyList<TranscriptTimingSpan> spans,
        IReadOnlyList<SpeakerSegment> segments)
    {
        // Sorted once, so each word looks only at the stretches near it: an hour holds thousands of both.
        var ordered = segments.OrderBy(segment => segment.StartMs).ThenBy(segment => segment.Voice).ToArray();
        var longest = ordered.Max(segment => segment.EndMs - segment.StartMs);
        var runs = new List<Run>(spans.Count);
        foreach (var span in spans)
        {
            var words = CountWords(rawText.AsSpan(span.Utf16Start, span.Utf16End - span.Utf16Start));
            var voice = span.Provenance == TranscriptTimingProvenance.Segment && words > 1
                ? OnlyVoice(span, ordered, longest)
                : MostSpoken(span, ordered, longest);
            runs.Add(new Run(voice, span.Utf16Start, span.StartMs, span.EndMs, Math.Max(1, words)));
        }

        return runs;
    }

    private static int MostSpoken(TranscriptTimingSpan word, SpeakerSegment[] ordered, long longest)
    {
        var best = Unknown;
        var bestOverlap = 0L;
        var nearest = Unknown;
        var nearestGap = long.MaxValue;
        foreach (var segment in Near(word, ordered, longest))
        {
            var overlap = Math.Min(word.EndMs, segment.EndMs) - Math.Max(word.StartMs, segment.StartMs);
            // The stretches come earliest first, so only a longer overlap takes the word from the one before.
            if (overlap > bestOverlap)
            {
                best = segment.Voice;
                bestOverlap = overlap;
            }

            var gap = Math.Max(segment.StartMs - word.EndMs, word.StartMs - segment.EndMs);
            if (gap <= NearestToleranceMs && gap < nearestGap)
            {
                nearest = segment.Voice;
                nearestGap = gap;
            }
        }

        return best != Unknown ? best : nearest;
    }

    /// <summary>A block of words with one time for all of them: one voice in it, or no answer.</summary>
    private static int OnlyVoice(TranscriptTimingSpan block, SpeakerSegment[] ordered, long longest)
    {
        var voices = Near(block, ordered, longest)
            .Where(segment => Math.Min(block.EndMs, segment.EndMs) > Math.Max(block.StartMs, segment.StartMs))
            .Select(segment => segment.Voice)
            .Distinct()
            .Take(2)
            .ToArray();
        return voices.Length == 1 ? voices[0] : Unknown;
    }

    private static IEnumerable<SpeakerSegment> Near(TranscriptTimingSpan span, SpeakerSegment[] ordered, long longest)
    {
        var earliest = span.StartMs - longest - NearestToleranceMs;
        var low = 0;
        var high = ordered.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (ordered[middle].StartMs < earliest)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        for (var index = low; index < ordered.Length && ordered[index].StartMs <= span.EndMs + NearestToleranceMs; index++)
        {
            yield return ordered[index];
        }
    }

    private static List<Run> Coalesce(List<Run> runs)
    {
        var joined = new List<Run>(runs.Count);
        foreach (var run in runs)
        {
            if (joined.Count > 0 && joined[^1].Voice == run.Voice)
            {
                joined[^1].TakeAfter(run);
            }
            else
            {
                joined.Add(run);
            }
        }

        return joined;
    }

    private static void Fold(List<Run> runs)
    {
        var index = 0;
        while (index < runs.Count)
        {
            var run = runs[index];
            var before = index > 0 ? runs[index - 1] : null;
            var after = index + 1 < runs.Count ? runs[index + 1] : null;
            var sameVoiceAround = before is not null && after is not null && before.Voice == after.Voice &&
                before.Voice != Unknown;
            if (run.Voice != Unknown || (before is null && after is null) ||
                (run.Words > FoldMaxWords && !(sameVoiceAround && run.Words <= FoldSameVoiceMaxWords)))
            {
                index++;
                continue;
            }

            // The nearer neighbour in time; the one before on a tie or when the times run backwards.
            var toNext = before is null ||
                (after is not null && run.StartMs >= before.EndMs && after.StartMs >= run.EndMs &&
                    after.StartMs - run.EndMs < run.StartMs - before.EndMs);
            if (toNext)
            {
                after!.TakeBefore(run);
            }
            else
            {
                before!.TakeAfter(run);
            }

            runs.RemoveAt(index);
        }
    }

    private static SpeakerTurn[] Turns(string rawText, List<Run> runs)
    {
        var numbers = new Dictionary<int, int>();
        var turns = new SpeakerTurn[runs.Count];
        for (var index = 0; index < runs.Count; index++)
        {
            var run = runs[index];
            var voice = SpeakerTurn.Both;
            if (run.Voice != SpeakerTurn.Both && !numbers.TryGetValue(run.Voice, out voice))
            {
                numbers[run.Voice] = voice = numbers.Count + 1;
            }

            // A turn runs up to where the next one starts, so words no time was found for stay with the text around them.
            var start = index == 0 ? 0 : run.Utf16Start;
            var end = index + 1 < runs.Count ? runs[index + 1].Utf16Start : rawText.Length;
            while (end > start && char.IsWhiteSpace(rawText[end - 1]))
            {
                end--;
            }

            turns[index] = new SpeakerTurn(voice, start, end, run.StartMs, run.EndMs, rawText[start..end]);
        }

        return turns;
    }

    private static int CountWords(ReadOnlySpan<char> text)
    {
        var count = 0;
        foreach (var part in text.Split(' '))
        {
            count += text[part].IsWhiteSpace() ? 0 : 1;
        }

        return count;
    }

    private sealed class Run(int voice, int utf16Start, long startMs, long endMs, int words)
    {
        public int Voice { get; set; } = voice;
        public int Utf16Start { get; private set; } = utf16Start;
        public long StartMs { get; private set; } = startMs;
        public long EndMs { get; private set; } = endMs;
        public int Words { get; private set; } = words;

        public void TakeAfter(Run later)
        {
            EndMs = Math.Max(EndMs, later.EndMs);
            Words += later.Words;
        }

        public void TakeBefore(Run earlier)
        {
            Utf16Start = earlier.Utf16Start;
            StartMs = Math.Min(StartMs, earlier.StartMs);
            Words += earlier.Words;
        }
    }
}
