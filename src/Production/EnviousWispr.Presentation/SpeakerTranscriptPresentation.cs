using System.Globalization;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Presentation;

/// <summary>One turn as a person reads it.</summary>
/// <param name="Colour">Which of the speaker colours, from 0; null for words nobody in particular is given.</param>
public sealed record SpeakerTurnRow(string Name, string Time, string Text, int? Colour)
{
    /// <summary>What a screen reader calls the row.</summary>
    public override string ToString() => $"{Name}, {Time}: {Text}";
}

/// <summary>How a transcript with speakers reads on screen, on the clipboard and in a text file. Ref: #836.</summary>
public static class SpeakerTranscriptPresentation
{
    public const int ColourCount = 6;

    public const string FailedSentence = "Couldn't add speaker labels to this recording.";

    public const string DidNotFinishSentence = "Speaker detection didn't finish for this recording.";

    public const string NoWordTimesSentence = "Speaker labels need the Parakeet or Whisper model.";

    public static string Count(SpeakerLabels labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var voices = labels.Turns.Select(turn => turn.Voice).Where(voice => voice != SpeakerTurn.Both).Distinct().Count();
        return string.Create(CultureInfo.InvariantCulture, $"{voices} speakers");
    }

    /// <summary>The result's heading, with the number of speakers after it when there are any.</summary>
    public static string Heading(string? saved, SpeakerLabels? labels) =>
        labels is null ? saved ?? "Transcript" : $"{saved ?? "Transcript"} \u00b7 {Count(labels)}";

    /// <summary>The turns, as cleaned up or, with <paramref name="asHeard"/>, as they were before AI polish.</summary>
    public static IReadOnlyList<SpeakerTurnRow> Rows(SpeakerLabels labels, string unpolished, bool asHeard = false)
    {
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(unpolished);
        return
        [
            .. labels.Turns.Select(turn => new SpeakerTurnRow(
                labels.NameOf(turn.Voice),
                Clock(turn.StartMs),
                asHeard ? unpolished[turn.Start..turn.End] : turn.Text,
                turn.Voice == SpeakerTurn.Both ? null : (turn.Voice - 1) % ColourCount)),
        ];
    }

    /// <summary>"Speaker 1 (0:05)" over each turn's words, a blank line between turns, as on macOS.</summary>
    public static string Document(SpeakerLabels labels, string unpolished, bool asHeard = false) =>
        string.Join(
            SpeakerLabels.TurnSeparator,
            Rows(labels, unpolished, asHeard).Select(row => $"{row.Name} ({row.Time})\n{row.Text}"));

    /// <summary>Minutes and seconds into the recording, with hours once it has them.</summary>
    public static string Clock(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{time.Minutes}:{time.Seconds:D2}");
    }
}
