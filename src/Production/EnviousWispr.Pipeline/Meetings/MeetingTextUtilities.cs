using System.Globalization;
using System.Text;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Pipeline.Meetings;

/// <param name="Clock">When the block starts, as it is printed.</param>
public sealed record MeetingTranscriptBlock(string Clock, string Speaker, string Text);

/// <summary>
/// Formatting, Custom Words application, and timing sidecar helpers shared across EnviousMeet
/// transcription and export pipelines.
/// </summary>
public static class MeetingTextUtilities
{
    public static string ApplyCustomWords(
        string text,
        IReadOnlyList<CustomWordEntry> customWords)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(customWords);
        if (string.IsNullOrWhiteSpace(text) || customWords.Count == 0)
        {
            return text;
        }

        return CustomWordCorrector.Correct(text, customWords).Text;
    }

    public static IReadOnlyList<MeetingTranscriptTurn> ApplyCustomWordsToTurns(
        IReadOnlyList<MeetingTranscriptTurn> turns,
        IReadOnlyList<CustomWordEntry> customWords)
    {
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(customWords);
        if (turns.Count == 0)
        {
            return turns;
        }

        var updated = new List<MeetingTranscriptTurn>(turns.Count);
        foreach (var turn in turns)
        {
            var raw = turn.RawText ?? turn.Text;
            var corrected = ApplyCustomWords(raw, customWords).Trim();
            updated.Add(turn with
            {
                Text = corrected,
                RawText = raw,
            });
        }

        return updated;
    }

    /// <summary>A pause longer than this inside one side's words is where the other side's words can go (the Mac's rule).</summary>
    public const int TurnSplitPauseMs = 1_500;

    /// <summary>
    /// The turns of one piece of one side's audio: one for each stretch of speech, so that both sides can be put in
    /// the order people spoke. Without word times the piece stays one turn.
    /// </summary>
    public static IReadOnlyList<MeetingTranscriptTurn> SplitAtPauses(
        MeetingTrackKind track,
        string text,
        IReadOnlyList<TranscriptTokenTiming>? times,
        long pieceStartMs,
        long pieceEndMs)
    {
        ArgumentNullException.ThrowIfNull(text);
        pieceEndMs = Math.Max(pieceEndMs, pieceStartMs + 1);
        // A punctuation mark alone is not a word: an engine can time a "?" well after the speech it ends.
        var spoken = times?.Where(time => time.Text.Any(char.IsLetterOrDigit)).ToArray();
        var sidecar = spoken is { Length: > 0 }
            ? TranscriptTimingSidecarBuilder.BuildFromTokenTimings(text, spoken, (int)(pieceEndMs - pieceStartMs))
            : null;
        if (sidecar is null)
        {
            return [new(Guid.NewGuid(), track, pieceStartMs, pieceEndMs, text, text)];
        }

        var turns = new List<MeetingTranscriptTurn>();
        var run = new List<TranscriptTimingSpan>();
        long? heardUntil = null;
        foreach (var span in sidecar.Spans)
        {
            // A word whose time was only guessed says nothing about a pause.
            var heard = span.Provenance != TranscriptTimingProvenance.Estimated;
            if (heard && span.StartMs - heardUntil > TurnSplitPauseMs)
            {
                turns.Add(TimedTurn(track, text, run, pieceStartMs));
                run.Clear();
            }

            run.Add(span);
            if (heard)
            {
                heardUntil = Math.Max(heardUntil ?? 0, span.EndMs);
            }
        }

        turns.Add(TimedTurn(track, text, run, pieceStartMs));
        return turns;
    }

    private static MeetingTranscriptTurn TimedTurn(
        MeetingTrackKind track,
        string pieceText,
        List<TranscriptTimingSpan> spans,
        long pieceStartMs)
    {
        var offset = spans[0].Utf16Start;
        var text = pieceText[offset..spans[^1].Utf16End];
        // A guessed time, such as a quote mark's, must not stretch the turn beyond the words that were heard.
        var heard = spans.Where(span => span.Provenance != TranscriptTimingProvenance.Estimated).ToArray();
        var from = heard.Length > 0 ? heard.Min(span => span.StartMs) : spans[0].StartMs;
        var to = heard.Length > 0 ? heard.Max(span => span.EndMs) : spans.Max(span => span.EndMs);
        long[] timings =
        [
            .. spans.SelectMany(span => (long[])
            [
                span.Utf16Start - offset,
                pieceStartMs + Math.Clamp(span.StartMs, from, to),
                pieceStartMs + Math.Clamp(span.EndMs, from, to),
            ]),
        ];
        return new(Guid.NewGuid(), track, pieceStartMs + from, pieceStartMs + to, text, text, timings);
    }

    // Japanese and Chinese put no space after their own punctuation, nor between their characters.
    private static bool JoinsWithoutSpace(char before, char after) =>
        before is '。' or '、' or '！' or '？' or '」' or '』' || (IsKanaOrHan(before) && IsKanaOrHan(after));

    private static bool IsKanaOrHan(char character) =>
        character is (>= '\u3040' and <= '\u30FF') or (>= '\u3400' and <= '\u9FFF');

    /// <summary>The turns as they were heard, before custom words.</summary>
    public static IReadOnlyList<MeetingTranscriptTurn> AsHeard(IReadOnlyList<MeetingTranscriptTurn> turns)
    {
        ArgumentNullException.ThrowIfNull(turns);
        return [.. turns.Select(turn => turn with { Text = turn.RawText ?? turn.Text })];
    }

    /// <param name="names">The names typed for this meeting's voices; see <see cref="MeetingSpeakerLabel"/>.</param>
    /// <param name="shown">Headed in the app's language, for a person to read; what is stored stays English.</param>
    public static string ComposePlainTranscript(
        IReadOnlyList<MeetingTranscriptTurn> turns,
        IReadOnlyDictionary<int, string>? names = null,
        bool shown = false) =>
        string.Join(
            Environment.NewLine,
            ComposeTranscriptBlocks(turns, names, shown).Select(block => $"[{block.Clock}] {block.Speaker}: {block.Text}"));

    /// <summary>
    /// A meeting's stored words as a person reads them: the same lines, each headed in the app's language from its own
    /// turn. Words that are not this meeting's composed lines, such as a History row polished again, stay as they are.
    /// </summary>
    /// <param name="asHeard">The stored words are the ones from before custom words.</param>
    public static string ShownTranscript(MeetingRecord record, string stored, bool asHeard = false)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(stored);
        var turns = asHeard ? AsHeard(record.Turns) : record.Turns;
        if (turns.Count == 0)
        {
            return MeetingShownText.Sentence(stored);
        }

        // A History row too long to keep ends in "...".
        var written = ComposePlainTranscript(turns, record.SpeakerNames);
        return stored == written ||
            (stored.Length < written.Length && stored.EndsWith("...", StringComparison.Ordinal) &&
                written.AsSpan().StartsWith(stored.AsSpan(0, stored.Length - 3), StringComparison.Ordinal))
            ? ComposePlainTranscript(turns, record.SpeakerNames, shown: true)
            : MeetingShownText.Sentence(stored);
    }

    /// <summary>The transcript as it is read, one block at a time: the export and a sent note both print these.</summary>
    public static IReadOnlyList<MeetingTranscriptBlock> ComposeTranscriptBlocks(
        IReadOnlyList<MeetingTranscriptTurn> turns,
        IReadOnlyDictionary<int, string>? names = null,
        bool shown = false)
    {
        ArgumentNullException.ThrowIfNull(turns);
        var blocks = new List<MeetingTranscriptBlock>();
        var words = new StringBuilder();
        MeetingTranscriptTurn? block = null;
        foreach (var turn in turns)
        {
            if (string.IsNullOrWhiteSpace(turn.Text))
            {
                continue;
            }

            // One speaker's neighbouring stretches of speech read as one block. Past a minute it may end, but only at
            // a sentence's end. Turns without word times were not split at pauses and are printed as they are.
            if (block is { TextTimings: not null } && turn.TextTimings is not null && turn.Track == block.Track && turn.Voice == block.Voice &&
                (turn.EndMs - block.StartMs <= MeetingAudioFormat.SegmentSeconds * 1000L || !".?!…。？！".Contains(words[^1])))
            {
                var next = turn.Text.Trim();
                if (!JoinsWithoutSpace(words[^1], next[0]))
                {
                    words.Append(' ');
                }

                words.Append(next);
                continue;
            }

            Close();
            block = turn;
            words.Clear().Append(turn.Text.Trim());
        }

        Close();
        return blocks;

        void Close()
        {
            if (block is not null)
            {
                var speaker = shown
                    ? MeetingShownText.Speaker(block.Track, block.Voice, names)
                    : MeetingSpeakerLabel.Of(block.Track, block.Voice, names);
                blocks.Add(new(FormatClock(block.StartMs), speaker, words.ToString()));
            }
        }
    }

    // A turn's stored timings, as the engine timings the subtitle timing is built from.
    private static List<TranscriptTokenTiming>? StoredTimings(MeetingTranscriptTurn turn)
    {
        var text = turn.RawText ?? turn.Text;
        if (turn.TextTimings is not { Count: > 0 } timings || timings.Count % 3 != 0)
        {
            return null;
        }

        var tokens = new List<TranscriptTokenTiming>(timings.Count / 3);
        for (var i = 0; i < timings.Count; i += 3)
        {
            var from = timings[i];
            var to = i + 3 < timings.Count ? timings[i + 3] : text.Length;
            if (from < 0 || to <= from || to > text.Length)
            {
                return null;
            }

            tokens.Add(new TranscriptTokenTiming(
                text[(int)from..(int)to].Trim(),
                TimeSpan.FromMilliseconds(timings[i + 1]),
                TimeSpan.FromMilliseconds(timings[i + 2]),
                EndMeasured: true));
        }

        return tokens;
    }

    public static (string BodyText, IReadOnlyList<SubtitleSpeakerSegment> Speakers, TranscriptTimingSidecar? Sidecar) BuildSubtitleInputs(
        IReadOnlyList<MeetingTranscriptTurn> turns,
        long mediaDurationMs,
        IReadOnlyDictionary<int, string>? names = null,
        bool shown = false)
    {
        ArgumentNullException.ThrowIfNull(turns);
        if (turns.Count == 0)
        {
            return (string.Empty, [], null);
        }

        var bodyBuilder = new StringBuilder();
        var speakers = new List<SubtitleSpeakerSegment>(turns.Count);
        var pieces = new List<TimedTranscriptPiece>(turns.Count);

        foreach (var turn in turns)
        {
            var text = turn.Text.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (bodyBuilder.Length > 0)
            {
                bodyBuilder.AppendLine();
            }

            var startOffset = bodyBuilder.Length;
            bodyBuilder.Append(text);
            var endOffset = bodyBuilder.Length;

            var startMs = (int)Math.Clamp(turn.StartMs, 0, int.MaxValue - 1);
            var endMs = (int)Math.Clamp(Math.Max(turn.EndMs, startMs + 500L), startMs + 1L, int.MaxValue);
            speakers.Add(new SubtitleSpeakerSegment(
                startOffset,
                endOffset,
                turn.Voice is { } voice
                    ? string.Create(CultureInfo.InvariantCulture, $"{turn.Track.SpeakerPrefix()}{voice}")
                    : turn.Track.SpeakerPrefix(),
                shown
                    ? MeetingShownText.Speaker(turn.Track, turn.Voice, names)
                    : MeetingSpeakerLabel.Of(turn.Track, turn.Voice, names),
                startMs,
                endMs));
            pieces.Add(new TimedTranscriptPiece(text, startMs, endMs, StoredTimings(turn)));
        }

        var bodyText = bodyBuilder.ToString();
        if (bodyText.Length == 0)
        {
            return (string.Empty, [], null);
        }

        var boundMs = (int)Math.Clamp(Math.Max(mediaDurationMs, pieces[^1].EndMs), 1, int.MaxValue);
        var sidecar = TranscriptTimingSidecarBuilder.Build(bodyText, pieces, boundMs);
        return (bodyText, speakers, sidecar);
    }

    public static string SpeakerPrefix(this MeetingTrackKind track) => track switch
    {
        MeetingTrackKind.Microphone => "mic",
        MeetingTrackKind.System => "sys",
        _ => "spk",
    };

    public static string FormatClock(long milliseconds)
    {
        var clamped = Math.Max(0, milliseconds);
        var span = TimeSpan.FromMilliseconds(clamped);
        return span.TotalHours >= 1
            ? string.Format(
                CultureInfo.InvariantCulture,
                "{0}:{1:D2}:{2:D2}",
                (int)span.TotalHours,
                span.Minutes,
                span.Seconds)
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0:D2}:{1:D2}",
                span.Minutes,
                span.Seconds);
    }
}
