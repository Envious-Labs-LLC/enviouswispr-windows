namespace EnviousWispr.Core.Distribution;

/// <summary>When a website copy looks for a new version next. It reads no clock and is used from one thread.</summary>
/// <remarks>
/// EVERY TIME IS A SPAN OF A CLOCK THAT COUNTS SLEEP, so a PC that wakes after hours is overdue at once. The look at
/// launch is made by the caller: nothing is due until it was reported, or an hour passed.
/// </remarks>
public sealed class DirectUpdateSchedule
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(60);

    // A failed look is tried again soon, then less often, so a long outage is not asked about every minute.
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
    ];

    // An answer this fresh is not asked for again only because the network came back.
    private static readonly TimeSpan FreshAnswer = TimeSpan.FromMinutes(30);

    private TimeSpan _due;
    private TimeSpan _answered;
    private int _failures;

    public DirectUpdateSchedule(TimeSpan start)
    {
        _answered = start;
        _due = start + Interval;
    }

    public bool IsDue(TimeSpan now) => now >= _due;

    public void Answered(TimeSpan now)
    {
        _answered = now;
        _failures = 0;
        _due = now + Interval;
    }

    public void Failed(TimeSpan now)
    {
        _due = now + (_failures < RetryDelays.Length ? RetryDelays[_failures] : Interval);
        if (_failures <= RetryDelays.Length)
        {
            _failures++;
        }
    }

    public void NetworkCameBack(TimeSpan now)
    {
        if (_failures > 0 || now - _answered > FreshAnswer)
        {
            _due = now;
        }
    }

    /// <summary>Whether the last look failed and there has been no answer for at least this long, counted from the start before the first one.</summary>
    public bool HasFailedFor(TimeSpan now, TimeSpan limit) => _failures > 0 && now - _answered >= limit;
}
