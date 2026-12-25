namespace EnviousWispr.Core.Diagnostics;

/// <summary>A recording the speech check judged to hold nobody speaking, so no engine ran (#552).</summary>
/// <remarks>
/// TWO NUMBERS AND NOTHING ELSE, so that a wrong verdict can be recognised in the field: a long recording
/// or a score just under the line says to look again.
/// </remarks>
public sealed record SpeechCheckDiagnostic(int AudioMilliseconds, int HighestScorePercent)
{
    public const int MaximumAudioMilliseconds = 86_400_000;

    public bool IsWithinBounds() =>
        AudioMilliseconds is >= 0 and <= MaximumAudioMilliseconds &&
        HighestScorePercent is >= 0 and <= 100;
}
