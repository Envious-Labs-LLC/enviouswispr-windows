namespace EnviousWispr.Core.Speakers;

/// <summary>One stretch of a transcript said by one voice. Ref: #836.</summary>
/// <param name="Voice">From 1 in the order the voices are first heard; <see cref="Both"/> for words no one voice can be given.</param>
/// <param name="RawStart">Where the stretch starts in the transcript as the speech engine wrote it, in UTF-16 units.</param>
/// <param name="RawEnd">One past where it ends.</param>
/// <param name="Text">The stretch as shown: as heard at first, then as cleaned up.</param>
public sealed record SpeakerTurn(int Voice, int RawStart, int RawEnd, long StartMs, long EndMs, string Text)
{
    public const int Both = 0;
}

/// <summary>Who said what in a saved transcript, and what the person called them. Ref: #836.</summary>
/// <remarks>
/// TIMES, VOICE NUMBERS AND TYPED NAMES ONLY. Nothing that describes how a voice sounds is kept anywhere.
/// </remarks>
/// <param name="RawTextSha256">The text the turns were cut from; turns of another text are not shown.</param>
/// <param name="Names">Voice number to the name the person typed. A voice without one is "Speaker N".</param>
public sealed record SpeakerLabels(
    string RawTextSha256,
    IReadOnlyList<SpeakerTurn> Turns,
    IReadOnlyDictionary<int, string> Names);
