using System.Globalization;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation.TranscribeFile;

/// <summary>What the media must do after a call to <see cref="FilePlayerRules"/>: move, then run or stand still.</summary>
/// <param name="SeekTo">Null stays where it is.</param>
/// <param name="Run">Null keeps running or standing still.</param>
public readonly record struct FilePlayerOrder(TimeSpan? SeekTo, bool? Run)
{
    public static FilePlayerOrder None => default;
}

/// <summary>
/// Every decision of the file player that needs no Windows media: which late answer still counts, what plays next,
/// where it starts again. The service carries out the orders. Ref: #924.
/// </summary>
/// <remarks>
/// USED ON ONE THREAD, the window's. Only <see cref="Moves"/> is read from others: a media event notes it when it is
/// raised, so an end that was on its way when the person moved elsewhere is told apart from a real one.
/// </remarks>
public sealed class FilePlayerRules
{
    /// <summary>How far a place reported during a seek may lie from where it goes and still count as arrived.</summary>
    private static readonly TimeSpan NearEnough = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Reports to wait for a move to arrive, about a second. Windows never says that it arrived for some formats, and
    /// it may land further off than <see cref="NearEnough"/>.
    /// </summary>
    private const int MostReportsOnTheWay = 20;

    private long _generation;
    private long _moves;
    private bool _opening;
    private bool _ready;
    private bool _canSeek;
    private bool _hasVideo;
    private bool _starting;
    private bool _running;
    private bool _ended;
    private int _onTheWay;
    private TimeSpan _position;
    private TimeSpan _duration;
    private string? _problem;
    private (TimeSpan Start, TimeSpan End)[]? _parts;
    private int _part;

    /// <summary>The speeds offered, slowest first.</summary>
    public static IReadOnlyList<double> Speeds { get; } = [0.75, 1, 1.25, 1.5, 2];

    public static TimeSpan SkipStep { get; } = TimeSpan.FromSeconds(15);

    public double Speed { get; private set; } = 1;

    /// <summary>Grows with every move to another place.</summary>
    public long Moves => Volatile.Read(ref _moves);

    /// <summary><c>IsPlaying</c> is already true for a file that starts as soon as it is open, so it can be taken back.</summary>
    public FilePlayerSnapshot Snapshot =>
        new(_ready, _running, _ended, _ready && _canSeek, _ready && _hasVideo, _position, _duration, Speed, _problem);

    /// <summary>A file is being opened. Everything that belongs to an earlier one stops counting.</summary>
    /// <returns>The generation its answers must carry.</returns>
    public long Open(TimeSpan startAt)
    {
        Forget();
        _opening = true;
        _position = NotNegative(startAt);
        return _generation;
    }

    /// <summary>The speed is kept for the next file.</summary>
    public void Close() => Forget();

    /// <summary>Whether an answer from the media still belongs to the file in hand.</summary>
    public bool Accepts(long generation) => generation == _generation && (_opening || _ready);

    public FilePlayerOrder Opened(long generation, TimeSpan duration, bool canSeek, bool hasVideo)
    {
        if (!Accepts(generation) || !_opening)
        {
            return FilePlayerOrder.None;
        }

        _opening = false;
        _ready = true;
        _duration = NotNegative(duration);
        _canSeek = canSeek;
        _hasVideo = hasVideo;
        _position = canSeek ? Clamp(_position) : TimeSpan.Zero;
        _ended = AtEnd;

        if (_parts is { } parts)
        {
            return StartParts(parts);
        }

        var order = _running ? Start() : FilePlayerOrder.None;
        return order.SeekTo is null && _position > TimeSpan.Zero ? order with { SeekTo = MoveTo(_position) } : order;
    }

    /// <summary>The file cannot be opened or stopped playing. Its length and place stay on the screen.</summary>
    public void Failed(long generation)
    {
        if (!Accepts(generation))
        {
            return;
        }

        var (position, duration) = (_position, _duration);
        Forget();
        (_position, _duration) = (position, duration);
        _problem = Loc.T("The recording can't be played right now.");
    }

    /// <summary>
    /// Somebody wants sound. True when it may start: then tell the other players to stop, and call
    /// <see cref="Play"/> or <see cref="PlayOnly"/>, which do nothing if this player was stopped meanwhile.
    /// </summary>
    public bool AskToStart()
    {
        _starting = _opening || _ready;
        return _starting;
    }

    public FilePlayerOrder Play()
    {
        if (!TakeStart())
        {
            return FilePlayerOrder.None;
        }

        _parts = null;
        _running = true;
        return _opening ? FilePlayerOrder.None : Start();
    }

    /// <summary>Plays these parts in order, then stands still at the end of the last one.</summary>
    public FilePlayerOrder PlayOnly(IReadOnlyList<(TimeSpan Start, TimeSpan End)> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (!TakeStart())
        {
            return FilePlayerOrder.None;
        }

        if (!_opening)
        {
            return StartParts(parts);
        }

        _parts = [.. parts];
        _running = true;
        return FilePlayerOrder.None;
    }

    /// <summary>Also takes back a start that is still under way, and ends playing only some parts.</summary>
    public FilePlayerOrder Pause()
    {
        _starting = false;
        _parts = null;
        if (!_running)
        {
            return FilePlayerOrder.None;
        }

        _running = false;
        return _ready ? new(null, false) : FilePlayerOrder.None;
    }

    /// <summary>
    /// Playing goes on from there and standing still stays so. At the very end nothing is left to hear: it stops there,
    /// and the next Play starts over.
    /// </summary>
    public FilePlayerOrder Seek(TimeSpan position)
    {
        if (_opening)
        {
            _parts = null;
            _position = NotNegative(position);
            return FilePlayerOrder.None;
        }

        if (!_ready || !_canSeek)
        {
            return FilePlayerOrder.None;
        }

        _parts = null;
        var target = MoveTo(Clamp(position));
        _ended = AtEnd;
        if (!_ended)
        {
            return new(target, null);
        }

        _running = false;
        return new(target, false);
    }

    public FilePlayerOrder Skip(TimeSpan by) => Seek(_position + by);

    /// <summary>Takes the nearest speed that is offered.</summary>
    public void SetSpeed(double speed)
    {
        if (double.IsFinite(speed))
        {
            Speed = Speeds.MinBy(offered => Math.Abs(offered - speed));
        }
    }

    /// <summary>The media says where it is, many times a second while it plays.</summary>
    public FilePlayerOrder Progress(long generation, TimeSpan position)
    {
        if (!Accepts(generation) || !_ready || !_running)
        {
            return FilePlayerOrder.None;
        }

        // The old place is still reported for a moment after a seek. Taken as real it would end a part at once.
        if (_onTheWay > 0 && (position - _position).Duration() > NearEnough)
        {
            _onTheWay--;
            return FilePlayerOrder.None;
        }

        _onTheWay = 0;
        _position = Clamp(position);
        return _parts is { } parts && _position >= parts[_part].End ? NextPart(parts) : FilePlayerOrder.None;
    }

    public void SeekCompleted(long generation)
    {
        if (Accepts(generation))
        {
            _onTheWay = 0;
        }
    }

    /// <param name="moves"><see cref="Moves"/> when the media raised its end.</param>
    public FilePlayerOrder Ended(long generation, long moves)
    {
        if (!Accepts(generation) || !_ready || moves != _moves)
        {
            return FilePlayerOrder.None;
        }

        _onTheWay = 0;
        if (_duration > TimeSpan.Zero)
        {
            _position = _duration;
        }

        if (_running && _parts is { } parts && NextPart(parts) is { SeekTo: not null } next)
        {
            return next with { Run = true };
        }

        _parts = null;
        _running = false;
        _ended = true;
        return new(null, false);
    }

    /// <summary>How far one press of an arrow key moves.</summary>
    public static TimeSpan KeyStep(TimeSpan duration) =>
        TimeSpan.FromSeconds(Math.Clamp(duration.TotalSeconds / 20, 1, 15));

    /// <summary>A speed such as "1.25×", with the comma where the app's language writes one.</summary>
    public static string SpeedText(double speed, string language)
    {
        var text = speed.ToString("0.##", CultureInfo.InvariantCulture) + "×";
        return language is "de" or "es" or "fr" ? text.Replace('.', ',') : text;
    }

    private bool AtEnd => _duration > TimeSpan.Zero && _position >= _duration;

    private FilePlayerOrder Start()
    {
        if (!_ended && !AtEnd)
        {
            return new(null, true);
        }

        _ended = false;
        // Media that cannot be moved starts over by itself when it is played after its end.
        if (!_canSeek)
        {
            _position = TimeSpan.Zero;
            return new(null, true);
        }

        return new(MoveTo(TimeSpan.Zero), true);
    }

    private FilePlayerOrder StartParts(IReadOnlyList<(TimeSpan Start, TimeSpan End)> parts)
    {
        var kept = !_canSeek
            ? []
            : parts.Select(part => (Start: Clamp(part.Start), End: Clamp(part.End)))
                .Where(part => part.End > part.Start)
                .ToArray();
        _parts = kept.Length > 0 ? kept : null;
        _running = kept.Length > 0;
        if (!_running)
        {
            return new(null, false);
        }

        _part = 0;
        _ended = false;
        return new(MoveTo(kept[0].Start), true);
    }

    private FilePlayerOrder NextPart((TimeSpan Start, TimeSpan End)[] parts)
    {
        var heard = parts[_part];
        if (++_part < parts.Length)
        {
            var next = parts[_part];
            // No gap between the two: a seek would only be heard as a click.
            return next.Start >= heard.Start && next.Start <= _position && next.End > _position
                ? FilePlayerOrder.None
                : new(MoveTo(next.Start), null);
        }

        _parts = null;
        _running = false;
        _ended = AtEnd;
        return new(null, false);
    }

    private TimeSpan MoveTo(TimeSpan position)
    {
        _position = position;
        _onTheWay = MostReportsOnTheWay;
        Interlocked.Increment(ref _moves);
        return position;
    }

    private bool TakeStart()
    {
        var wanted = _starting && (_opening || _ready);
        _starting = false;
        return wanted;
    }

    private void Forget()
    {
        _generation++;
        _opening = _ready = _canSeek = _hasVideo = _starting = _running = _ended = false;
        _onTheWay = 0;
        _position = _duration = TimeSpan.Zero;
        _problem = null;
        _parts = null;
        _part = 0;
    }

    private TimeSpan Clamp(TimeSpan position)
    {
        var from = NotNegative(position);
        return _duration > TimeSpan.Zero && from > _duration ? _duration : from;
    }

    private static TimeSpan NotNegative(TimeSpan time) => time > TimeSpan.Zero ? time : TimeSpan.Zero;
}

/// <summary>
/// The shape of a recording's sound, built while it is read and never larger than a few thousand bytes, however long
/// the recording is and whatever length the file claims.
/// </summary>
public sealed class SoundShape
{
    /// <summary>This far below the loudest part a bar is flat, as on the Mac.</summary>
    private const double FloorDecibels = 35;

    private const int Most = 1_024;

    private readonly double[] _power = new double[Most];
    private int _count;
    private long _perLevel = 320;
    private double _sum;
    private long _inSum;

    public void Add(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
        {
            _sum += (double)sample * sample;
            if (++_inSum == _perLevel)
            {
                Keep();
            }
        }
    }

    /// <summary>Loudness from 0 to 1 in equal steps of time; null when there was no sound to read.</summary>
    public IReadOnlyList<float>? Levels()
    {
        var power = _power.Take(_count).ToList();
        if (_inSum > 0)
        {
            power.Add(_sum / _inSum);
        }

        if (power.Count == 0)
        {
            return null;
        }

        var loudest = power.Max();
        return [.. power.Select(level => loudest <= 0 || level <= 0
            ? 0f
            : (float)Math.Max(0, 1 + (10 * Math.Log10(level / loudest) / FloorDecibels)))];
    }

    /// <summary>As many bars as fit: each is the loudest level it stands for.</summary>
    public static float[] Fit(IReadOnlyList<float>? levels, int bars)
    {
        var fitted = new float[Math.Max(0, bars)];
        if (levels is not { Count: > 0 })
        {
            return fitted;
        }

        for (var bar = 0; bar < fitted.Length; bar++)
        {
            var from = (int)((long)bar * levels.Count / fitted.Length);
            var to = Math.Max(from + 1, (int)((long)(bar + 1) * levels.Count / fitted.Length));
            for (var level = from; level < to; level++)
            {
                fitted[bar] = Math.Max(fitted[bar], Math.Clamp(levels[level], 0f, 1f));
            }
        }

        return fitted;
    }

    private void Keep()
    {
        _power[_count++] = _sum / _inSum;
        _sum = 0;
        _inSum = 0;
        if (_count < Most)
        {
            return;
        }

        // Full: every two levels become one that stands for twice the time.
        for (var level = 0; level < Most / 2; level++)
        {
            _power[level] = (_power[2 * level] + _power[(2 * level) + 1]) / 2;
        }

        _count = Most / 2;
        _perLevel *= 2;
    }
}
