using System.Collections.Concurrent;
using EnviousWispr.Core.Audio;

namespace EnviousWispr.Audio;

/// <summary>
/// The microphone driver did not answer in the time allowed. An <see cref="InvalidOperationException"/>, so
/// every path that already survives a failing device survives this one.
/// </summary>
internal sealed class AudioDriverTimeoutException()
    : InvalidOperationException("The microphone driver did not answer in time.");

/// <summary>Runs every call into the microphone driver on a thread of its own, with a time limit (#724).</summary>
/// <remarks>
/// A driver call that does not return cannot be stopped from outside. It is left on its thread, the caller is
/// told, and whatever it later produces is closed. For the next ten seconds the same microphone is refused at
/// once instead of being given another thread to hang. After that a press tries it again, even if the call is
/// still out: one that never returns must not cost the microphone until the app is restarted (#868). The limit
/// on one call is real time, not the capture's clock: it is about the machine's own driver.
/// </remarks>
internal sealed class TimeLimitedRecorderFactory(
    IAudioRecorderFactory inner,
    TimeSpan limit,
    Func<string?> defaultDeviceId,
    TimeProvider clock) : IAudioRecorderFactory
{
    private static readonly TimeSpan RefusedFor = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, (Task Call, long Since)> _stillOut = new(StringComparer.Ordinal);

    private TimeSpan Limit => limit;

    public async Task<IAudioRecorderSession> CreateAsync(
        AudioDeviceId? deviceId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var device = Key(deviceId);
        RefuseWhileStillOut(device);
        var opening = OnItsOwnThread(() => inner.CreateAsync(deviceId, CancellationToken.None)).Unwrap();
        try
        {
            return new Session(this, device, await opening.WaitAsync(limit, cancellationToken).ConfigureAwait(false));
        }
        catch (TimeoutException)
        {
            LeftBehind(device, CloseLateAsync(opening));
            throw new AudioDriverTimeoutException();
        }
        catch (OperationCanceledException)
        {
            _ = CloseLateAsync(opening);
            throw;
        }
    }

    /// <summary>A question to the driver about a device that is not open yet, under the same limit.</summary>
    public async Task<T> AskAsync<T>(AudioDeviceId? deviceId, Func<T> question)
    {
        var device = Key(deviceId);
        RefuseWhileStillOut(device);
        var asking = OnItsOwnThread(question);
        try
        {
            return await asking.WaitAsync(limit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LeftBehind(device, asking);
            throw new AudioDriverTimeoutException();
        }
    }

    // "Windows default" is whichever microphone that is now: choosing another in Windows is choosing another.
    private string Key(AudioDeviceId? deviceId) => deviceId?.Value ?? defaultDeviceId() ?? string.Empty;

    private void RefuseWhileStillOut(string device)
    {
        if (_stillOut.TryGetValue(device, out var left) &&
            !left.Call.IsCompleted &&
            clock.GetElapsedTime(left.Since) < RefusedFor)
        {
            throw new AudioDriverTimeoutException();
        }
    }

    private void LeftBehind(string device, Task call)
    {
        // The caller was already told, so a failure that arrives later is read here and is not a fault of the app.
        var ended = call.ContinueWith(
            static late => _ = late.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var now = clock.GetTimestamp();
        _stillOut.AddOrUpdate(device, (ended, now), (_, earlier) => (Task.WhenAll(earlier.Call, ended), now));
    }

    private static Task<T> OnItsOwnThread<T>(Func<T> call) => Task.Factory.StartNew(
        call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static async Task CloseLateAsync(Task<IAudioRecorderSession> opening)
    {
        try
        {
            var session = await opening.ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // Nobody is waiting for this one.
        }
    }

    private static readonly TimeSpan MuteAnswerWait = TimeSpan.FromMilliseconds(250);

    private sealed class Session : IAudioRecorderSession
    {
        private readonly TimeLimitedRecorderFactory _owner;
        private readonly IAudioRecorderSession _inner;
        private readonly string _device;
        private Task _lastCall = Task.CompletedTask;
        private Task<bool>? _muteQuestion;
        private bool _muted;

        public Session(TimeLimitedRecorderFactory owner, string device, IAudioRecorderSession inner)
        {
            _owner = owner;
            _device = device;
            _inner = inner;
            inner.DataAvailable += (_, data) => DataAvailable?.Invoke(this, data);
            inner.Stopped += (_, stopped) => Stopped?.Invoke(this, stopped);
        }

        public event EventHandler<AudioRecorderData>? DataAvailable;

        public event EventHandler<AudioRecorderStopped>? Stopped;

        public AudioBufferFormat Format => _inner.Format;

        public AudioDeviceId? DeviceId => _inner.DeviceId;

        // Asked on the capture's own thread, again and again while a microphone is silent: one question is
        // out at a time, one that does not answer is waited for once, and it condemns nothing.
        public bool IsEndpointMuted()
        {
            if (_muteQuestion is { } outstanding)
            {
                // Still out, or an answer that came late: it counts, and the next call asks again.
                if (outstanding.IsCompleted)
                {
                    _muteQuestion = null;
                    _muted = outstanding.IsCompletedSuccessfully ? outstanding.Result : _muted;
                }

                return _muted;
            }

            var asking = Task.Run(_inner.IsEndpointMuted);
            if (Task.WaitAny([asking], MuteAnswerWait) == 0)
            {
                _muted = asking.GetAwaiter().GetResult();
            }
            else
            {
                _muteQuestion = asking;
            }

            return _muted;
        }

        public void Start() => Call(_inner.Start);

        public void Stop() => Call(_inner.Stop);

        public ValueTask DisposeAsync()
        {
            // A call still out on this session owns it until it returns: it is closed then, not now.
            var earlier = _lastCall;
            if (!earlier.IsCompleted)
            {
                _owner.LeftBehind(_device, CloseAfterAsync(earlier));
            }
            else
            {
                try
                {
                    Call(Close);
                }
                catch (AudioDriverTimeoutException)
                {
                    // Already left behind; there is nothing to tell the caller of a close.
                }
            }

            return ValueTask.CompletedTask;
        }

        private void Close() => _inner.DisposeAsync().AsTask().GetAwaiter().GetResult();

        private async Task CloseAfterAsync(Task earlier)
        {
            await earlier.ContinueWith(
                _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);
            await OnItsOwnThread(() =>
            {
                Close();
                return true;
            }).ConfigureAwait(false);
        }

        private void Call(Action call)
        {
            var running = OnItsOwnThread(() =>
            {
                call();
                return true;
            });
            _lastCall = running;
            try
            {
                running.WaitAsync(_owner.Limit).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                _owner.LeftBehind(_device, running);
                throw new AudioDriverTimeoutException();
            }
        }
    }
}
