using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Presentation;

/// <summary>One turn as a person reads it.</summary>
/// <param name="Voice">Whose turn; <see cref="SpeakerTurn.Both"/> for words nobody in particular is given.</param>
/// <param name="Colour">Which of the speaker colours, from 0; null for words nobody in particular is given.</param>
public sealed record SpeakerTurnRow(string Name, string Time, string Text, int? Colour, int Voice)
{
    /// <summary>What a screen reader calls the row.</summary>
    public override string ToString() => $"{Name}, {Time}: {Text}";
}

/// <summary>One voice in the list where names are typed.</summary>
/// <param name="colour">Which of the speaker colours; null for one that has none.</param>
/// <param name="defaultName">What it is called while it has no name, where that is not "Speaker N".</param>
public sealed class SpeakerPersonRow(int voice, int? colour, string typed, string? defaultName = null)
{
    public int Voice { get; } = voice;

    public int? Colour { get; } = colour;

    /// <summary>The name the person gave this voice; empty while it is still "Speaker N".</summary>
    public string Typed { get; set; } = typed;

    /// <summary>What the voice is called while it has no name.</summary>
    public string DefaultName { get; } = defaultName ?? Loc.Format("Speaker {0}", voice);

    /// <summary>Names to pick from for this voice, as read from the call; none where nothing was read.</summary>
    public IReadOnlyList<string> Offered { get; init; } = [];

    public override string ToString() => Typed.Length == 0 ? DefaultName : Typed;
}

/// <summary>How a transcript with speakers reads on screen, on the clipboard and in a text file. Ref: #836.</summary>
public static class SpeakerTranscriptPresentation
{
    public const int ColourCount = 6;

    public static string FailedSentence => Loc.T("Couldn't add speaker labels to this recording.");

    public static string DidNotFinishSentence => Loc.T("Speaker detection didn't finish for this recording.");

    public static string NoWordTimesSentence => Loc.T("Speaker labels need the Parakeet or Whisper model.");

    public static string NamePlaceholder => Loc.T("Speaker name");

    public static string CallNamesLabel => Loc.T("Names from the call");

    public static string RenameName => Loc.T("Rename speaker");

    public static string NameNotSavedSentence => Loc.T("Couldn't save the name.");

    /// <summary>How many voices the list of names shows before it is asked for the rest.</summary>
    public const int PeopleShownAtFirst = 3;

    public static string ShowMore(int hidden) => Loc.Format("Show {0} more", hidden);

    public static string ShowLess => Loc.T("Show less");

    /// <summary>The voices heard, each once, in the order they are numbered.</summary>
    public static IReadOnlyList<SpeakerPersonRow> People(SpeakerLabels labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        return
        [
            .. labels.Turns.Select(turn => turn.Voice)
                .Where(voice => voice != SpeakerTurn.Both)
                .Distinct()
                .Order()
                .Select(voice => new SpeakerPersonRow(voice, ColourOf(voice), labels.Names.GetValueOrDefault(voice, string.Empty))),
        ];
    }

    /// <summary>Which of the speaker colours a voice numbered from 1 has.</summary>
    public static int ColourOf(int voice) => (voice - 1) % ColourCount;

    public static string Count(SpeakerLabels labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var voices = labels.Turns.Select(turn => turn.Voice).Where(voice => voice != SpeakerTurn.Both).Distinct().Count();
        return Loc.Plural(voices, "{0} speaker", "{0} speakers");
    }

    /// <summary>The result's heading, with the number of speakers after it when there are any.</summary>
    public static string Heading(string? saved, SpeakerLabels? labels) =>
        labels is null ? saved ?? Loc.T("Transcript") : $"{saved ?? Loc.T("Transcript")} \u00b7 {Count(labels)}";

    /// <summary>The turns, as cleaned up or, with <paramref name="asHeard"/>, as they were before AI polish.</summary>
    public static IReadOnlyList<SpeakerTurnRow> Rows(SpeakerLabels labels, string unpolished, bool asHeard = false)
    {
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(unpolished);
        return
        [
            .. labels.Turns.Select(turn => new SpeakerTurnRow(
                labels.ShownNameOf(turn.Voice),
                Clock(turn.StartMs),
                asHeard ? unpolished[turn.Start..turn.End] : turn.Text,
                turn.Voice == SpeakerTurn.Both ? null : ColourOf(turn.Voice),
                turn.Voice)),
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
