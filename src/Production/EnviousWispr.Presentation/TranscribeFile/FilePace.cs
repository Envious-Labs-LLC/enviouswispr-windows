using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation.TranscribeFile;

/// <summary>
/// How long a file takes, from what was measured on this PC and nothing else: with no measurement there is no
/// estimate. Ref: #924.
/// </summary>
public static class FilePace
{
    /// <summary>Seconds of work per minute of audio, or null when the sample does not cover what will run.</summary>
    public static double? SecondsPerAudioMinute(FilePaceSample? sample, bool polishing)
    {
        if (sample is null || sample.Audio <= TimeSpan.Zero || (polishing && sample.Polishing is null))
        {
            return null;
        }

        var work = sample.Transcribing + sample.FindingSpeakers + (polishing ? sample.Polishing!.Value : TimeSpan.Zero);
        return work > TimeSpan.Zero ? work.TotalSeconds / sample.Audio.TotalMinutes : null;
    }

    /// <summary>How long the whole run should take.</summary>
    /// <param name="cleanAgain">Only AI polish runs, over words already there.</param>
    public static TimeSpan? Expected(FilePaceSample? sample, TimeSpan? audio, bool polishing, bool cleanAgain = false)
    {
        if (audio is not { } length || length <= TimeSpan.Zero)
        {
            return null;
        }

        if (cleanAgain)
        {
            return polishing && sample is { Polishing: { } cleaning } && sample.Audio > TimeSpan.Zero
                ? cleaning * (length / sample.Audio)
                : null;
        }

        return SecondsPerAudioMinute(sample, polishing) is { } pace
            ? TimeSpan.FromSeconds(pace * length.TotalMinutes)
            : null;
    }

    /// <summary>Set up's line under the file, or null while this PC has no measured pace.</summary>
    public static string? EstimateText(FilePaceSample? sample, TimeSpan? audio, bool polishing, bool cleanAgain = false) =>
        Expected(sample, audio, polishing, cleanAgain) is not { } expected ? null
        : Minutes(expected) switch
        {
            0 => Loc.T("Ready in under a minute"),
            1 => Loc.T("Ready in about a minute"),
            var minutes => Loc.Format("Ready in about {0} minutes", minutes),
        };

    public static string LeftText(TimeSpan left) => Minutes(left) switch
    {
        0 => Loc.T("under a minute left"),
        1 => Loc.T("about a minute left"),
        var minutes => Loc.Format("about {0} minutes left", minutes),
    };

    public static string LeftTitle(TimeSpan left) => Minutes(left) switch
    {
        0 => Loc.T("Under a minute left"),
        1 => Loc.T("About a minute left"),
        var minutes => Loc.Format("About {0} minutes left", minutes),
    };

    public static string TotalTitle(TimeSpan total) => Minutes(total) switch
    {
        0 => Loc.T("Under a minute in total"),
        1 => Loc.T("About a minute in total"),
        var minutes => Loc.Format("About {0} minutes in total", minutes),
    };

    private static int Minutes(TimeSpan time) => (int)Math.Round(time.TotalMinutes, MidpointRounding.AwayFromZero);
}

/// <summary>The time left in one run. A number once shown goes down or stays, never up. One per run.</summary>
/// <param name="expected">The whole run's estimate from the last run with this model, or null.</param>
public sealed class FileTimeLeft(TimeSpan? expected)
{
    private readonly Measure _transcribing = new(minimumLandings: 3);
    private readonly Measure _cleaning = new(minimumLandings: 1);

    /// <summary>The Working page's heading: the total until the cleanup has a pace, then the time left.</summary>
    public string? Title =>
        Capped(_cleaning.Left) is { } left ? FilePace.LeftTitle(left)
        : expected is { } whole ? FilePace.TotalTitle(whole)
        : null;

    /// <summary>The time left in transcribing, or null until it has been measured.</summary>
    /// <param name="now">Time since the run started.</param>
    public TimeSpan? Transcribing(TimeSpan audioDone, TimeSpan audioTotal, TimeSpan now) =>
        _transcribing.Observe(audioDone.TotalSeconds, audioTotal.TotalSeconds, now);

    /// <summary>The time left in the cleanup, never above the whole run's estimate, or null until measured.</summary>
    public TimeSpan? Cleaning(int sectionsDone, int sectionsTotal, TimeSpan now) =>
        Capped(_cleaning.Observe(sectionsDone, sectionsTotal, now));

    // One wait, one number: the heading and the cleanup row must not disagree.
    private TimeSpan? Capped(TimeSpan? left) => expected is { } total && total < left ? total : left;

    private sealed class Measure(int minimumLandings)
    {
        /// <summary>How much has to be done between two arrivals before a number is believed.</summary>
        private const double UnitsNeeded = 3;

        private double? _seen;
        private (double Units, TimeSpan At)? _first;
        private int _landings;

        public TimeSpan? Left { get; private set; }

        // The first count seen is where measuring begins, not something that took any time.
        public TimeSpan? Observe(double done, double total, TimeSpan now)
        {
            var arrived = _seen is { } before && done > before;
            _seen = _seen is { } most ? Math.Max(most, done) : done;
            if (arrived)
            {
                _first ??= (done, now);
                _landings++;
                var (units, at) = _first.Value;
                if (_landings >= minimumLandings && done - units >= UnitsNeeded && now > at && total > done)
                {
                    var left = (now - at) * ((total - done) / (done - units));
                    Left = Left is { } shown && shown < left ? shown : left;
                }
            }

            return total > done ? Left : null;
        }
    }
}
