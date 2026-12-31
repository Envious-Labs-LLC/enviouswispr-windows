using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using EnviousWispr.Core.Networking;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.LLM;

public sealed record EgOneServerOptions(
    string ServerExecutable,
    string ModelFile,
    int ContextTokens = 8_192,
    int? GpuLayers = null,
    TimeSpan? StartupTimeout = null,
    int? Threads = null,
    bool AllowCpuFallback = false,
    int? BatchThreads = null,
    int? SleepIdleSeconds = null,
    Func<CancellationToken, Task<string>>? ResolveModelFile = null,
    // S1-MINI'S CHAT TEMPLATE, WITH THINKING OFF. With EG-1's flags it answers with nothing or with junk (#841).
    bool ThinkingOffTemplate = false)
{
    public TimeSpan EffectiveStartupTimeout => StartupTimeout ?? TimeSpan.FromSeconds(60);
}

/// <summary>Why the last server start gave no endpoint.</summary>
public enum EgOneStartFailure
{
    None,
    ServerMissing,
    ModelMissing,
    NotReady,
    Exited,
}

public sealed record EgOneEndpoint(int Port, string AuthToken, int ContextTokens)
{
    public Uri HealthUri => new($"http://127.0.0.1:{Port}/health", UriKind.Absolute);

    public Uri SlotsUri => new($"http://127.0.0.1:{Port}/slots", UriKind.Absolute);

    public Uri ChatCompletionsUri =>
        new($"http://127.0.0.1:{Port}/v1/chat/completions", UriKind.Absolute);
}

internal interface IEgOneRuntime : IAsyncDisposable
{
    int? OwnedProcessId { get; }

    int? SleepIdleSeconds { get; }

    EgOneServerActivity ServerActivity { get; }

    event EventHandler? ServerActivityChanged;

    Task<EgOneEndpoint?> EnsureReadyAsync(CancellationToken cancellationToken);

    /// <summary>Returns the live loopback endpoint only if the server is already running and ready; never cold-starts it.</summary>
    EgOneEndpoint? TryGetReadyEndpoint();

    Task<bool> TryPreWakeAsync(CancellationToken cancellationToken);

    void TerminateImmediately();

    EgOneStartFailure LastStartFailure => EgOneStartFailure.None;

    /// <summary>A loading ended without a server, and why. May be raised on any thread.</summary>
    event Action<EgOneStartFailure>? StartFailed
    {
        add { }
        remove { }
    }

    void BeginModelRequest() { }

    void EndModelRequest() { }
}

public sealed class EgOneServerManager : IEgOneRuntime
{
    private readonly EgOneServerOptions _options;
    private readonly HttpClient _healthClient;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _activityNotifyLock = new();
    private readonly Lock _loadLock = new();
    private Task<EgOneEndpoint?>? _load;
    private CancellationTokenSource? _loadStop;
    private volatile Process? _process;
    private WindowsProcessJob? _processJob;
    private volatile EgOneEndpoint? _endpoint;
    private bool _hasReachedReady;
    private bool _restartUsed;
    private int _failedStarts;
    private long _lastStartSetbackAt;
    private int _terminations;
    private volatile EgOneStartFailure _lastStartFailure;
    private volatile bool _isStarting;
    private volatile bool _disposed;
    private int _preWakeInFlight;
    private volatile bool _isUsingAccelerator;
    private int _activeModelRequests;
    private long _lastModelActivityTick;
    private volatile bool _hasModelActivityTick;
    private ITimer? _sleepIdleTimer;
    private volatile bool _assumeProcessAliveForTesting;
    private int _lastPublishedActivity = (int)EgOneServerActivity.Inactive;

    public EgOneServerManager(EgOneServerOptions options, HttpMessageHandler? healthHandler = null)
        : this(options, healthHandler, TimeProvider.System)
    {
    }

    internal EgOneServerManager(
        EgOneServerOptions options,
        HttpMessageHandler? healthHandler,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ServerExecutable);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelFile);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ContextTokens, 1_024);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.EffectiveStartupTimeout, TimeSpan.Zero);
        if (options.SleepIdleSeconds is { } sleepSeconds)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sleepSeconds, 0);
        }
        _options = options;
        _timeProvider = timeProvider;
        _isUsingAccelerator = options.GpuLayers is > 0;
        _healthClient = SharedHttpClients.CreateClient(healthHandler);
    }

    public event EventHandler? ServerActivityChanged;

    /// <summary>Raised once for a loading that ends without a server, however many callers waited for it.</summary>
    public event Action<EgOneStartFailure>? StartFailed;

    public bool IsUsingAccelerator => _isUsingAccelerator;

    public EgOneStartFailure LastStartFailure => _lastStartFailure;

    public int? SleepIdleSeconds => _options.SleepIdleSeconds is > 0 ? _options.SleepIdleSeconds : null;

    public EgOneServerActivity ServerActivity
    {
        get
        {
            if (_disposed)
            {
                return EgOneServerActivity.Inactive;
            }

            if (_endpoint is not null && IsOwnedServerAlive())
            {
                return IsSleptForIdle()
                    ? EgOneServerActivity.Inactive
                    : EgOneServerActivity.Ready;
            }

            return _isStarting ? EgOneServerActivity.Starting : EgOneServerActivity.Inactive;
        }
    }

    public int? OwnedProcessId
    {
        get
        {
            var process = _process;
            return process is { HasExited: false } ? process.Id : null;
        }
    }

    private static readonly TimeSpan FailedStartMemory = TimeSpan.FromMinutes(5);

    /// <summary>Lets the server be started again, as if it had never failed.</summary>
    internal void ForgetFailedStarts()
    {
        _failedStarts = 0;
        _restartUsed = false;
    }

    /// <summary>Joins the loading that is under way, or starts one.</summary>
    /// <remarks>
    /// THE LOADING BELONGS TO THE SERVER, NOT TO WHOEVER ASKED FOR IT (#723). A caller that gives up ends its own
    /// wait. When the loading took the caller's token, the first dictation after a start killed the half loaded
    /// server and then waited for a whole new one. Only <see cref="TerminateImmediately"/> and
    /// <see cref="DisposeAsync"/> stop it. Ref: macOS LocalPolishRuntime.loadForTake.
    /// </remarks>
    public Task<EgOneEndpoint?> EnsureReadyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_loadLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_load is null || _load.IsCompleted)
            {
                // Never disposed: it has no timer and no linked token, and a late Terminate may still cancel it.
                var stop = _loadStop = new CancellationTokenSource();
                _load = Task.Run(() => LoadAsync(stop.Token), CancellationToken.None);
            }

            return _load.WaitAsync(cancellationToken);
        }
    }

    private async Task<EgOneEndpoint?> LoadAsync(CancellationToken stop)
    {
        try
        {
            var endpoint = await LoadOnceAsync(stop).ConfigureAwait(false);
            if (endpoint is null && _lastStartFailure is var failure and not EgOneStartFailure.None)
            {
                StartFailed?.Invoke(failure);
            }

            return endpoint;
        }
        // A stopped loading that had not reached the gate yet can find it already disposed.
        catch (Exception exception) when (
            stop.IsCancellationRequested && exception is OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <returns>False when it was already closed for good: the caller has nothing left to clean up.</returns>
    private bool StopLoad(bool forGood = false)
    {
        lock (_loadLock)
        {
            var wasDisposed = _disposed;
            _disposed |= forGood;
            // CancelAsync: what the loading does on its way out must not run on the thread that is leaving.
            _ = _loadStop?.CancelAsync();
            _load = null;
            return !wasDisposed;
        }
    }

    private async Task<EgOneEndpoint?> LoadOnceAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_endpoint is not null && _process is { HasExited: false })
            {
                return _endpoint;
            }

            // TWO FAILED STARTS ARE NOT FOR EVER (#652): what stopped them, too little memory or a busy graphics
            // card, passes, and only quitting the app brought polish back.
            if ((_failedStarts >= 2 || _restartUsed) &&
                _timeProvider.GetElapsedTime(_lastStartSetbackAt) >= FailedStartMemory)
            {
                ForgetFailedStarts();
            }

            if (_failedStarts >= 2)
            {
                return null;
            }

            if (_hasReachedReady)
            {
                if (_restartUsed)
                {
                    _lastStartFailure = EgOneStartFailure.Exited;
                    return null;
                }

                _restartUsed = true;
                _lastStartSetbackAt = _timeProvider.GetTimestamp();
            }

            await StopOwnedProcessAsync().ConfigureAwait(false);
            var endpoint = await StartCoreAsync(cancellationToken).ConfigureAwait(false);
            // ONLY A SERVER THAT WAS STARTED AND FAILED COUNTS. A file that is not there yet costs
            // nothing to check again, and counting it would leave polish off after the model arrived.
            if (endpoint is null &&
                _lastStartFailure is EgOneStartFailure.NotReady or EgOneStartFailure.Exited)
            {
                _failedStarts++;
                _lastStartSetbackAt = _timeProvider.GetTimestamp();
            }

            return endpoint;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<bool> TryPreWakeAsync(CancellationToken cancellationToken)
    {
        if (_disposed ||
            _options.SleepIdleSeconds is not > 0 ||
            _endpoint is not { } endpoint ||
            !IsOwnedServerAlive())
        {
            return Task.FromResult(false);
        }

        return SendPreWakeAsync(endpoint, cancellationToken);
    }

    internal async Task<bool> SendPreWakeAsync(EgOneEndpoint endpoint, CancellationToken cancellationToken)
    {
        if (_disposed || Interlocked.CompareExchange(ref _preWakeInFlight, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.SlotsUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.AuthToken);
            using var response = await SendWithinAsync(
                _healthClient, request, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                RecordModelActivityAndArmTimer();
                return true;
            }

            return false;
        }
        catch (Exception exception) when (
            exception is HttpRequestException
                or TimeoutException
                or OperationCanceledException
                or ObjectDisposedException
                or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            Volatile.Write(ref _preWakeInFlight, 0);
        }
    }

    internal static IReadOnlyList<string> CreateArguments(
        EgOneServerOptions options,
        int port,
        string authToken)
    {
        var arguments = new List<string>
        {
            "--model", options.ModelFile,
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "-c", options.ContextTokens.ToString(CultureInfo.InvariantCulture),
            "-np", "1",
            "--no-warmup",
            "--api-key", authToken,
            "-fa", "on",
            "--cache-type-k", "q8_0",
            "--cache-type-v", "q8_0",
            // The server keeps old prompts in the PC's memory, up to 8 GB by default, and a dictation never
            // comes back to one, so it keeps none (#794). The cost: the learned-word check asks this server
            // just before a polish and pushes the instructions out, so that polish reads them again. Nothing
            // to notice on a graphics card; without one it adds about 0.8 s on Mini and 3 s on Full. A
            // second place for the check kept them, but held about 200 MB more on Full.
            "--cache-ram", "0",
        };
        if (options.ThinkingOffTemplate)
        {
            arguments.Add("--jinja");
            arguments.Add("--chat-template-kwargs");
            arguments.Add("{\"enable_thinking\":false}");
        }

        if (options.GpuLayers is { } gpuLayers)
        {
            arguments.Add("--gpu-layers");
            arguments.Add(gpuLayers.ToString(CultureInfo.InvariantCulture));
        }

        if (options.Threads is { } threads && threads > 0)
        {
            arguments.Add("--threads");
            arguments.Add(threads.ToString(CultureInfo.InvariantCulture));
        }

        if (options.BatchThreads is { } batchThreads && batchThreads > 0)
        {
            arguments.Add("--threads-batch");
            arguments.Add(batchThreads.ToString(CultureInfo.InvariantCulture));
        }

        if (options.SleepIdleSeconds is { } sleepSeconds && sleepSeconds > 0)
        {
            arguments.Add("--sleep-idle-seconds");
            arguments.Add(sleepSeconds.ToString(CultureInfo.InvariantCulture));
        }

        return arguments;
    }

    internal static bool ShouldRetryOnCpuFallback(
        EgOneServerOptions options,
        EgOneEndpoint? gpuEndpoint,
        bool isCancellationRequested) =>
        gpuEndpoint is null &&
        !isCancellationRequested &&
        options.AllowCpuFallback &&
        options.GpuLayers is > 0;

    internal static TimeSpan ResolveInitialAttemptTimeout(EgOneServerOptions options)
    {
        var effective = options.EffectiveStartupTimeout;
        if (options.AllowCpuFallback && options.GpuLayers is > 0 && effective > TimeSpan.FromSeconds(30))
        {
            return TimeSpan.FromSeconds(30);
        }

        return effective;
    }

    private async Task<EgOneEndpoint?> StartCoreAsync(CancellationToken cancellationToken)
    {
        var terminations = Volatile.Read(ref _terminations);
        _lastStartFailure = EgOneStartFailure.None;
        if (!File.Exists(_options.ServerExecutable))
        {
            _lastStartFailure = EgOneStartFailure.ServerMissing;
            return null;
        }

        _isStarting = true;
        NotifyServerActivityChanged();
        try
        {
            var options = _options;
            if (options.ResolveModelFile is { } resolve)
            {
                try
                {
                    options = options with { ModelFile = await resolve(cancellationToken).ConfigureAwait(false) };
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _lastStartFailure = EgOneStartFailure.ModelMissing;
                    return null;
                }
            }

            if (!File.Exists(options.ModelFile))
            {
                _lastStartFailure = EgOneStartFailure.ModelMissing;
                return null;
            }

            // TERMINATED WHILE THE MODEL WAS BEING LOOKED UP: there was no process to kill then, so
            // none may be started now. The load's own token is asked too: a terminate that landed before
            // the count above was read is in neither count, and it cancelled this load.
            if (_disposed || cancellationToken.IsCancellationRequested ||
                terminations != Volatile.Read(ref _terminations))
            {
                return null;
            }

            var initialOptions = options with { StartupTimeout = ResolveInitialAttemptTimeout(options) };
            var endpoint = await StartWithOptionsAsync(initialOptions, terminations, cancellationToken).ConfigureAwait(false);
            if (terminations == Volatile.Read(ref _terminations) &&
                ShouldRetryOnCpuFallback(options, endpoint, cancellationToken.IsCancellationRequested))
            {
                var cpuOptions = options with { GpuLayers = 0, AllowCpuFallback = false };
                endpoint = await StartWithOptionsAsync(cpuOptions, terminations, cancellationToken).ConfigureAwait(false);
            }

            return endpoint;
        }
        finally
        {
            _isStarting = false;
            NotifyServerActivityChanged();
        }
    }

    public EgOneEndpoint? TryGetReadyEndpoint()
    {
        if (_disposed)
        {
            return null;
        }

        var endpoint = _endpoint;
        var process = _process;
        if (endpoint is null || process is null)
        {
            return null;
        }

        try
        {
            return process.HasExited ? null : endpoint;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<EgOneEndpoint?> StartWithOptionsAsync(
        EgOneServerOptions attemptOptions,
        int terminations,
        CancellationToken cancellationToken)
    {
        var port = FindFreePort();
        var authToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var startInfo = new ProcessStartInfo
        {
            FileName = attemptOptions.ServerExecutable,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (var argument in CreateArguments(attemptOptions, port, authToken))
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Exited += OnOwnedProcessExited;
        try
        {
            if (!process.Start())
            {
                process.Exited -= OnOwnedProcessExited;
                process.Dispose();
                return null;
            }

            var processJob = WindowsProcessJob.TryCreateFor(process);
            if (processJob is null)
            {
                process.Exited -= OnOwnedProcessExited;
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                process.Dispose();
                return null;
            }

            // A person waits for the polished text too, with the app in the tray (#538).
            _ = WindowsPowerThrottling.TryKeepAtFullSpeed(process);
            _process = process;
            _processJob = processJob;
            if (terminations != Volatile.Read(ref _terminations))
            {
                await StopOwnedProcessAsync().ConfigureAwait(false);
                return null;
            }

            var endpoint = new EgOneEndpoint(port, authToken, attemptOptions.ContextTokens);
            var ready = await AwaitReadyAsync(
                endpoint,
                attemptOptions.EffectiveStartupTimeout,
                cancellationToken).ConfigureAwait(false);
            if (!ready)
            {
                _lastStartFailure = terminations != Volatile.Read(ref _terminations)
                    ? EgOneStartFailure.None
                    : _process is { HasExited: false } ? EgOneStartFailure.NotReady : EgOneStartFailure.Exited;
                await StopOwnedProcessAsync().ConfigureAwait(false);
                return null;
            }

            _isUsingAccelerator = attemptOptions.GpuLayers is > 0;
            _hasReachedReady = true;
            MarkEndpointReadyAndNotify(endpoint);
            return endpoint;
        }
        catch (OperationCanceledException)
        {
            await StopOwnedProcessAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (
            exception is Win32Exception or IOException or InvalidOperationException)
        {
            _lastStartFailure = EgOneStartFailure.Exited;
            await StopOwnedProcessAsync().ConfigureAwait(false);
            return null;
        }
    }

    private async Task<bool> AwaitReadyAsync(
        EgOneEndpoint endpoint,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_process is null || _process.HasExited)
            {
                return false;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.HealthUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.AuthToken);
            try
            {
                using var response = await SendWithinAsync(
                    _healthClient, request, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return true;
                }
            }
            catch (Exception exception) when (
                exception is HttpRequestException or TimeoutException or TaskCanceledException)
            {
                if (exception is TaskCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>Asks the polish server for its headers, and ends the request itself at the limit.</summary>
    /// <remarks>
    /// Windows takes just over two seconds to refuse a port nobody listens on yet. A request that was only
    /// walked away from at two seconds failed afterwards, unseen, and each one became an error report (#868).
    /// </remarks>
    internal static async Task<HttpResponseMessage> SendWithinAsync(
        HttpClient client,
        HttpRequestMessage request,
        TimeSpan limit,
        CancellationToken cancellationToken)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ending.CancelAfter(limit);
        return await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, ending.Token).ConfigureAwait(false);
    }

    private static int FindFreePort()
    {
        while (true)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            if (port >= 8_082)
            {
                return port;
            }
        }
    }

    public void BeginModelRequest()
    {
        if (_disposed)
        {
            return;
        }

        EgOneServerActivity? notifyActivity = null;
        lock (_activityNotifyLock)
        {
            if (_disposed)
            {
                return;
            }

            _activeModelRequests++;
            Volatile.Write(ref _lastModelActivityTick, _timeProvider.GetTimestamp());
            _hasModelActivityTick = true;
            DisarmSleepIdleTimerLocked();
            if (TryComputeActivityTransitionLocked(out var next))
            {
                notifyActivity = next;
            }
        }

        if (notifyActivity is not null)
        {
            ServerActivityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void EndModelRequest()
    {
        EgOneServerActivity? notifyActivity = null;
        lock (_activityNotifyLock)
        {
            if (_activeModelRequests > 0)
            {
                _activeModelRequests--;
            }

            if (_disposed)
            {
                DisarmSleepIdleTimerLocked();
            }
            else
            {
                Volatile.Write(ref _lastModelActivityTick, _timeProvider.GetTimestamp());
                _hasModelActivityTick = true;
                if (_activeModelRequests == 0 && _endpoint is not null && IsOwnedServerAlive())
                {
                    ArmSleepIdleTimerLocked();
                }
            }

            if (TryComputeActivityTransitionLocked(out var next))
            {
                notifyActivity = next;
            }
        }

        if (notifyActivity is not null)
        {
            ServerActivityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal void MarkEndpointReadyForTesting(EgOneEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        _assumeProcessAliveForTesting = true;
        MarkEndpointReadyAndNotify(endpoint);
    }

    private async Task StopOwnedProcessAsync()
    {
        _endpoint = null;
        _assumeProcessAliveForTesting = false;
        DisposeSleepIdleTimer();
        var process = Interlocked.Exchange(ref _process, null);
        var processJob = Interlocked.Exchange(ref _processJob, null);
        if (process is null)
        {
            processJob?.Dispose();
            NotifyServerActivityChanged();
            return;
        }

        process.Exited -= OnOwnedProcessExited;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or Win32Exception or TimeoutException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            process.Dispose();
            processJob?.Dispose();
            NotifyServerActivityChanged();
        }
    }

    public void TerminateImmediately()
    {
        Interlocked.Increment(ref _terminations);
        StopLoad();
        _endpoint = null;
        _isStarting = false;
        _assumeProcessAliveForTesting = false;
        DisposeSleepIdleTimer();
        var process = Interlocked.Exchange(ref _process, null);
        var processJob = Interlocked.Exchange(ref _processJob, null);
        if (process is null)
        {
            processJob?.Dispose();
            NotifyServerActivityChanged();
            return;
        }

        process.Exited -= OnOwnedProcessExited;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            // The exact owned process already exited between the state check and the kill.
        }
        finally
        {
            process.Dispose();
            processJob?.Dispose();
            NotifyServerActivityChanged();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Claimed under the lock: of two closings at once, only one may wait for the gate and dispose it.
        if (!StopLoad(forGood: true))
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _isStarting = false;
            _assumeProcessAliveForTesting = false;
            DisposeSleepIdleTimer();
            await StopOwnedProcessAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
            _healthClient.Dispose();
            NotifyServerActivityChanged();
        }

        GC.SuppressFinalize(this);
    }

    private bool IsOwnedServerAlive() =>
        _assumeProcessAliveForTesting || IsProcessAlive(_process);

    private bool IsSleptForIdle()
    {
        if (_options.SleepIdleSeconds is not > 0 ||
            Volatile.Read(ref _activeModelRequests) > 0 ||
            !_hasModelActivityTick)
        {
            return false;
        }

        var lastTick = Volatile.Read(ref _lastModelActivityTick);
        return _timeProvider.GetElapsedTime(lastTick) >= TimeSpan.FromSeconds(_options.SleepIdleSeconds.Value);
    }

    private void MarkEndpointReadyAndNotify(EgOneEndpoint endpoint)
    {
        var changed = false;
        lock (_activityNotifyLock)
        {
            if (!_disposed)
            {
                Volatile.Write(ref _lastModelActivityTick, _timeProvider.GetTimestamp());
                _hasModelActivityTick = true;
                _endpoint = endpoint;
                if (_activeModelRequests == 0)
                {
                    ArmSleepIdleTimerLocked();
                }
            }

            changed = TryComputeActivityTransitionLocked(out _);
        }

        if (changed)
        {
            ServerActivityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RecordModelActivityAndArmTimer()
    {
        if (_disposed)
        {
            return;
        }

        var changed = false;
        lock (_activityNotifyLock)
        {
            if (!_disposed)
            {
                Volatile.Write(ref _lastModelActivityTick, _timeProvider.GetTimestamp());
                _hasModelActivityTick = true;
                if (_activeModelRequests == 0 && _endpoint is not null && IsOwnedServerAlive())
                {
                    ArmSleepIdleTimerLocked();
                }
            }

            changed = TryComputeActivityTransitionLocked(out _);
        }

        if (changed)
        {
            ServerActivityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ArmSleepIdleTimerLocked()
    {
        if (_disposed || _options.SleepIdleSeconds is not > 0)
        {
            return;
        }

        var delay = TimeSpan.FromSeconds(_options.SleepIdleSeconds.Value);
        if (_sleepIdleTimer is null)
        {
            _sleepIdleTimer = _timeProvider.CreateTimer(
                OnSleepIdleTimerElapsed,
                null,
                delay,
                Timeout.InfiniteTimeSpan);
        }
        else
        {
            _sleepIdleTimer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void DisarmSleepIdleTimerLocked()
    {
        _sleepIdleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void DisposeSleepIdleTimer()
    {
        ITimer? timer;
        lock (_activityNotifyLock)
        {
            timer = _sleepIdleTimer;
            _sleepIdleTimer = null;
        }

        timer?.Dispose();
    }

    private void OnSleepIdleTimerElapsed(object? state)
    {
        if (_disposed)
        {
            return;
        }

        NotifyServerActivityChanged();
    }

    private bool TryComputeActivityTransitionLocked(out EgOneServerActivity current)
    {
        current = ServerActivity;
        if (_lastPublishedActivity == (int)current)
        {
            return false;
        }

        _lastPublishedActivity = (int)current;
        return true;
    }

    private static bool IsProcessAlive(Process? process)
    {
        if (process is null)
        {
            return false;
        }

        try
        {
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    private void OnOwnedProcessExited(object? sender, EventArgs args) =>
        NotifyServerActivityChanged();

    private void NotifyServerActivityChanged()
    {
        bool changed;
        lock (_activityNotifyLock)
        {
            changed = TryComputeActivityTransitionLocked(out _);
        }

        if (changed)
        {
            ServerActivityChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
