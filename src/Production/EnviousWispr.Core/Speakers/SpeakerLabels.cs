using EnviousWispr.Core.Localization;
using EnviousWispr.Core.History;

namespace EnviousWispr.Core.Speakers;

/// <summary>One stretch of a transcript said by one voice. Ref: #836.</summary>
/// <param name="Voice">From 1 in the order the voices are first heard; <see cref="Both"/> for words no one voice can be given.</param>
/// <param name="Start">
/// Where the stretch starts in the transcript it was cut from, in UTF-16 units: in History, the text before AI polish.
/// </param>
/// <param name="End">One past where it ends.</param>
/// <param name="Text">The stretch as shown: as heard at first, then as cleaned up.</param>
public sealed record SpeakerTurn(int Voice, int Start, int End, long StartMs, long EndMs, string Text)
{
    public const int Both = 0;
}

/// <summary>Who said what in a saved transcript, and what the person called them. Ref: #836.</summary>
/// <remarks>
/// TIMES, VOICE NUMBERS AND TYPED NAMES ONLY. Nothing that describes how a voice sounds is kept anywhere.
/// </remarks>
/// <param name="TextSha256">The text the turns were cut from; turns of another text are not shown.</param>
/// <param name="Names">Voice number to the name the person typed. A voice without one is "Speaker N".</param>
public sealed record SpeakerLabels(
    string TextSha256,
    IReadOnlyList<SpeakerTurn> Turns,
    IReadOnlyDictionary<int, string> Names)
{
    /// <summary>What stands between two turns in the transcript's text.</summary>
    public const string TurnSeparator = "\n\n";

    /// <summary>The longest name a voice can be given, in UTF-16 units, as on macOS.</summary>
    public const int MaxNameLength = 60;

    /// <summary>The typed name for a voice, or "Speaker N", or "Both".</summary>
    public string NameOf(int voice) =>
        voice == SpeakerTurn.Both ? "Both"
        : Names.TryGetValue(voice, out var typed) && !string.IsNullOrWhiteSpace(typed) ? typed
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Speaker {voice}");

    /// <summary>
    /// <see cref="NameOf"/> in the app's language: the screen, Copy, the text file and subtitles. The data export
    /// keeps <see cref="NameOf"/>, which is English whatever language the app shows.
    /// </summary>
    public string ShownNameOf(int voice) =>
        voice == SpeakerTurn.Both ? Loc.T("Both")
        : Names.TryGetValue(voice, out var typed) && !string.IsNullOrWhiteSpace(typed) ? typed
        : Loc.Format("Speaker {0}", voice);

    /// <summary>
    /// These labels with a voice called what was typed; nothing typed puts "Speaker N" back. Words no one voice
    /// can be given take no name.
    /// </summary>
    public SpeakerLabels WithName(int voice, string? typed)
    {
        if (voice == SpeakerTurn.Both || Turns.All(turn => turn.Voice != voice))
        {
            return this;
        }

        var name = CleanName(typed);
        var names = new Dictionary<int, string>(Names);
        if (name.Length == 0)
        {
            names.Remove(voice);
        }
        else
        {
            names[voice] = name;
        }

        return this with { Names = names };
    }

    /// <summary>
    /// Whether a voice number means the same voice here and there: the same text, cut the same way. Polishing
    /// again keeps that; transcribing again may not.
    /// </summary>
    public bool SameVoicesAs(SpeakerLabels other) =>
        string.Equals(TextSha256, other.TextSha256, StringComparison.Ordinal) &&
        Turns.Select(turn => (turn.Voice, turn.Start, turn.End))
            .SequenceEqual(other.Turns.Select(turn => (turn.Voice, turn.Start, turn.End)));

    /// <summary>A typed name as it is kept: one line, no spaces around it, no longer than the longest.</summary>
    public static string CleanName(string? typed)
    {
        var line = string.Concat((typed ?? string.Empty).Select(letter => char.IsControl(letter) ? ' ' : letter)).Trim();
        if (line.Length <= MaxNameLength)
        {
            return line;
        }

        // Never half of a two-unit character.
        var cut = char.IsHighSurrogate(line[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
        return line[..cut].TrimEnd();
    }

    /// <summary>The transcript's text: the turns as shown, without names.</summary>
    public static string Join(IEnumerable<SpeakerTurn> turns) =>
        string.Join(TurnSeparator, turns.Select(turn => turn.Text));

    /// <summary>
    /// Whether these turns still say what the entry says. An entry whose text was written again by something that
    /// does not know about speakers (an older version of the app) keeps its text and loses its labels.
    /// </summary>
    public bool Describes(string unpolishedText, string shownText) =>
        Turns.Count > 0 &&
        CutsFit(unpolishedText.Length) &&
        string.Equals(Join(Turns), shownText, StringComparison.Ordinal) &&
        string.Equals(TextSha256, TranscriptTimingSidecar.ComputeTextSha256(unpolishedText), StringComparison.Ordinal);

    // Each turn is a piece of that text, in order. A saved place outside it would break every reader that cuts there.
    private bool CutsFit(int length)
    {
        var from = 0;
        foreach (var turn in Turns)
        {
            if (turn.Start < from || turn.End < turn.Start || turn.End > length)
            {
                return false;
            }

            from = turn.End;
        }

        return true;
    }

    // By content, so an entry read twice is still the same entry: History only writes over the one it read.
    public bool Equals(SpeakerLabels? other) =>
        other is not null &&
        string.Equals(TextSha256, other.TextSha256, StringComparison.Ordinal) &&
        Turns.SequenceEqual(other.Turns) &&
        Names.Count == other.Names.Count &&
        Names.All(name => other.Names.TryGetValue(name.Key, out var same) &&
            string.Equals(same, name.Value, StringComparison.Ordinal));

    public override int GetHashCode() => HashCode.Combine(TextSha256, Turns.Count, Names.Count);
}
