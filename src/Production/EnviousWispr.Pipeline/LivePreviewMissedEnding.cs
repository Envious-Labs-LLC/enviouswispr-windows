namespace EnviousWispr.Pipeline;

/// <summary>
/// Keeps the last words on the screen for a moment when one preview pass misses them.
/// </summary>
/// <remarks>
/// NOT HEARD THIS TIME IS NOT THE SAME AS NEVER SAID. Whisper hears a soft whisper in one pass and misses it in the
/// next. In a replay of 96 runs, two seconds of patience took out nearly half of these blinks; waiting longer won
/// little and left more misheard words up. DISPLAY ONLY: the stabilizer and the final text never see this.
/// </remarks>
public sealed class LivePreviewMissedEnding
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    private string _screen = string.Empty;
    private int _screenFromSample;
    private TimeSpan? _missedSince;

    /// <summary>The text to show: the new one, or the one on the screen while its ending may only have been missed.</summary>
    /// <param name="committedThroughSample">A commit replaces the words before it, so its text always shows at once.</param>
    public string Show(string text, int committedThroughSample, TimeSpan heardAt)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        if (committedThroughSample == _screenFromSample && OnlyItsEndingIsMissing(text))
        {
            _missedSince ??= heardAt;
            if (heardAt - _missedSince.Value < Patience)
            {
                return _screen;
            }
        }

        _screen = text;
        _screenFromSample = committedThroughSample;
        _missedSince = null;
        return text;
    }

    private bool OnlyItsEndingIsMissing(string text)
    {
        var now = LivePreviewAgreementStabilizer.TokenizeUnits(text);
        var before = LivePreviewAgreementStabilizer.TokenizeUnits(_screen);
        return now.Count < before.Count &&
            now.Select(word => word.Key).SequenceEqual(before.Take(now.Count).Select(word => word.Key), StringComparer.Ordinal);
    }
}
