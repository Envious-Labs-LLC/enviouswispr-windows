namespace EnviousWispr.Presentation.TranscribeFile;

// The moving pictures of Transcribe a File (#924), copied from the macOS keyframes. Every picture is a pure
// function of time; a null time is the finished still picture, which a PC with animations off shows.

/// <summary>A stop of a loop: <see cref="At"/> in percent of the loop.</summary>
public readonly record struct FileStop(double At, double Value)
{
    public static implicit operator FileStop((double At, double Value) stop) => new(stop.At, stop.Value);
}

public static class FileKeyframes
{
    /// <summary>Where <paramref name="time"/> falls in a loop of <paramref name="period"/> seconds, in percent.</summary>
    public static double Percent(double time, double period) => time % period / period * 100;

    public static double Value(double percent, params ReadOnlySpan<FileStop> stops)
    {
        if (stops.Length == 0)
        {
            return 0;
        }

        if (percent <= stops[0].At)
        {
            return stops[0].Value;
        }

        for (var i = 1; i < stops.Length; i++)
        {
            var from = stops[i - 1];
            var to = stops[i];
            if (percent <= to.At)
            {
                if (to.At <= from.At)
                {
                    return to.Value;
                }

                var fraction = (percent - from.At) / (to.At - from.At);
                return from.Value + ((to.Value - from.Value) * fraction * fraction * (3 - (2 * fraction)));
            }
        }

        return stops[^1].Value;
    }

    /// <summary>There and back again, 0 to 1, <paramref name="half"/> seconds each way.</summary>
    public static double Swing(double time, double half) => (1 - Math.Cos(time / half * Math.PI)) / 2;
}

/// <summary>Card 1: the filler words are crossed out, the wand tips, and the clean words appear.</summary>
public readonly record struct FilePolishMoment(
    double FillerOpacity,
    double FillerDrop,
    double FirstStrike,
    double SecondStrike,
    double WandDegrees,
    double Arrow,
    double ArrowOpacity,
    double ArrowHead,
    double ArrowHeadShift,
    double LightPosition,
    double LightOpacity,
    double FirstCleanOpacity,
    double SecondCleanOpacity,
    double Glow,
    double Halo)
{
    public const double Period = 8;

    public static FilePolishMoment Still { get; } = new(0.46, 0, 1, 1, 0, 1, 1, 1, 0, 0, 0, 1, 1, 1, 0.45);

    public static FilePolishMoment At(double? time)
    {
        if (time is not { } seconds)
        {
            return Still;
        }

        var p = FileKeyframes.Percent(seconds, Period);
        return new(
            FileKeyframes.Value(p, (0, 0), (7, 0.95), (20, 0.95), (36, 0.46), (92, 0.46), (100, 0)),
            FileKeyframes.Value(p, (0, 4), (7, 0), (92, 0), (100, 4)),
            FileKeyframes.Value(p, (16, 0), (27, 1), (99, 1), (100, 0)),
            FileKeyframes.Value(p, (22, 0), (34, 1), (99, 1), (100, 0)),
            FileKeyframes.Value(p, (22, 0), (31, -13), (42, 9), (54, 0)),
            FileKeyframes.Value(p, (30, 0), (47, 1), (99, 1), (100, 0)),
            FileKeyframes.Value(p, (0, 0), (30, 1), (92, 1), (99, 0)),
            FileKeyframes.Value(p, (42, 0), (50, 1), (92, 1), (99, 0)),
            // Back to its start only once the head cannot be seen.
            FileKeyframes.Value(p, (42, 1), (50, 0), (99, 0), (100, 1)),
            FileKeyframes.Value(p, (38, 0), (60, 1), (100, 0)),
            FileKeyframes.Value(p, (38, 0), (41, 0.9), (56, 0.9), (60, 0)),
            CleanOpacity(p, 46),
            CleanOpacity(p, 53),
            FileKeyframes.Value(p, (46, 0.15), (66, 1), (84, 0.6), (100, 0.15)),
            FileKeyframes.Value(p, (22, 0.45), (38, 1), (60, 0.45)));
    }

    private static double CleanOpacity(double p, double start) =>
        FileKeyframes.Value(p, (start, 0.1), (start + 15, 1), (92, 1), (100, 0.1));
}

/// <summary>A sound bar of card 2.</summary>
public readonly record struct FileSpeakerBar(double Opacity, double Scale);

/// <summary>Card 2: the recording plays left to right and the label of whoever speaks lights up.</summary>
public static class FileSpeakersMotion
{
    public const double Period = 9;
    public const int BarsPerWave = 39;
    public const int TurnCount = 3;

    // The recording plays between these percents of the loop.
    private const double PlayStart = 4;
    private const double PlayEnd = 90;

    private static readonly (double Start, double End, int Speaker)[] Turns =
    [
        (0, 0.345, 0), (0.355, 0.655, 1), (0.665, 1, 0),
    ];

    public static int TurnSpeaker(int turn) => Turns[turn].Speaker;

    /// <summary>Which turn a place on a wave belongs to, or -1 for the silence between turns.</summary>
    public static int TurnAt(int place)
    {
        var u = (double)place / (BarsPerWave - 1);
        for (var i = 0; i < Turns.Length; i++)
        {
            if (u >= Turns[i].Start && u <= Turns[i].End)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>How tall the bar at a place is at full, in the picture's units.</summary>
    public static double FullHeight(int place)
    {
        var turn = TurnAt(place);
        if (turn < 0)
        {
            return 0;
        }

        var (start, end, speaker) = Turns[turn];
        var u = (double)place / (BarsPerWave - 1);
        var swell = Math.Pow(Math.Max(0, Math.Sin(Math.PI * (u - start) / (end - start))), 1.05);
        return 3 + (33 * swell * (0.3 + (0.7 * Math.Abs(Math.Sin((place * 2.1) + (speaker * 1.9) + 0.4)))));
    }

    public static FileSpeakerBar Bar(int place, double? time)
    {
        if (time is not { } seconds)
        {
            return new(1, 1);
        }

        var p = FileKeyframes.Percent(seconds, Period);
        var start = PlayPercent((double)place / (BarsPerWave - 1)) - 1.5;
        var settled = Math.Min(start + 10, 99);
        var hold = Math.Max(94, settled);
        var from = Math.Max(start, 0);
        return new(
            FileKeyframes.Value(p, (from, 0.42), (start + 2.5, 1), (hold, 1), (100, 0.42)),
            FileKeyframes.Value(p, (from, 0.6), (start + 2.5, 1.14), (start + 6, 0.88), (settled, 1), (hold, 1), (100, 0.6)));
    }

    /// <summary>How lit a speaker's name beside their wave is.</summary>
    public static double NameLit(int speaker, double? time)
    {
        if (time is not { } seconds)
        {
            return 0;
        }

        var p = FileKeyframes.Percent(seconds, Period);
        var (a0, b0) = Marks(0);
        var (a1, b1) = Marks(1);
        var (a2, b2) = Marks(2);
        return speaker == 0
            ? FileKeyframes.Value(p, (0, 0), (a0 + 3, 1), (b0, 1), (b0 + 5, 0), (a2 - 1, 0), (a2 + 4, 1), (b2, 1), (b2 + 6, 0))
            : FileKeyframes.Value(p, (a1 - 1, 0), (a1 + 4, 1), (b1, 1), (b1 + 5, 0));
    }

    public static double TurnLit(int turn, double? time)
    {
        if (time is not { } seconds)
        {
            return 1;
        }

        var (start, _) = Marks(turn);
        return FileKeyframes.Value(FileKeyframes.Percent(seconds, Period), (start + 2, 0), (start + 11, 1), (94, 1), (100, 0));
    }

    /// <summary>Where the playing line is, 0 to 1. It moves at an even speed.</summary>
    public static double Playhead(double? time)
    {
        if (time is not { } seconds)
        {
            return 0;
        }

        var played = (FileKeyframes.Percent(seconds, Period) - PlayStart) / (PlayEnd - PlayStart);
        return played is >= 0 and <= 1 ? played : 0;
    }

    public static double PlayheadOpacity(double? time) => time is not { } seconds
        ? 0
        : FileKeyframes.Value(
            FileKeyframes.Percent(seconds, Period),
            (PlayStart, 0), (PlayStart + 4, 1), (PlayEnd - 4, 1), (PlayEnd, 0));

    private static double PlayPercent(double u) => PlayStart + ((PlayEnd - PlayStart) * u);

    private static (double Start, double End) Marks(int turn) => (PlayPercent(Turns[turn].Start), PlayPercent(Turns[turn].End));
}

/// <summary>A subtitle leaving the video for the file.</summary>
public readonly record struct FileSubtitleFlight(double Opacity, double X, double Y, double ScaleX, double ScaleY);

/// <summary>Card 3: subtitles come on in time, and each one goes into the file.</summary>
public readonly record struct FileSubtitleMoment(
    double Played,
    double PlayedOpacity,
    double FirstCaption,
    double SecondCaption,
    double FirstCaptionStart,
    double FirstCaptionEnd,
    double SecondCaptionStart,
    double SecondCaptionEnd,
    FileSubtitleFlight FirstFlight,
    FileSubtitleFlight SecondFlight,
    double FileFlash,
    double ArrowLift,
    double Glow)
{
    public const double Period = 10;

    private const double FirstAt = 3;
    private const double SecondAt = 52;

    public static FileSubtitleMoment Still { get; } =
        new(0.4, 1, 1, 0, 1, 1, 1, 1, new(0, 0, 0, 1, 1), new(0, 0, 0, 1, 1), 0, 0, 0.6);

    public static FileSubtitleMoment At(double? time)
    {
        if (time is not { } seconds)
        {
            return Still;
        }

        var p = FileKeyframes.Percent(seconds, Period);
        return new(
            // An even speed, like a real progress line. It is back at the start only once it cannot be seen.
            Math.Min(p / 96, 1),
            FileKeyframes.Value(p, (0, 0), (1, 1), (96, 1), (100, 0)),
            Caption(p, FirstAt),
            Caption(p, SecondAt),
            Words(p, FirstAt, FirstAt, FirstAt + 6),
            Words(p, FirstAt, FirstAt + 7, FirstAt + 14),
            Words(p, SecondAt, SecondAt, SecondAt + 6),
            Words(p, SecondAt, SecondAt + 7, SecondAt + 14),
            Flight(p, FirstAt),
            Flight(p, SecondAt),
            FileKeyframes.Value(p, (43, 0), (48, 0.34), (58, 0), (92, 0), (97, 0.34), (100, 0)),
            FileKeyframes.Value(p, (43, 0), (47, -3.5), (53, 0), (92, 0), (96, -3.5), (100, 0)),
            FileKeyframes.Value(p, (43, 0.6), (49, 1), (60, 0.6), (92, 0.6), (97, 1), (100, 0.6)));
    }

    private static double Caption(double p, double start) =>
        FileKeyframes.Value(p, (start, 0), (start + 1, 1), (start + 37, 1), (start + 41, 0));

    // The words empty again only once the subtitle cannot be seen.
    private static double Words(double p, double start, double from, double full) =>
        FileKeyframes.Value(p, (from, 0), (full, 1), (start + 41, 1), (start + 42, 0));

    private static FileSubtitleFlight Flight(double p, double start)
    {
        var away = start + 37;
        return new(
            FileKeyframes.Value(p, (away - 6, 0), (away - 1, 0.34), (away + 6, 0.42), (away + 9, 0)),
            FileKeyframes.Value(p, (away - 1, 0), (away + 6, 70), (away + 9, 105), (100, 0)),
            FileKeyframes.Value(p, (away - 1, 0), (away + 6, -12), (away + 9, -10), (100, 0)),
            FileKeyframes.Value(p, (away - 1, 1), (away + 6, 0.55), (away + 9, 0.3), (100, 1)),
            FileKeyframes.Value(p, (away - 1, 1), (away + 6, 0.62), (away + 9, 0.4), (100, 1)));
    }
}

/// <summary>The drifting sheets of the drop panel.</summary>
public static class FileSheetsMotion
{
    public const int SoundBars = 6;

    /// <summary>The drift of a back sheet, 0 to 1. The two drift half a loop apart.</summary>
    public static double? BackDrift(double? time, bool film) =>
        time is { } t ? FileKeyframes.Swing(film ? t + 2.6 : t, 2.6) : null;

    public static double Lift(double? drift) => drift is { } d ? 2 - (5 * d) : 0;

    public static double Tip(double? drift) => drift is { } d ? -1 + (2 * d) : 0;

    public static double FrontLift(double? time) => time is { } t ? -2 + (4.5 * FileKeyframes.Swing(t, 3.05)) : 0;

    public static double Beat(int bar, double? time) =>
        time is { } t ? 0.62 + (0.38 * FileKeyframes.Swing(t + (bar * 0.27), 0.95)) : 1;
}

/// <summary>A bar of sound on its way into the lips.</summary>
public readonly record struct FileSoundBar(double Opacity, double Height);

/// <summary>A card of text lines on its way out of the lips.</summary>
public readonly record struct FileTextCard(double Opacity, double Scale);

/// <summary>The Working page: sound flows into the lips, and cards of text lines come out.</summary>
public static class FileWorkingMotion
{
    /// <summary>Points per second the sound and the cards move.</summary>
    public const double Speed = 8.5;
    public const double BarPitch = 8;
    public const double BarWidth = 4.6;
    public const double SweepSeconds = 1.4;
    public const int TimelineParts = 120;

    // Bar heights of a voice, repeated. Not measured from the file.
    private static readonly double[] Wave =
    [
        0.54, 0.13, 0.15, 0.92, 1.0, 0.94, 1.0, 0.79, 0.79, 0.58, 0.76, 0.46, 0.77, 0.6, 0.76, 0.8,
        0.68, 0.69, 0.71, 0.94, 0.47, 0.78, 0.72, 0.32, 0.74, 0.31, 0.51, 0.3, 0.72, 0.7, 0.66, 0.8,
        0.82, 0.67, 0.69, 0.67, 0.81, 0.75, 0.67, 0.82, 0.6, 0.94, 0.62, 0.91, 0.71, 0.64, 0.55,
    ];

    public static double Flow(double? time) => (time ?? 0) * Speed;

    public static double Wrap(double value, double length)
    {
        var rest = value % length;
        return rest < 0 ? rest + length : rest;
    }

    public static int Wrap(int value, int count) => ((value % count) + count) % count;

    /// <summary>The bar drawn at <paramref name="x"/> of a run of sound that ends at <paramref name="end"/>.</summary>
    public static FileSoundBar SoundBar(double x, int bar, double end, double sceneHeight)
    {
        var along = x / end;
        var shrink = Unit((along - 0.72) / 0.28);
        var level = Wave[Wrap(bar, Wave.Length)];
        return new(
            Unit(along * 4) * (1 - (shrink * shrink)),
            Math.Max(4, level * sceneHeight * 0.74 * (1 - (0.62 * shrink * shrink))));
    }

    public static FileTextCard TextCard(double x, double start, double width, double sceneWidth)
    {
        var grown = 1 - Math.Pow(1 - Unit((x - start + 30) / (width * 0.8)), 3);
        var alpha = Unit((x - start + 20) / 40)
            * (1 - Unit((x + width - (sceneWidth - (width * 0.55))) / (width * 0.55)));
        return new(alpha, 0.55 + (0.45 * grown));
    }

    /// <summary>Whether a part of the timeline is transcribed yet.</summary>
    public static bool IsHeard(int part, double heardFraction) => part < heardFraction * TimelineParts;

    /// <summary>Where the moving third of an unknown-length bar starts, in parts of the bar: off the left to off the right.</summary>
    public static double Sweep(double time) => (time % SweepSeconds / SweepSeconds * (4.0 / 3)) - (1.0 / 3);

    private static double Unit(double value) => Math.Clamp(value, 0, 1);
}
