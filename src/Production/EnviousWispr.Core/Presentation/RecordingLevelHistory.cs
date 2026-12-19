namespace EnviousWispr.Core.Presentation;

/// <summary>
/// The last second of microphone levels, one per bar of the recording pill's meter.
/// </summary>
/// <remarks>
/// A HISTORY, NOT A MIRROR, AND THAT IS THE WHOLE DIFFERENCE. The meter this replaces drove every
/// bar from the CURRENT level through a sine wave, so all twenty-four carried the same one number
/// dressed up differently and the shape of what somebody had just said was nowhere on screen.
///
/// A TYPE RATHER THAN THREE FIELDS ON THE WINDOW, because the behaviour worth checking is the
/// sequence: what a second sample does to the first, what a sample too soon does to neither, and
/// what a reset leaves behind. None of that is checkable while it lives inside a window that needs a
/// display to exist, which is how the first version of these tests ended up asking whether the
/// SOURCE FILE mentioned a field.
///
/// THE CLOCK IS PASSED IN, so a test can drive the cadence by hand rather than sleeping through it.
/// </remarks>
public sealed class RecordingLevelHistory
{
    /// <summary>How many levels are kept, which is how many bars the meter draws.</summary>
    /// <remarks>macOS draws twenty-four and this matches it, so the two meters read the same.</remarks>
    public const int Capacity = 24;

    /// <summary>How often a level is taken.</summary>
    /// <remarks>
    /// FIFTY MILLISECONDS, WHICH IS macOS'S FIGURE AND ALSO THE ONLY ONE THAT WORKS. Capture reports
    /// a level per audio buffer, roughly two hundred times a second, so keeping every one would
    /// scroll a second of speech past in an eighth of a second and read as noise. Twenty-four at
    /// this rate is about the last second, which is the span somebody can recognise as the sentence
    /// they just said.
    /// </remarks>
    public static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>The quietest level the meter shows at all, in decibels below full scale.</summary>
    /// <remarks>
    /// SIXTY DECIBELS IS THE RANGE A LEVEL METER USUALLY SPANS, and it is also where a real room's
    /// noise floor sits comfortably below the bottom bar rather than lighting it.
    /// </remarks>
    public const float FloorDecibels = -60f;

    /// <summary>Turns a raw level into the nought-to-one a bar height is drawn from.</summary>
    /// <remarks>
    /// DECIBELS, BECAUSE A SQUARE ROOT WAS NOT ENOUGH AND THE ARITHMETIC SAYS SO. Ordinary speech
    /// measured on this hardware sits at a root-mean-square of about 0.004. Through the old
    /// sqrt(level * 4) that became 0.125, which on a twenty-four bar rail is a bar three tenths of a
    /// pixel off the floor at ordinary scaling - technically moving, visually flat, and reported by
    /// a person with a screen as a dead meter. Hearing is logarithmic and so is every meter people
    /// are used to reading; the same 0.004 through this is 0.20, which is visibly off the floor.
    ///
    /// A FLOOR RATHER THAN A CURVE THAT REACHES ZERO. Below sixty decibels down there is nothing
    /// worth drawing, and mapping that region onto the bottom bar would light the meter in a silent
    /// room and destroy the one reading that matters: that nothing is arriving.
    ///
    /// NOT-A-NUMBER IS SILENCE, AND IT HAS TO BE CAUGHT HERE RATHER THAN LATER. Math.Max and
    /// Math.Clamp both hand NaN straight back, so a level nobody could measure would pass every
    /// range check and arrive as an opacity and a height that no layout can draw. Infinity is the
    /// same problem wearing a different value.
    /// </remarks>
    public static float Normalize(float level)
    {
        if (!float.IsFinite(level) || level <= 0f)
        {
            return 0f;
        }

        var decibels = 20f * MathF.Log10(level);
        return Math.Clamp((decibels - FloorDecibels) / -FloorDecibels, 0f, 1f);
    }

    private readonly float[] _levels = new float[Capacity];
    private TimeSpan? _lastSampleAt;

    /// <summary>The kept levels, oldest first.</summary>
    public IReadOnlyList<float> Levels => _levels;

    /// <summary>
    /// Offers one level, and says whether it was kept.
    /// </summary>
    /// <param name="level">The level, clamped into 0 to 1.</param>
    /// <param name="now">A monotonic reading. Only differences are used.</param>
    /// <returns>True when the level was appended and the meter should be redrawn.</returns>
    public bool Sample(float level, TimeSpan now)
    {
        var steps = 1;
        if (_lastSampleAt is { } last)
        {
            var elapsed = now - last;
            if (elapsed < SampleInterval)
            {
                return false;
            }

            steps = (int)Math.Min(Capacity, elapsed.Ticks / SampleInterval.Ticks);
        }

        _lastSampleAt = now;

        // OLDEST FALLS OFF THE LEFT, NEWEST ARRIVES ON THE RIGHT, advancing by elapsed 50 ms slots so
        // dispatch stalls never leave stale speech peaks frozen in place or jump back when UI resumes.
        if (steps < Capacity)
        {
            Array.Copy(_levels, steps, _levels, 0, Capacity - steps);
            if (steps > 1)
            {
                Array.Clear(_levels, Capacity - steps, steps - 1);
            }
        }
        else
        {
            Array.Clear(_levels, 0, Capacity - 1);
        }

        // NOT-A-NUMBER SURVIVES A CLAMP, WHICH IS THE ONE VALUE THAT MUST NOT REACH A BAR HEIGHT.
        // Math.Clamp hands NaN straight back, and a NaN height is a layout the pill cannot draw.
        // Silence is the honest reading of a level nobody could measure.
        _levels[^1] = float.IsNaN(level) ? 0f : Math.Clamp(level, 0f, 1f);
        return true;
    }

    /// <summary>Forgets everything, so a new recording starts on an empty meter.</summary>
    /// <remarks>
    /// THE PREVIOUS SENTENCE MUST NOT BE ON SCREEN DURING THIS ONE. Leaving the last recording's
    /// shape up shows somebody words they have already finished saying as though they were still
    /// saying them.
    /// </remarks>
    public void Reset()
    {
        Array.Clear(_levels);
        _lastSampleAt = null;
    }
}

/// <summary>
/// Tracks monotonic meter render cadence and smoothly shifts/decays bar levels toward the silence
/// floor when UI dispatch stalls or skips frames, ensuring zero per-frame heap allocations (#5383).
/// </summary>
public sealed class RecordingMeterDrain
{
    /// <summary>Grace period (2 live poll intervals = 100 ms) matching macOS before stale bars start draining.</summary>
    public static readonly TimeSpan DrainGraceInterval = TimeSpan.FromTicks(RecordingLevelHistory.SampleInterval.Ticks * 2);

    /// <summary>Exponential per-second decay applied smoothly across stalled intervals.</summary>
    public const double DecayRatePerSecond = 8.0;

    private const float FloorRestEpsilon = 0.001f;

    private readonly float[] _displayedLevels = new float[RecordingLevelHistory.Capacity];
    private readonly float[] _lastSourceLevels = new float[RecordingLevelHistory.Capacity];
    private TimeSpan? _lastUpdatedAt;
    private TimeSpan? _lastSourceChangedAt;
    private long _accumulatedStallTicks;
    private bool _hasActiveEnergy;
    private bool _drainedSinceLastSourceChange;

    /// <summary>Current rendered 0..1 levels per bar (oldest left, newest right).</summary>
    public IReadOnlyList<float> DisplayedLevels => _displayedLevels;

    /// <summary>Clears all cached meter state back to rest for a new recording.</summary>
    public void Reset()
    {
        Array.Clear(_displayedLevels);
        Array.Clear(_lastSourceLevels);
        _lastUpdatedAt = null;
        _lastSourceChangedAt = null;
        _accumulatedStallTicks = 0;
        _hasActiveEnergy = false;
        _drainedSinceLastSourceChange = false;
    }

    /// <summary>Immediately flattens displayed bars to the floor (e.g. silent-mic notice).</summary>
    public void Flatten()
    {
        Array.Clear(_displayedLevels);
        _accumulatedStallTicks = 0;
        _hasActiveEnergy = false;
        _drainedSinceLastSourceChange = false;
    }

    /// <summary>
    /// Updates displayed levels for the latest history snapshot at monotonic <paramref name="now"/>,
    /// draining smoothly toward floor if the snapshot stayed stale past <see cref="DrainGraceInterval"/>
    /// and never jumping backward to stale peaks after catch-up.
    /// </summary>
    /// <returns>True if displayed heights changed and the visual strip should be reconciled.</returns>
    public bool Advance(IReadOnlyList<float> sourceLevels, TimeSpan now)
    {
        ArgumentNullException.ThrowIfNull(sourceLevels);
        var count = Math.Min(RecordingLevelHistory.Capacity, sourceLevels.Count);
        if (_lastUpdatedAt is null)
        {
            SyncDirect(sourceLevels, count);
            _lastUpdatedAt = now;
            _lastSourceChangedAt = now;
            _accumulatedStallTicks = 0;
            _drainedSinceLastSourceChange = false;
            return true;
        }

        var sourceChanged = false;
        for (var i = 0; i < count; i++)
        {
            var normalized = SanitizeLevel(sourceLevels[i]);
            if (normalized != _lastSourceLevels[i])
            {
                sourceChanged = true;
                break;
            }
        }

        if (sourceChanged)
        {
            var active = false;
            for (var i = 0; i < count; i++)
            {
                var incoming = SanitizeLevel(sourceLevels[i]);
                _lastSourceLevels[i] = incoming;

                // After a stalled UI interval already drained older bars toward floor, keep older
                // slots clamped at or below their decayed heights so catching up never jumps backward
                // to stale peaks while the newest slot reflects the fresh reading.
                var target = _drainedSinceLastSourceChange && i < count - 1
                    ? Math.Min(_displayedLevels[i], incoming)
                    : incoming;
                _displayedLevels[i] = target;
                if (target > 0f)
                {
                    active = true;
                }
            }

            _hasActiveEnergy = active;
            _lastUpdatedAt = now;
            _lastSourceChangedAt = now;
            _accumulatedStallTicks = 0;
            _drainedSinceLastSourceChange = false;
            return true;
        }

        return AdvanceIfStalled(now);
    }

    /// <summary>
    /// Smoothly advances and decays previously drawn bars toward baseline floor when UI polls arrive
    /// late without a new history reading.
    /// </summary>
    /// <returns>True when at least one bar changed and needs redraw.</returns>
    public bool AdvanceIfStalled(TimeSpan now)
    {
        if (!_hasActiveEnergy || _lastUpdatedAt is not { } lastDraw)
        {
            _lastUpdatedAt = now;
            return false;
        }

        var stallBaseline = _lastSourceChangedAt ?? lastDraw;
        if (now - stallBaseline < DrainGraceInterval)
        {
            return false;
        }

        var dt = now - lastDraw;
        if (dt <= TimeSpan.Zero)
        {
            return false;
        }

        _lastUpdatedAt = now;
        _accumulatedStallTicks += dt.Ticks;
        var intervalTicks = RecordingLevelHistory.SampleInterval.Ticks;
        var shift = (int)Math.Min(RecordingLevelHistory.Capacity, _accumulatedStallTicks / intervalTicks);
        if (shift > 0)
        {
            _accumulatedStallTicks -= shift * intervalTicks;
            if (shift < RecordingLevelHistory.Capacity)
            {
                Array.Copy(_displayedLevels, shift, _displayedLevels, 0, RecordingLevelHistory.Capacity - shift);
                Array.Clear(_displayedLevels, RecordingLevelHistory.Capacity - shift, shift);
            }
            else
            {
                Array.Clear(_displayedLevels);
            }
        }

        var decayFactor = MathF.Exp((float)(-DecayRatePerSecond * dt.TotalSeconds));
        var active = false;
        for (var i = 0; i < RecordingLevelHistory.Capacity; i++)
        {
            var decayed = _displayedLevels[i] * decayFactor;
            if (decayed < FloorRestEpsilon)
            {
                decayed = 0f;
            }
            else
            {
                active = true;
            }

            _displayedLevels[i] = decayed;
        }

        _hasActiveEnergy = active;
        _drainedSinceLastSourceChange = true;
        return true;
    }

    private void SyncDirect(IReadOnlyList<float> sourceLevels, int count)
    {
        var active = false;
        for (var i = 0; i < RecordingLevelHistory.Capacity; i++)
        {
            var value = i < count ? SanitizeLevel(sourceLevels[i]) : 0f;
            _lastSourceLevels[i] = value;
            _displayedLevels[i] = value;
            if (value > 0f)
            {
                active = true;
            }
        }

        _hasActiveEnergy = active;
    }

    private static float SanitizeLevel(float level) =>
        float.IsFinite(level) ? Math.Clamp(level, 0f, 1f) : 0f;
}
