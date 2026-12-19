using System.Globalization;
using System.Text;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Pipeline.Meetings;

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

    public static string ComposePlainTranscript(IReadOnlyList<MeetingTranscriptTurn> turns)
    {
        ArgumentNullException.ThrowIfNull(turns);
        if (turns.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var turn in turns)
        {
            if (string.IsNullOrWhiteSpace(turn.Text))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.AppendLine();
            }

            sb.Append('[')
                .Append(FormatClock(turn.StartMs))
                .Append("] ")
                .Append(turn.Track.SpeakerLabel())
                .Append(": ")
                .Append(turn.Text.Trim());
        }

        return sb.ToString();
    }

    public static (string BodyText, IReadOnlyList<SubtitleSpeakerSegment> Speakers, TranscriptTimingSidecar? Sidecar) BuildSubtitleInputs(
        IReadOnlyList<MeetingTranscriptTurn> turns,
        long mediaDurationMs)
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
                turn.Track.SpeakerPrefix(),
                turn.Track.SpeakerLabel(),
                startMs,
                endMs));
            pieces.Add(new TimedTranscriptPiece(text, startMs, endMs));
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
