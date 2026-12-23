namespace EnviousWispr.Core.Presentation;

/// <summary>How often Live Preview may put words on screen, and when the next pass is due.</summary>
/// <remarks>
/// THE GAP FOLLOWS WHAT A PASS COSTS ON THIS MACHINE. A fixed 2,500 ms gap was chosen when a
/// processor pass cost 2.0 to 2.5 s (#99, #127), and a PC whose pass cost under 0.2 s waited it out
/// anyway, so the words trailed the speaker (#497). The preview now rests as long as the last pass
/// took, between <see cref="Floor"/> and <see cref="Ceiling"/>.
///
/// THE PERIOD RUNS FROM PASS START TO PASS START, so it is the larger of the gap and the pass's cost,
/// never their sum. A pass as slow as half the ceiling or slower paces exactly as it did before.
///
/// ON THE PROCESSOR THE PERIOD IS THREE TIMES THE PASS, not twice. A key release leaves the pass in
/// flight to finish, beside a final transcript on the same processor, so a release should rarely land
/// in one. A pass of a third of the ceiling or slower paces exactly as it did before: a slow one that
/// paced faster made long and Whisper takes paste later.
///
/// RESTING RATHER THAN RUNNING BACK TO BACK, because a pass is not free: preview is display-only,
/// never changes the final transcript, and must not spend the machine the final transcript is
/// waiting on.
/// </remarks>
public static class LivePreviewCadence
{
    /// <summary>The shortest period, however fast a pass is.</summary>
    public static readonly TimeSpan Floor = TimeSpan.FromMilliseconds(500);

    /// <summary>The floor for Whisper on a graphics card, which rewrites its newest words on most passes.</summary>
    public static readonly TimeSpan CalmFloor = TimeSpan.FromMilliseconds(750);

    /// <summary>The longest period the pacing asks for; a pass slower than this is followed at once.</summary>
    public static readonly TimeSpan Ceiling = TimeSpan.FromMilliseconds(2_500);

    /// <summary>How long to wait after a pass that took <paramref name="passCost"/>.</summary>
    /// <remarks>
    /// NEVER NEGATIVE, AND THAT IS NOT DEFENSIVENESS. A pass slower than the ceiling is normal for
    /// Whisper on a processor, and a negative span handed to `Task.Delay` would throw inside the
    /// loop, turning a slow engine into a preview that stops entirely.
    /// </remarks>
    public static TimeSpan DelayAfter(TimeSpan passCost, bool onProcessor = false, TimeSpan? floor = null)
    {
        if (passCost >= Ceiling)
        {
            return TimeSpan.Zero;
        }

        var period = passCost * (onProcessor ? 3 : 2);
        var shortest = floor ?? Floor;
        if (period < shortest)
        {
            period = shortest;
        }
        else if (period > Ceiling)
        {
            period = Ceiling;
        }

        return period > passCost ? period - passCost : TimeSpan.Zero;
    }
}
