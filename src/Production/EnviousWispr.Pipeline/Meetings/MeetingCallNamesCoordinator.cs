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
    private const int MostLooksWaiting = 5;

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

        if (read is { Status: CallPageStatus.Read, Clocks: { } clocks })
        {
            KeepTheLooksTheClockMovedOnFrom(session, clocks);
        }

        // A dictation that began during the read has the computer to itself from here. Names are taken only from a
        // look that shows somebody talking: on a page with no call in it, what looks like a tile may be a menu.
        if (read.Status != CallPageStatus.Read || _isDictationActive() ||
            CallPageRule.TalkingNames(read.Tiles) is not { Count: > 0 } talking)
        {
            return;
        }

        // The page was looked at somewhere between the asking and the answer.
        if (_moment() is not { } after || after.MeetingId != moment.MeetingId)
        {
            return;
        }

        session.MeetingId = moment.MeetingId;
        var seen = moment.Elapsed + ((after.Elapsed - moment.Elapsed) / 2);
        var sighting = new CallSighting((long)seen.TotalMilliseconds, talking);
        if (read.Clocks is { } shown)
        {
            session.Waiting.Add((sighting, shown));
        }
        else
        {
            Keep(session, sighting);
        }
    }

    // A browser that has stopped drawing a page (its window covered or minimised, on another desktop, the screen
    // locked) goes on answering with what it last showed: the same person talking, for as long as it stays so. The
    // call's clock stands still with it. So a look is kept once a later look finds a clock a moment further on, and
    // is dropped when none does. A clock that has jumped says the page was standing still. Ref: #837.
    private static void KeepTheLooksTheClockMovedOnFrom(Session session, IReadOnlyList<int> clocks)
    {
        for (var index = 0; index < session.Waiting.Count;)
        {
            var (sighting, before) = session.Waiting[index];
            if (before.Zip(clocks).Any(pair => pair.Second - pair.First is >= 1 and <= MostTheClockMovesBetweenLooks))
            {
                session.Waiting.RemoveAt(index);
                Keep(session, sighting);
            }
            else
            {
                index++;
            }
        }

        // Nothing waits for long: a clock that moves on does so within a second or two.
        if (session.Waiting.Count > MostLooksWaiting)
        {
            session.Waiting.RemoveRange(0, session.Waiting.Count - MostLooksWaiting);
        }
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
        public readonly List<(CallSighting Sighting, IReadOnlyList<int> Clocks)> Waiting = [];
        public CallPageStatus Status = CallPageStatus.NoCallPage;
        public int FailuresInARow;
        public bool Unsaved;
        public long SavedAt;
    }
}
