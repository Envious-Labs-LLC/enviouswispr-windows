using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Pipeline.Meetings;

/// <summary>
/// Periodically polls <see cref="IGoogleVoiceCallerReader"/> during active Google Voice
/// recordings, yields to active dictation, and persists discovered caller parties onto
/// <see cref="MeetingCoordinator"/> without blocking capture.
/// </summary>
public sealed class MeetingCallerCoordinator : IAsyncDisposable
{
    public static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);

    private readonly IGoogleVoiceCallerReader _reader;
    private readonly Func<Guid?> _getActiveMeetingId;
    private readonly Func<bool> _shouldInspectCaller;
    private readonly Func<bool> _isDictationActive;
    private readonly Func<Guid, GoogleVoiceCallerReading, CancellationToken, Task<bool>> _applyReadingAsync;
    private readonly Action<bool, bool>? _onSessionObserved;
    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _pollInterval;
    private readonly object _gate = new();

    private CancellationTokenSource? _sessionCts;
    private Task? _pollTask;
    private int _pollInFlight;
    private bool _sessionAttempted;
    private bool _sessionCallerRead;
    private bool _sessionHasNames;
    private bool _disposed;

    public MeetingCallerCoordinator(
        IGoogleVoiceCallerReader reader,
        Func<Guid?> getActiveMeetingId,
        Func<bool> shouldInspectCaller,
        Func<bool> isDictationActive,
        Func<Guid, GoogleVoiceCallerReading, CancellationToken, Task<bool>> applyReadingAsync,
        Action<bool, bool>? onSessionObserved = null,
        TimeSpan? initialDelay = null,
        TimeSpan? pollInterval = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _getActiveMeetingId = getActiveMeetingId ?? throw new ArgumentNullException(nameof(getActiveMeetingId));
        _shouldInspectCaller = shouldInspectCaller ?? throw new ArgumentNullException(nameof(shouldInspectCaller));
        _isDictationActive = isDictationActive ?? throw new ArgumentNullException(nameof(isDictationActive));
        _applyReadingAsync = applyReadingAsync ?? throw new ArgumentNullException(nameof(applyReadingAsync));
        _onSessionObserved = onSessionObserved;
        _initialDelay = initialDelay is { } d && d >= TimeSpan.Zero ? d : DefaultInitialDelay;
        _pollInterval = pollInterval is { } p && p > TimeSpan.Zero ? p : DefaultPollInterval;
    }

    public bool SessionAttempted
    {
        get
        {
            lock (_gate)
            {
                return _sessionAttempted;
            }
        }
    }

    public bool SessionCallerRead
    {
        get
        {
            lock (_gate)
            {
                return _sessionCallerRead;
            }
        }
    }

    public void StartSession()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CancellationTokenSource? previousCts;
        lock (_gate)
        {
            previousCts = _sessionCts;
            _sessionAttempted = false;
            _sessionCallerRead = false;
            _sessionHasNames = false;
            _sessionCts = new CancellationTokenSource();
            _pollTask = RunPollLoopAsync(_sessionCts.Token);
        }

        previousCts?.Cancel();
        previousCts?.Dispose();
    }

    public async Task<GoogleVoiceCallerReading?> PollOnceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (cancellationToken.IsCancellationRequested ||
            _getActiveMeetingId() is not { } meetingId ||
            meetingId == Guid.Empty ||
            !_shouldInspectCaller())
        {
            return null;
        }

        if (Interlocked.CompareExchange(ref _pollInFlight, 1, 0) != 0)
        {
            return null;
        }

        try
        {
            var reading = await _reader
                .ReadActiveCallerAsync(_isDictationActive(), cancellationToken)
                .ConfigureAwait(false);

            if (reading.Status != GoogleVoiceCallerReadStatus.SkippedDictation &&
                reading.Status != GoogleVoiceCallerReadStatus.SkippedInFlight)
            {
                lock (_gate)
                {
                    _sessionAttempted = true;
                    if (reading.Status == GoogleVoiceCallerReadStatus.Ok && reading.Parties.Count > 0)
                    {
                        _sessionCallerRead = true;
                        foreach (var party in reading.Parties)
                        {
                            if (!string.IsNullOrWhiteSpace(party.Name))
                            {
                                _sessionHasNames = true;
                                break;
                            }
                        }
                    }
                }
            }

            if (reading.Status == GoogleVoiceCallerReadStatus.Ok && !cancellationToken.IsCancellationRequested)
            {
                _ = await _applyReadingAsync(meetingId, reading, cancellationToken).ConfigureAwait(false);
            }

            return reading;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _pollInFlight, 0);
        }
    }

    public async Task StopSessionAsync()
    {
        CancellationTokenSource? cts;
        Task? pollTask;
        bool attempted;
        bool callerRead;
        bool hasNames;

        lock (_gate)
        {
            cts = _sessionCts;
            pollTask = _pollTask;
            _sessionCts = null;
            _pollTask = null;
        }

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            cts.Dispose();
        }

        if (pollTask is not null)
        {
            try
            {
                await pollTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        lock (_gate)
        {
            attempted = _sessionAttempted;
            callerRead = _sessionCallerRead;
            hasNames = _sessionHasNames;
            _sessionAttempted = false;
            _sessionCallerRead = false;
            _sessionHasNames = false;
        }

        if (attempted)
        {
            _onSessionObserved?.Invoke(callerRead, hasNames);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopSessionAsync().ConfigureAwait(false);
    }

    private async Task RunPollLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_initialDelay > TimeSpan.Zero)
            {
                await Task.Delay(_initialDelay, cancellationToken).ConfigureAwait(false);
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                await PollOnceAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
