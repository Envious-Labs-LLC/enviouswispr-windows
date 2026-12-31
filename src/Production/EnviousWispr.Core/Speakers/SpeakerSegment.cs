namespace EnviousWispr.Core.Speakers;

/// <summary>A stretch of a recording in which one voice speaks. Stretches of different voices may overlap. Ref: #836.</summary>
/// <param name="Voice">The voice's number in this recording, from 1; it says nothing about who the person is.</param>
public sealed record SpeakerSegment(int Voice, long StartMs, long EndMs);
