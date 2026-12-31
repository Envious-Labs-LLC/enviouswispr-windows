namespace EnviousWispr.Core.Speakers;

/// <summary>A stretch of a recording in which one voice speaks. Stretches of different voices may overlap. Ref: #836.</summary>
/// <param name="Voice">The voice's number in this recording, from 1; it says nothing about who the person is.</param>
public sealed record SpeakerSegment(int Voice, long StartMs, long EndMs);

public enum SpeakerDetectionOutcome
{
    /// <summary>The whole recording was heard; the segments say who spoke when.</summary>
    Completed,

    /// <summary>The worker, the model or the recording could not be used.</summary>
    Failed,

    /// <summary>The worker stopped answering.</summary>
    Stalled,
}

public sealed record SpeakerDetectionResult(SpeakerDetectionOutcome Outcome, IReadOnlyList<SpeakerSegment> Segments);
