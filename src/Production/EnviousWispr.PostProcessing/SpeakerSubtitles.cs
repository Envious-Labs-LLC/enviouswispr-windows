using EnviousWispr.Core.Speakers;

namespace EnviousWispr.PostProcessing;

/// <summary>Who said which characters of the text a subtitle file is cut from. Ref: #836.</summary>
public static class SpeakerSubtitles
{
    /// <param name="cleaned">Whether the subtitles carry the words as shown; otherwise as they were before AI polish.</param>
    public static IReadOnlyList<SubtitleSpeakerSegment> Segments(SpeakerLabels labels, bool cleaned)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var segments = new SubtitleSpeakerSegment[labels.Turns.Count];
        var start = 0;
        for (var index = 0; index < segments.Length; index++)
        {
            var turn = labels.Turns[index];
            var (from, to) = cleaned ? (start, start + turn.Text.Length) : (turn.Start, turn.End);
            segments[index] = new SubtitleSpeakerSegment(
                from,
                to,
                turn.Voice.ToString(System.Globalization.CultureInfo.InvariantCulture),
                labels.ShownNameOf(turn.Voice));
            start += turn.Text.Length + SpeakerLabels.TurnSeparator.Length;
        }

        return segments;
    }
}
