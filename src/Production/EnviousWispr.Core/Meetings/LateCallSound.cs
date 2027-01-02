namespace EnviousWispr.Core.Meetings;

/// <summary>
/// A short sound on the call side well after the call let go of the microphone is some other program, not the
/// meeting. More than a blip may be people still talking, and then everything stays.
/// </summary>
public static class LateCallSound
{
    public const long AfterReleaseMs = 3_000;
    public const long LongestBlipMs = 2_000;

    public static void LeaveOut(List<MeetingTranscriptTurn> turns, long? micReleasedMs)
    {
        ArgumentNullException.ThrowIfNull(turns);
        if (micReleasedMs is not { } released)
        {
            return;
        }

        bool IsLate(MeetingTranscriptTurn turn) =>
            turn.Track == MeetingTrackKind.System && turn.StartMs > released + AfterReleaseMs;

        if (turns.Where(IsLate).Sum(turn => turn.EndMs - turn.StartMs) <= LongestBlipMs)
        {
            turns.RemoveAll(IsLate);
        }
    }
}
