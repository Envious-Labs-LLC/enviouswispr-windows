using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Pipeline.Meetings;

/// <summary>A meeting that is being recorded, and how far into it we are.</summary>
public readonly record struct MeetingMoment(Guid MeetingId, TimeSpan Elapsed);

/// <summary>
/// Looks at the call page twice a second while a meeting records, pausing while a dictation runs, and keeps who the
/// page showed talking. It never touches the recording: a read that fails is one look missed, and after three in a
/// row it stops looking for the rest of this meeting.
/// </summary>
public sealed class MeetingCallNamesCoordinator : IAsyncDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(10);
    private const int FailuresBeforeGivingUp = 3;
    private const int MostTheClockMovesBetweenLooks = 3;
    // A running clock shows each second for one second, so it is seen unchanged for little more than that.
    private static readonly TimeSpan LongestOneSecondIsSeen = TimeSpan.FromMilliseconds(1250);

    private readonly ICallPageReader _reader;
    private readonly Func<MeetingMoment?> _moment;
    private readonly Func<bool> _isDictationActive;
    private readonly Func<Guid, CallSpeakerLog, CancellationToken, Task> _save;
    private readonly Action<CallPageRead>? _onChange;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _pollInterval;
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private Task _loop = Task.CompletedTask;

    public MeetingCallNamesCoordinator(
        ICallPageReader reader,
        Func<MeetingMoment?> moment,
        Func<bool> isDictationActive,
        Func<Guid, CallSpeakerLog, CancellationToken, Task> save,
        Action<CallPageRead>? onChange = null,
        TimeProvider? timeProvider = null,
        TimeSpan? pollInterval = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _moment = moment ?? throw new ArgumentNullException(nameof(moment));
        _isDictationActive = isDictationActive ?? throw new ArgumentNullException(nameof(isDictationActive));
        _save = save ?? throw new ArgumentNullException(nameof(save));
        _onChange = onChange;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pollInterval = pollInterval ?? PollInterval;
    }

    public void StartSession()
    {
        lock (_gate)
        {
            _stop?.Cancel();
            _stop?.Dispose();
            _stop = new CancellationTokenSource();
            _reader.Reset();
            _loop = RunAsync(_loop, _stop.Token);
        }
    }

    /// <summary>Stops looking and writes what the meeting's page showed.</summary>
    public Task StopSessionAsync()
    {
        lock (_gate)
        {
            _stop?.Cancel();
            _stop?.Dispose();
            _stop = null;
            return _loop;
        }
    }

    public async ValueTask DisposeAsync() => await StopSessionAsync().ConfigureAwait(false);

    private async Task RunAsync(Task previous, CancellationToken stop)
    {
        // The recording before this one writes its names first.
        await previous.ConfigureAwait(false);
        var session = new Session();
        try
        {
            while (!stop.IsCancellationRequested && session.FailuresInARow < FailuresBeforeGivingUp)
            {
                await LookAsync(session, stop).ConfigureAwait(false);
                if (session.Unsaved && _timeProvider.GetElapsedTime(session.SavedAt) >= SaveEvery)
                {
                    await SaveAsync(session).ConfigureAwait(false);
                }

                await Task.Delay(_pollInterval, _timeProvider, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            _onChange?.Invoke(CallPageRead.Without(CallPageStatus.Failed, $"stopped: {exception.GetType().Name}"));
        }

        if (session.Unsaved)
        {
            await SaveAsync(session).ConfigureAwait(false);
        }
    }

    private async Task LookAsync(Session session, CancellationToken stop)
    {
        if (_moment() is not { } moment || _isDictationActive())
        {
            return;
        }

        var read = await _reader.ReadAsync(stop).ConfigureAwait(false);
        if (read.Status == CallPageStatus.Busy)
        {
            return;
        }

        if (read.Status != session.Status)
        {
            session.Status = read.Status;
            _onChange?.Invoke(read);
        }

        if (read.Status != CallPageStatus.Failed)
        {
            session.FailuresInARow = 0;
        }
        else
        {
            session.FailuresInARow++;
            return;
        }

        // A dictation that began during the read has the computer to itself from here. The page was looked at
        // somewhere between the asking and the answer.
        if (read.Status != CallPageStatus.Read || _isDictationActive() ||
            _moment() is not { } after || after.MeetingId != moment.MeetingId)
        {
            return;
        }

        var seen = moment.Elapsed + ((after.Elapsed - moment.Elapsed) / 2);
        // The clock is followed in every look, talking or not.
        if (read.NeedsClock && !FollowTheClock(session, read.Clock, seen))
        {
            return;
        }

        // Names are taken only from a look that shows somebody talking: on a page with no call in it, what looks like
        // a tile may be a menu.
        if (CallPageRule.TalkingNames(read.Tiles) is not { Count: > 0 } talking)
        {
            return;
        }

        session.MeetingId = moment.MeetingId;
        var sighting = new CallSighting((long)seen.TotalMilliseconds, talking);
        if (read.NeedsClock)
        {
            // One look for each second of the call's clock, where the Mac counts every look: a second the page stood
            // still in is then one vote, which names nobody by itself. A second that showed different people counts
            // for none of them.
            if (session.Waiting is not { } first)
            {
                session.Waiting = sighting;
            }
            else if (!first.Talking.ToHashSet(StringComparer.Ordinal).SetEquals(sighting.Talking))
            {
                session.Mixed = true;
            }
        }
        else
        {
            Keep(session, sighting);
        }
    }

    // A browser that has stopped drawing a page (its window covered or minimised, on another desktop, the screen
    // locked) goes on answering with what it last showed: the same person talking, for as long as it stays so. The
    // call's clock stands still with it. So looks wait until the clock moves on by a moment from the time they were
    // made in; a time that stood longer than a second, or a jump, drops them, and the look that saw the jump too.
    // False when this look is not to be used. Ref: #837.
    private static bool FollowTheClock(Session session, int? clock, TimeSpan seen)
    {
        if (clock is null)
        {
            session.Waiting = null;
            return false;
        }

        if (clock == session.Clock)
        {
            session.ClockStood |= seen - session.ClockSince > LongestOneSecondIsSeen;
            if (session.ClockStood)
            {
                session.Waiting = null;
            }

            return !session.ClockStood;
        }

        var movedOn = session.Clock is null ||
            (!session.ClockStood && clock - session.Clock is >= 1 and <= MostTheClockMovesBetweenLooks);
        if (movedOn && !session.Mixed && session.Waiting is { } waiting)
        {
            Keep(session, waiting);
        }

        session.Waiting = null;
        session.Mixed = false;
        session.Clock = clock;
        session.ClockSince = seen;
        session.ClockStood = false;
        return movedOn;
    }

    private static void Keep(Session session, CallSighting sighting)
    {
        // Only a name seen talking is kept: a quiet element of a call page may be a menu rather than a person.
        foreach (var name in sighting.Talking)
        {
            if (!session.Names.Contains(name, StringComparer.Ordinal))
            {
                session.Names.Add(name);
            }
        }

        session.Sightings.Add(sighting);
        session.Unsaved = true;
    }

    private async Task SaveAsync(Session session)
    {
        session.SavedAt = _timeProvider.GetTimestamp();
        try
        {
            await _save(
                session.MeetingId,
                new CallSpeakerLog([.. session.Names], [.. session.Sightings]),
                CancellationToken.None).ConfigureAwait(false);
            session.Unsaved = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _onChange?.Invoke(CallPageRead.Without(CallPageStatus.Failed, $"save: {exception.GetType().Name}"));
        }
    }

    // One recording's worth, touched only by its own loop.
    private sealed class Session
    {
        public Guid MeetingId;
        public readonly List<string> Names = [];
        public readonly List<CallSighting> Sightings = [];
        // The first talking look made in the clock's present second, not yet kept.
        public CallSighting? Waiting;
        public bool Mixed;
        public int? Clock;
        public TimeSpan ClockSince;
        public bool ClockStood;
        public CallPageStatus Status = CallPageStatus.NoCallPage;
        public int FailuresInARow;
        public bool Unsaved;
        public long SavedAt;
    }
}
