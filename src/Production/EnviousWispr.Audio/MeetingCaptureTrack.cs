using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Audio;

/// <summary>
/// One side of a meeting being recorded: the capture that is current, the file it writes, and getting another
/// when it stops, goes quiet or cannot be opened. Every capture has a number and only the current one writes,
/// so a late word from a lost device lands nowhere. Ref: #620.
/// </summary>
internal sealed class MeetingCaptureTrack
{
    private const long FirstRetryMs = 1_000;
    private const long RetryMs = 2_000;

    /// <summary>A side missing this long is said, even when no open has failed yet.</summary>
    private const long TellAfterMs = 5_000;

    /// <summary>Sound has to keep coming this long before the side counts as back.</summary>
    internal const long SteadyMs = 5_000;

    /// <summary>A watch that itself ran this late says nothing about the device.</summary>
    private const long LateTickMs = 2_000;

    private static readonly TimeSpan LongestCloseWait = TimeSpan.FromSeconds(5);

    private readonly MeetingTrackKind _kind;
    private readonly MeetingTrackSegmentWriter _writer;
    private readonly Func<CancellationToken, Task<IMeetingTrackCapture>> _reopen;
    private readonly long? _stallAfterMs;
    private readonly Func<long> _elapsedMs;
    private readonly Func<ReadOnlyMemory<float>, long, bool> _write;
    private readonly Action<ReadOnlyMemory<float>, long> _heard;
    private readonly Action _changed;
    private readonly CancellationToken _stopping;
    private readonly TimeSpan _closeWait;
    private readonly object _gate = new();
    private readonly List<MeetingMissingPart> _missing = [];

    private IMeetingTrackCapture? _capture;
    private Task _opening = Task.CompletedTask;
    private Task _closing = Task.CompletedTask;
    private int _number;
    private int _failedNumber;
    private long _lastSoundMs;
    private long _lastTickMs;
    private long _retryAtMs;
    private long _downSinceMs;
    private long? _steadySinceMs;
    private bool _down;
    private bool _told;
    private bool _writeFailed;
    private bool _stopped;

    /// <param name="stallAfter">
    /// How long a device may deliver nothing before it counts as lost. Null for a capture that is allowed to be
    /// idle: its side is back once the reopened capture has run without stopping.
    /// </param>
    /// <param name="write">Stores the sound; false when it is not to be heard by live words.</param>
    /// <param name="changed">
    /// Something in <see cref="IsDown"/>, <see cref="WriteFailed"/> or <see cref="Missing"/> moved.
    /// </param>
    public MeetingCaptureTrack(
        MeetingTrackKind kind,
        MeetingTrackSegmentWriter writer,
        Func<CancellationToken, Task<IMeetingTrackCapture>> reopen,
        TimeSpan? stallAfter,
        Func<long> elapsedMs,
        Func<ReadOnlyMemory<float>, long, bool> write,
        Action<ReadOnlyMemory<float>, long> heard,
        Action changed,
        CancellationToken stopping,
        TimeSpan? closeWait = null)
    {
        _kind = kind;
        _writer = writer;
        _reopen = reopen;
        _stallAfterMs = (long?)stallAfter?.TotalMilliseconds;
        _elapsedMs = elapsedMs;
        _write = write;
        _heard = heard;
        _changed = changed;
        _stopping = stopping;
        _closeWait = closeWait ?? LongestCloseWait;
    }

    /// <summary>Whether this side is not being recorded and the person is to be told so.</summary>
    public bool IsDown
    {
        get { lock (_gate) { return _told; } }
    }

    public bool WriteFailed
    {
        get { lock (_gate) { return _writeFailed; } }
    }

    /// <summary>The stretches not recorded so far; one still running has no end.</summary>
    public IReadOnlyList<MeetingMissingPart> Missing
    {
        get { lock (_gate) { return [.. _missing]; } }
    }

    /// <summary>The close and the reopening in progress, or a finished task.</summary>
    public Task Busy
    {
        get { lock (_gate) { return Task.WhenAll(_closing, _opening); } }
    }

    /// <summary>Starts the capture the meeting began with. What it throws is the caller's to handle.</summary>
    public void Start(IMeetingTrackCapture capture)
    {
        int number;
        lock (_gate)
        {
            number = ++_number;
            _capture = capture;
            _lastSoundMs = _lastTickMs = _elapsedMs();
        }

        Attach(capture, number);
        capture.Start();
    }

    /// <summary>One look: gone quiet, due to be reopened, back for long enough, or worth saying.</summary>
    public void Tick()
    {
        var changed = false;
        lock (_gate)
        {
            if (_stopped || _writeFailed)
            {
                return;
            }

            var now = _elapsedMs();
            if (now - _lastTickMs > LateTickMs)
            {
                _lastSoundMs = now;
            }

            _lastTickMs = now;

            if (_capture is not null && _stallAfterMs is { } limit && now - _lastSoundMs > limit)
            {
                changed = LoseLocked(now);
            }
            else if (_capture is null && _opening.IsCompleted && _closing.IsCompleted && now >= _retryAtMs)
            {
                _opening = Task.Run(OpenAsync, CancellationToken.None);
            }
            else if (_down && _capture is not null && _steadySinceMs is { } since && now - since >= SteadyMs)
            {
                changed = _told;
                _down = _told = false;
            }

            if (_down && !_told && _steadySinceMs is null && now - _downSinceMs >= TellAfterMs)
            {
                _told = changed = true;
            }
        }

        if (changed)
        {
            _changed();
        }
    }

    /// <summary>Nothing is written after this. An open or a close still running is waited for, but not for ever.</summary>
    public async Task StopAsync()
    {
        IMeetingTrackCapture? capture;
        Task running;
        lock (_gate)
        {
            _stopped = true;
            _number++;
            capture = _capture;
            _capture = null;
            running = Task.WhenAll(_opening, _closing);
        }

        await Bounded(Task.WhenAll(running, CloseAsync(capture))).ConfigureAwait(false);
    }

    private async Task Bounded(Task task)
    {
        try
        {
            await task.WaitAsync(_closeWait).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A driver that does not answer is left behind; its capture can write nothing any more.
        }
    }

    private static async Task CloseAsync(IMeetingTrackCapture? capture)
    {
        if (capture is null)
        {
            return;
        }

        try
        {
            await Task.Run(capture.Stop).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }

        try
        {
            await capture.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }
    }

    private void Attach(IMeetingTrackCapture capture, int number)
    {
        capture.SamplesAvailable += (_, samples) => OnSamples(number, samples);
        capture.Stopped += (_, exception) => OnStopped(number, exception);
    }

    private void OnSamples(int number, ReadOnlyMemory<float> samples)
    {
        long now;
        var heard = false;
        var changed = false;
        lock (_gate)
        {
            if (number != _number || _stopped || samples.IsEmpty)
            {
                return;
            }

            now = _elapsedMs();
            _lastSoundMs = now;
            if (_down && _capture is not null && _steadySinceMs is null && _stallAfterMs is not null)
            {
                CloseMissingLocked(now);
                _steadySinceMs = now;
                changed = true;
            }

            if (!_writeFailed)
            {
                try
                {
                    heard = _write(samples, now);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The file, not the device: no other device would help, and the other side still records.
                    _writeFailed = changed = true;
                    OpenMissingLocked(now);
                }
            }
        }

        if (heard)
        {
            _heard(samples, now);
        }

        if (changed)
        {
            _changed();
        }
    }

    private void OnStopped(int number, Exception? exception)
    {
        var changed = false;
        lock (_gate)
        {
            if (number != _number || _stopped || exception is null)
            {
                return;
            }

            _failedNumber = number;
            if (_capture is not null)
            {
                changed = LoseLocked(_elapsedMs());
            }
        }

        if (changed)
        {
            _changed();
        }
    }

    /// <summary>Drops the current capture and marks where the missing stretch begins.</summary>
    private bool LoseLocked(long now)
    {
        if (!_down)
        {
            _down = true;
            _downSinceMs = now;
        }

        _steadySinceMs = null;

        // The call sound is idle whenever nobody speaks, so its last written sound says nothing about when it
        // was lost.
        var opened = OpenMissingLocked(
            _kind == MeetingTrackKind.System ? now : _writer.EndMs ?? _lastSoundMs);
        _writer.CloseSegment();
        var lost = _capture;
        _capture = null;
        _number++;
        _retryAtMs = now + FirstRetryMs;
        _closing = Bounded(CloseAsync(lost));
        return opened;
    }

    private bool OpenMissingLocked(long fromMs)
    {
        if (_missing.Count > 0 && _missing[^1].ToMs is null)
        {
            return false;
        }

        _missing.Add(new MeetingMissingPart(_kind, fromMs, ToMs: null));
        return true;
    }

    private void CloseMissingLocked(long now)
    {
        if (_missing.Count > 0 && _missing[^1].ToMs is null)
        {
            _missing[^1] = _missing[^1] with { ToMs = Math.Max(now, _missing[^1].FromMs) };
        }
    }

    private async Task OpenAsync()
    {
        IMeetingTrackCapture? capture = null;
        var taken = false;
        var changed = false;
        try
        {
            capture = await _reopen(_stopping).ConfigureAwait(false);
            int number;
            lock (_gate)
            {
                if (_stopped)
                {
                    return;
                }

                number = ++_number;
            }

            Attach(capture, number);
            capture.Start();
            lock (_gate)
            {
                // Published only once started; one that stopped while starting is not taken.
                if (_stopped || number != _number || _failedNumber == number)
                {
                    return;
                }

                _capture = capture;
                taken = true;
                _lastSoundMs = _elapsedMs();
                if (_stallAfterMs is null)
                {
                    CloseMissingLocked(_lastSoundMs);
                    _steadySinceMs = _lastSoundMs;
                    changed = true;
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }
        finally
        {
            if (!taken)
            {
                lock (_gate)
                {
                    _number++;
                    _retryAtMs = _elapsedMs() + RetryMs;
                    if (!_stopped && _down && !_told)
                    {
                        _told = changed = true;
                    }
                }
            }

            // Said before the close, which a slow driver can hold for seconds.
            if (changed)
            {
                _changed();
            }

            if (!taken)
            {
                await Bounded(CloseAsync(capture)).ConfigureAwait(false);
            }
        }
    }
}
