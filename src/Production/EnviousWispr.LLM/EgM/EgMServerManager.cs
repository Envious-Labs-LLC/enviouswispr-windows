using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using EnviousWispr.Core.Networking;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.LLM.EgM;

public static class EgMRuntimeDefaults
{
    public const string ModelId = "eg-m";
    public const string ModelEntrypointFilename = "egm-base-00001-of-00024.gguf";
    public const string LoraFilename = "egm-12b-biz-dpo-v2-lora.gguf";
    public const string ArtifactRevision = "egm-1.1-g4-12b-biz-v2-s045-v53";
    public const double DefaultLoraScale = 0.45;
    public const int DefaultContextTokens = 16_384;
    public const int HighMemoryContextTokens = 49_152;
    public const int DefaultFitContextTokens = 16_384;
    public const int DefaultFitTargetMiB = 1_024;
    public const int OutputReserveTokens = 2_304;
    public const int DefaultReasoningBudgetTokens = 256;
    public const int DefaultSleepIdleSeconds = 120;
    public const double DefaultDryMultiplier = 0.8;
    public const int DefaultDryAllowedLength = 4;
    public const int DefaultDryPenaltyLastN = 256;
    public const double DefaultRepeatPenalty = 1.0;

    public static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(900);
    public static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromSeconds(120);
}

public enum EgMRuntimeMode
{
    None = 0,
    GpuFit = 1,
    CpuFallback = 2,
    CpuOnly = 3,
}

public enum EgMStartFailure
{
    None = 0,
    ServerMissing = 1,
    ModelMissing = 2,
    LoraMissing = 3,
    InvalidAdapterPath = 4,
    NotReady = 5,
    Exited = 6,
    LoraVerificationFailed = 7,
    ProcessStartFailed = 8,
}

public sealed record EgMLoraAdapterInfo(
    int Id,
    string? Path,
    double Scale,
    bool IsActive)
{
    public bool IsVerifiedActive => IsActive && double.IsFinite(Scale) && Scale > 0.0;
}

public sealed record EgMServerEndpoint(
    int Port,
    string AuthToken,
    int ContextTokens,
    EgMRuntimeMode RuntimeMode,
    IReadOnlyList<EgMLoraAdapterInfo> LoraAdapters)
{
    public Uri HealthUri => new($"http://127.0.0.1:{Port}/health", UriKind.Absolute);

    public Uri LoraAdaptersUri => new($"http://127.0.0.1:{Port}/lora-adapters", UriKind.Absolute);

    public Uri SlotsUri => new($"http://127.0.0.1:{Port}/slots", UriKind.Absolute);

    public Uri PropsUri => new($"http://127.0.0.1:{Port}/props", UriKind.Absolute);

    public Uri ChatCompletionsUri =>
        new($"http://127.0.0.1:{Port}/v1/chat/completions", UriKind.Absolute);
}

public sealed record EgMModelFiles(
    string ModelEntryPath,
    string? LoraPath = null);

public sealed record EgMServerOptions(
    string ServerExecutable,
    string ModelEntryPath,
    string? LoraPath = null,
    double LoraScale = EgMRuntimeDefaults.DefaultLoraScale,
    int ContextTokens = EgMRuntimeDefaults.DefaultContextTokens,
    int FitContextTokens = EgMRuntimeDefaults.DefaultFitContextTokens,
    int FitTargetMiB = EgMRuntimeDefaults.DefaultFitTargetMiB,
    bool PreferGpu = true,
    bool AllowCpuFallback = true,
    int? Threads = null,
    int? BatchThreads = null,
    int? SleepIdleSeconds = EgMRuntimeDefaults.DefaultSleepIdleSeconds,
    bool EnableReasoning = true,
    int ReasoningBudgetTokens = EgMRuntimeDefaults.DefaultReasoningBudgetTokens,
    double DryMultiplier = EgMRuntimeDefaults.DefaultDryMultiplier,
    double? DryBase = null,
    int DryAllowedLength = EgMRuntimeDefaults.DefaultDryAllowedLength,
    int DryPenaltyLastN = EgMRuntimeDefaults.DefaultDryPenaltyLastN,
    double RepeatPenalty = EgMRuntimeDefaults.DefaultRepeatPenalty,
    TimeSpan? StartupTimeout = null,
    TimeSpan? HealthPollInterval = null,
    Func<CancellationToken, Task<EgMModelFiles>>? ResolveModelFiles = null)
{
    public TimeSpan EffectiveStartupTimeout => StartupTimeout ?? EgMRuntimeDefaults.DefaultStartupTimeout;

    public TimeSpan EffectiveHealthPollInterval => HealthPollInterval ?? TimeSpan.FromMilliseconds(200);

    public string ResolveEffectiveLoraPath(string modelEntryPath)
    {
        if (!string.IsNullOrWhiteSpace(LoraPath))
        {
            return LoraPath.Trim();
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(modelEntryPath)) ?? string.Empty;
        return Path.Combine(dir, EgMRuntimeDefaults.LoraFilename);
    }
}

public sealed record EgMProcessLaunchSpec(
    string ExecutablePath,
    string WorkingDirectory,
    IReadOnlyList<string> Arguments);

public interface IEgMProcessHandle : IDisposable
{
    int ProcessId { get; }

    bool HasExited { get; }

    int ExitCode { get; }

    void Kill(bool entireProcessTree);

    Task WaitForExitAsync(CancellationToken cancellationToken = default);
}

public interface IEgMProcessLauncher
{
    IEgMProcessHandle Start(EgMProcessLaunchSpec spec);
}

public interface IEgMGpuProbe
{
    bool IsVulkanAvailable(string serverExecutablePath);
}

public sealed record EgMRuntimeDiagnostics(
    EgMRuntimeMode ActiveMode,
    int? OwnedProcessId,
    int? Port,
    int ContextTokens,
    IReadOnlyList<EgMLoraAdapterInfo> LoraAdapters,
    EgMStartFailure LastStartFailure,
    int AttemptCount,
    bool UsedCpuFallback);

public interface IEgMServerRuntime : IAsyncDisposable
{
    int? OwnedProcessId { get; }

    EgMRuntimeMode ActiveMode { get; }

    EgMStartFailure LastStartFailure { get; }

    EgMRuntimeDiagnostics GetDiagnostics();

    Task<EgMServerEndpoint?> EnsureReadyAsync(CancellationToken cancellationToken = default);

    Task<EgMServerLease?> BorrowAsync(CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);

    void TerminateImmediately();
}

public sealed class EgMServerLease : IAsyncDisposable
{
    private readonly EgMServerManager _manager;
    private readonly bool _stopOnDispose;
    private int _released;

    internal EgMServerLease(
        EgMServerManager manager,
        EgMServerEndpoint endpoint,
        bool stopOnDispose)
    {
        _manager = manager;
        Endpoint = endpoint;
        _stopOnDispose = stopOnDispose;
    }

    public EgMServerEndpoint Endpoint { get; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        await _manager.ReleaseLeaseAsync(_stopOnDispose).ConfigureAwait(false);
    }
}

/// <summary>
/// Owns the private per-attempt <c>llama-server.exe</c> runtime for EG-M summaries.
/// Uses relative model/LoRA filenames inside <c>WorkingDirectory</c> to avoid Windows drive colon
/// collisions with <c>--lora-scaled</c>, prefers Vulkan <c>--fit on</c> with automatic single CPU fallback,
/// verifies active LoRA scaling via <c>/lora-adapters</c>, and tears down promptly on completion or preemption.
/// </summary>
public sealed class EgMServerManager : IEgMServerRuntime
{
    private readonly EgMServerOptions _options;
    private readonly HttpClient _httpClient;
    private readonly IEgMProcessLauncher _processLauncher;
    private readonly IEgMGpuProbe _gpuProbe;
    private readonly TimeProvider _timeProvider;
    private readonly Func<int> _portAllocator;
    private readonly SemaphoreSlim _borrowGate = new(1, 1);
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly Lock _startupLock = new();
    private readonly Lock _disposeLock = new();

    private CancellationTokenSource? _startupStopCts;
    private IEgMProcessHandle? _process;
    private volatile EgMServerEndpoint? _endpoint;
    private volatile EgMRuntimeMode _activeMode;
    private volatile EgMStartFailure _lastStartFailure;
    private int _stopGeneration;
    private int _attemptCount;
    private int _activeGateUsers;
    private readonly TaskCompletionSource _gateUsersDrained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _usedCpuFallback;
    private volatile bool _disposed;

    public EgMServerManager(EgMServerOptions options, HttpMessageHandler? httpHandler = null)
        : this(options, httpHandler, processLauncher: null, gpuProbe: null, timeProvider: null, portAllocator: null)
    {
    }

    internal EgMServerManager(
        EgMServerOptions options,
        HttpMessageHandler? httpHandler,
        IEgMProcessLauncher? processLauncher,
        IEgMGpuProbe? gpuProbe,
        TimeProvider? timeProvider,
        Func<int>? portAllocator = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ServerExecutable);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelEntryPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ContextTokens, 1_024);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.FitContextTokens, 1_024);
        ArgumentOutOfRangeException.ThrowIfNegative(options.FitTargetMiB);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.LoraScale, 0.0);
        if (!double.IsFinite(options.LoraScale))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "LoRA scale must be finite.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.EffectiveStartupTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.EffectiveHealthPollInterval, TimeSpan.Zero);
        if (options.SleepIdleSeconds is { } sleepSeconds)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sleepSeconds, 0);
        }

        _options = options;
        _processLauncher = processLauncher ?? new WindowsEgMProcessLauncher();
        _gpuProbe = gpuProbe ?? new WindowsVulkanGpuProbe();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _portAllocator = portAllocator ?? FindFreePort;
        _httpClient = SharedHttpClients.CreateClient(
            httpHandler,
            HttpClientProfile.NoRedirectNoCookies,
            Timeout.InfiniteTimeSpan);
    }

    public int? OwnedProcessId
    {
        get
        {
            var process = Volatile.Read(ref _process);
            if (process is null)
            {
                return null;
            }

            try
            {
                return process.HasExited ? null : process.ProcessId;
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
            {
                return null;
            }
        }
    }

    public EgMRuntimeMode ActiveMode => _activeMode;

    public EgMStartFailure LastStartFailure => _lastStartFailure;

    public EgMRuntimeDiagnostics GetDiagnostics()
    {
        var endpoint = _endpoint;
        return new EgMRuntimeDiagnostics(
            ActiveMode: _activeMode,
            OwnedProcessId: OwnedProcessId,
            Port: endpoint?.Port,
            ContextTokens: endpoint?.ContextTokens ?? _options.ContextTokens,
            LoraAdapters: endpoint?.LoraAdapters ?? [],
            LastStartFailure: _lastStartFailure,
            AttemptCount: Volatile.Read(ref _attemptCount),
            UsedCpuFallback: _usedCpuFallback);
    }

    public async Task<EgMServerLease?> BorrowAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(!TryEnterGateUser(), this);

        var handedOver = false;
        try
        {
            await _borrowGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            var borrowGateHeld = true;
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var endpoint = await EnsureReadyCoreAsync(cancellationToken).ConfigureAwait(false);
                if (endpoint is null)
                {
                    return null;
                }

                handedOver = true;
                borrowGateHeld = false;
                return new EgMServerLease(this, endpoint, stopOnDispose: true);
            }
            finally
            {
                if (borrowGateHeld)
                {
                    _borrowGate.Release();
                }
            }
        }
        finally
        {
            if (!handedOver)
            {
                ExitGateUser();
            }
        }
    }

    internal async Task ReleaseLeaseAsync(bool stopOnDispose)
    {
        try
        {
            if (stopOnDispose && !_disposed)
            {
                await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _borrowGate.Release();
            ExitGateUser();
        }
    }

    public async Task<EgMServerEndpoint?> EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(!TryEnterGateUser(), this);

        try
        {
            return await EnsureReadyCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitGateUser();
        }
    }

    private async Task<EgMServerEndpoint?> EnsureReadyCoreAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? linkedStop = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_endpoint is { } existing && IsProcessAlive(Volatile.Read(ref _process)))
            {
                return existing;
            }

            var stopGeneration = Volatile.Read(ref _stopGeneration);
            CancellationTokenSource internalStop;
            lock (_startupLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _startupStopCts?.Dispose();
                internalStop = new CancellationTokenSource();
                _startupStopCts = internalStop;
            }

            linkedStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, internalStop.Token);
            return await StartCoreAsync(stopGeneration, linkedStop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _disposed)
        {
            throw new ObjectDisposedException(nameof(EgMServerManager));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Stopped or preempted via StopAsync / TerminateImmediately during startup.
            return null;
        }
        finally
        {
            linkedStop?.Dispose();
            lock (_startupLock)
            {
                _startupStopCts?.Dispose();
                _startupStopCts = null;
            }

            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!TryEnterGateUser())
        {
            Interlocked.Increment(ref _stopGeneration);
            CancelStartup();
            await StopOwnedProcessAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            await StopCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitGateUser();
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _stopGeneration);
        CancelStartup();

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopOwnedProcessAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void TerminateImmediately()
    {
        Interlocked.Increment(ref _stopGeneration);
        CancelStartup();
        _endpoint = null;
        _activeMode = EgMRuntimeMode.None;
        var process = Interlocked.Exchange(ref _process, null);
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
        }
        finally
        {
            try
            {
                process.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task waitDrained;
        lock (_disposeLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            waitDrained = _activeGateUsers == 0 ? Task.CompletedTask : _gateUsersDrained.Task;
        }

        Interlocked.Increment(ref _stopGeneration);
        CancelStartup();
        TerminateImmediately();

        try
        {
            await waitDrained.ConfigureAwait(false);
            await StopOwnedProcessAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Dispose();
            _borrowGate.Dispose();
            _httpClient.Dispose();
            lock (_startupLock)
            {
                _startupStopCts?.Dispose();
                _startupStopCts = null;
            }
        }

        GC.SuppressFinalize(this);
    }

    private bool TryEnterGateUser()
    {
        lock (_disposeLock)
        {
            if (_disposed)
            {
                return false;
            }

            _activeGateUsers++;
            return true;
        }
    }

    private void ExitGateUser()
    {
        TaskCompletionSource? completed = null;
        lock (_disposeLock)
        {
            if (_activeGateUsers > 0)
            {
                _activeGateUsers--;
            }

            if (_disposed && _activeGateUsers == 0)
            {
                completed = _gateUsersDrained;
            }
        }

        completed?.TrySetResult();
    }

    internal static (string WorkingDirectory, string RelativeModelEntry, string RelativeLora) ResolveRelativeLaunchPaths(
        string modelEntryPath,
        string loraPath)
    {
        var fullModel = Path.GetFullPath(modelEntryPath);
        var workingDirectory = Path.GetDirectoryName(fullModel);
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            throw new ArgumentException("Model entry path must include a parent directory.", nameof(modelEntryPath));
        }

        var fullLora = Path.GetFullPath(loraPath);
        var relativeModel = Path.GetRelativePath(workingDirectory, fullModel);
        var relativeLora = Path.GetRelativePath(workingDirectory, fullLora);
        return (workingDirectory, relativeModel, relativeLora);
    }

    internal static bool IsSafeRelativeLoraArgument(string relativeLora) =>
        !string.IsNullOrWhiteSpace(relativeLora) &&
        !Path.IsPathRooted(relativeLora) &&
        !relativeLora.Contains(':', StringComparison.Ordinal) &&
        !relativeLora.Contains(',', StringComparison.Ordinal);

    internal static IReadOnlyList<string> CreateArguments(
        EgMServerOptions options,
        EgMRuntimeMode mode,
        string relativeModelEntry,
        string relativeLora,
        int port,
        string authToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeModelEntry);
        if (!IsSafeRelativeLoraArgument(relativeLora))
        {
            throw new ArgumentException(
                "LoRA adapter argument must be a relative path free of ':' and ',' delimiters.",
                nameof(relativeLora));
        }

        var (threads, batchThreads) = ResolveThreadCounts(options);
        var loraArg = string.Create(CultureInfo.InvariantCulture, $"{relativeLora}:{options.LoraScale:0.0000}");

        var arguments = new List<string>
        {
            "-m", relativeModelEntry,
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "-c", options.ContextTokens.ToString(CultureInfo.InvariantCulture),
            "--api-key", authToken,
            "-fa", "on",
            "--cache-type-k", "q8_0",
            "--cache-type-v", "q8_0",
            "--cache-ram", "0",
            "--cache-prompt",
            "--jinja",
            "-np", "1",
            "--no-warmup",
            "--repeat-penalty", options.RepeatPenalty.ToString("0.0###", CultureInfo.InvariantCulture),
            "--dry-multiplier", options.DryMultiplier.ToString("0.0###", CultureInfo.InvariantCulture),
        };

        if (options.DryBase is { } dryBase)
        {
            arguments.Add("--dry-base");
            arguments.Add(dryBase.ToString("0.0###", CultureInfo.InvariantCulture));
        }

        arguments.Add("--dry-allowed-length");
        arguments.Add(options.DryAllowedLength.ToString(CultureInfo.InvariantCulture));
        arguments.Add("--dry-penalty-last-n");
        arguments.Add(options.DryPenaltyLastN.ToString(CultureInfo.InvariantCulture));

        if (options.EnableReasoning)
        {
            arguments.Add("--reasoning");
            arguments.Add("on");
            arguments.Add("--reasoning-format");
            arguments.Add("deepseek");
            arguments.Add("--reasoning-budget");
            arguments.Add(options.ReasoningBudgetTokens.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            arguments.Add("--reasoning");
            arguments.Add("off");
        }

        arguments.Add("--lora-scaled");
        arguments.Add(loraArg);

        if (options.SleepIdleSeconds is { } sleepSeconds && sleepSeconds > 0)
        {
            arguments.Add("--sleep-idle-seconds");
            arguments.Add(sleepSeconds.ToString(CultureInfo.InvariantCulture));
        }

        arguments.Add("--threads");
        arguments.Add(threads.ToString(CultureInfo.InvariantCulture));
        arguments.Add("--threads-batch");
        arguments.Add(batchThreads.ToString(CultureInfo.InvariantCulture));

        if (mode == EgMRuntimeMode.GpuFit)
        {
            arguments.Add("--fit");
            arguments.Add("on");
            arguments.Add("--fit-ctx");
            arguments.Add(options.FitContextTokens.ToString(CultureInfo.InvariantCulture));
            arguments.Add("--fit-target");
            arguments.Add(options.FitTargetMiB.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            arguments.Add("--gpu-layers");
            arguments.Add("0");
            arguments.Add("--fit");
            arguments.Add("off");
        }

        return arguments;
    }

    internal static (int Threads, int BatchThreads) ResolveThreadCounts(EgMServerOptions options)
    {
        if (options.Threads is { } explicitThreads and > 0)
        {
            var explicitBatch = options.BatchThreads is { } batch and > 0
                ? Math.Max(explicitThreads, batch)
                : Math.Clamp(explicitThreads * 2, explicitThreads, 16);
            return (explicitThreads, explicitBatch);
        }

        var physicalCores = Math.Max(1, Environment.ProcessorCount / 2);
        var defaultThreads = Math.Clamp(physicalCores, 2, 8);
        var defaultBatch = options.BatchThreads is { } b and > 0
            ? Math.Max(defaultThreads, b)
            : Math.Clamp(physicalCores, defaultThreads, 16);
        return (defaultThreads, defaultBatch);
    }

    internal static TimeSpan ResolveInitialAttemptTimeout(EgMServerOptions options, EgMRuntimeMode initialMode)
    {
        var effective = options.EffectiveStartupTimeout;
        if (initialMode == EgMRuntimeMode.GpuFit &&
            options.AllowCpuFallback &&
            effective > TimeSpan.FromSeconds(40))
        {
            return TimeSpan.FromTicks(effective.Ticks / 2);
        }

        return effective;
    }

    private async Task<EgMServerEndpoint?> StartCoreAsync(int stopGeneration, CancellationToken cancellationToken)
    {
        _lastStartFailure = EgMStartFailure.None;
        _activeMode = EgMRuntimeMode.None;
        _usedCpuFallback = false;

        if (!File.Exists(_options.ServerExecutable))
        {
            _lastStartFailure = EgMStartFailure.ServerMissing;
            return null;
        }

        var options = _options;
        if (options.ResolveModelFiles is { } resolve)
        {
            try
            {
                var resolved = await resolve(cancellationToken).ConfigureAwait(false);
                options = options with
                {
                    ModelEntryPath = resolved.ModelEntryPath,
                    LoraPath = resolved.LoraPath ?? options.LoraPath,
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                _lastStartFailure = EgMStartFailure.ModelMissing;
                return null;
            }
        }

        var modelPath = options.ModelEntryPath;
        var loraPath = options.ResolveEffectiveLoraPath(modelPath);

        if (!File.Exists(modelPath))
        {
            _lastStartFailure = EgMStartFailure.ModelMissing;
            return null;
        }

        if (!File.Exists(loraPath))
        {
            _lastStartFailure = EgMStartFailure.LoraMissing;
            return null;
        }

        var (workingDirectory, relativeModel, relativeLora) = ResolveRelativeLaunchPaths(modelPath, loraPath);
        if (!IsSafeRelativeLoraArgument(relativeLora))
        {
            _lastStartFailure = EgMStartFailure.InvalidAdapterPath;
            return null;
        }

        if (_disposed || cancellationToken.IsCancellationRequested || stopGeneration != Volatile.Read(ref _stopGeneration))
        {
            return null;
        }

        await StopOwnedProcessAsync().ConfigureAwait(false);

        var gpuAvailable = options.PreferGpu && _gpuProbe.IsVulkanAvailable(options.ServerExecutable);
        var initialMode = gpuAvailable ? EgMRuntimeMode.GpuFit : EgMRuntimeMode.CpuOnly;
        var initialTimeout = ResolveInitialAttemptTimeout(options, initialMode);

        var endpoint = await StartSingleAttemptAsync(
            options,
            initialMode,
            workingDirectory,
            relativeModel,
            relativeLora,
            initialTimeout,
            stopGeneration,
            cancellationToken).ConfigureAwait(false);

        if (endpoint is null &&
            initialMode == EgMRuntimeMode.GpuFit &&
            options.AllowCpuFallback &&
            !_disposed &&
            !cancellationToken.IsCancellationRequested &&
            stopGeneration == Volatile.Read(ref _stopGeneration))
        {
            _usedCpuFallback = true;
            var remainingBudget = options.EffectiveStartupTimeout - initialTimeout;
            var fallbackTimeout = remainingBudget > TimeSpan.FromSeconds(5)
                ? remainingBudget
                : options.EffectiveStartupTimeout;
            endpoint = await StartSingleAttemptAsync(
                options,
                EgMRuntimeMode.CpuFallback,
                workingDirectory,
                relativeModel,
                relativeLora,
                fallbackTimeout,
                stopGeneration,
                cancellationToken).ConfigureAwait(false);
        }

        return endpoint;
    }

    private async Task<EgMServerEndpoint?> StartSingleAttemptAsync(
        EgMServerOptions options,
        EgMRuntimeMode mode,
        string workingDirectory,
        string relativeModel,
        string relativeLora,
        TimeSpan startupTimeout,
        int stopGeneration,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _attemptCount);
        var port = _portAllocator();
        var authToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var arguments = CreateArguments(options, mode, relativeModel, relativeLora, port, authToken);
        var spec = new EgMProcessLaunchSpec(options.ServerExecutable, workingDirectory, arguments);

        IEgMProcessHandle? process = null;
        try
        {
            process = _processLauncher.Start(spec);
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException)
        {
            _lastStartFailure = EgMStartFailure.ProcessStartFailed;
            return null;
        }

        Volatile.Write(ref _process, process);
        if (_disposed || cancellationToken.IsCancellationRequested || stopGeneration != Volatile.Read(ref _stopGeneration))
        {
            await StopOwnedProcessAsync().ConfigureAwait(false);
            return null;
        }

        try
        {
            var probeEndpoint = new EgMServerEndpoint(port, authToken, options.ContextTokens, mode, []);
            var healthy = await AwaitHealthAsync(
                process,
                probeEndpoint,
                startupTimeout,
                options.EffectiveHealthPollInterval,
                cancellationToken).ConfigureAwait(false);

            if (!healthy)
            {
                _lastStartFailure = stopGeneration != Volatile.Read(ref _stopGeneration) || cancellationToken.IsCancellationRequested
                    ? EgMStartFailure.None
                    : IsProcessAlive(process) ? EgMStartFailure.NotReady : EgMStartFailure.Exited;
                await StopOwnedProcessAsync().ConfigureAwait(false);
                return null;
            }

            if (_disposed || cancellationToken.IsCancellationRequested || stopGeneration != Volatile.Read(ref _stopGeneration))
            {
                await StopOwnedProcessAsync().ConfigureAwait(false);
                return null;
            }

            var adapters = await VerifyLoraAdaptersAsync(probeEndpoint, cancellationToken).ConfigureAwait(false);
            if (adapters is null)
            {
                _lastStartFailure = EgMStartFailure.LoraVerificationFailed;
                await StopOwnedProcessAsync().ConfigureAwait(false);
                return null;
            }

            var verifiedEndpoint = probeEndpoint with { LoraAdapters = adapters };
            _endpoint = verifiedEndpoint;
            _activeMode = mode;
            _lastStartFailure = EgMStartFailure.None;
            return verifiedEndpoint;
        }
        catch (OperationCanceledException)
        {
            await StopOwnedProcessAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            _lastStartFailure = EgMStartFailure.NotReady;
            await StopOwnedProcessAsync().ConfigureAwait(false);
            return null;
        }
    }

    private async Task<bool> AwaitHealthAsync(
        IEgMProcessHandle process,
        EgMServerEndpoint endpoint,
        TimeSpan timeout,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        var startTick = _timeProvider.GetTimestamp();
        while (_timeProvider.GetElapsedTime(startTick) < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsProcessAlive(process))
            {
                return false;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.HealthUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.AuthToken);
            try
            {
                using var response = await SendWithinAsync(
                    _httpClient,
                    request,
                    TimeSpan.FromSeconds(2),
                    cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return true;
                }
            }
            catch (Exception exception) when (
                exception is HttpRequestException or TimeoutException or TaskCanceledException or OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
            }

            await Task.Delay(pollInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<IReadOnlyList<EgMLoraAdapterInfo>?> VerifyLoraAdaptersAsync(
        EgMServerEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.LoraAdaptersUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.AuthToken);
        try
        {
            using var response = await SendWithinAsync(
                _httpClient,
                request,
                TimeSpan.FromSeconds(5),
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var adapters = new List<EgMLoraAdapterInfo>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var id = item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt32(out var parsedId)
                    ? parsedId
                    : 0;
                var path = item.TryGetProperty("path", out var pathProp) && pathProp.ValueKind == JsonValueKind.String
                    ? pathProp.GetString()
                    : null;
                var scale = item.TryGetProperty("scale", out var scaleProp) && scaleProp.ValueKind == JsonValueKind.Number && scaleProp.TryGetDouble(out var parsedScale)
                    ? parsedScale
                    : 0.0;
                var isActive = double.IsFinite(scale) && scale > 0.0;
                adapters.Add(new EgMLoraAdapterInfo(id, path, scale, isActive));
            }

            return adapters.Any(adapter => adapter.IsVerifiedActive) ? adapters : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException or TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    internal static async Task<HttpResponseMessage> SendWithinAsync(
        HttpClient client,
        HttpRequestMessage request,
        TimeSpan limit,
        CancellationToken cancellationToken)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ending.CancelAfter(limit);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ending.Token)
            .ConfigureAwait(false);
    }

    private async Task StopOwnedProcessAsync()
    {
        _endpoint = null;
        _activeMode = EgMRuntimeMode.None;
        var process = Interlocked.Exchange(ref _process, null);
        if (process is null)
        {
            return;
        }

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
            exception is InvalidOperationException or Win32Exception or TimeoutException or ObjectDisposedException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
            }
        }
        finally
        {
            try
            {
                process.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void CancelStartup()
    {
        CancellationTokenSource? cts;
        lock (_startupLock)
        {
            cts = _startupStopCts;
        }

        if (cts is not null)
        {
            try
            {
                _ = cts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static bool IsProcessAlive(IEgMProcessHandle? process)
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

    private static int FindFreePort()
    {
        while (true)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            if (port >= 8_082)
            {
                return port;
            }
        }
    }

    private sealed class WindowsEgMProcessLauncher : IEgMProcessLauncher
    {
        public IEgMProcessHandle Start(EgMProcessLaunchSpec spec)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = spec.ExecutablePath,
                WorkingDirectory = spec.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            foreach (var arg in spec.Arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException("Failed to start llama-server process.");
            }

            var job = WindowsProcessJob.TryCreateFor(process);
            if (OperatingSystem.IsWindows() && job is null)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                }

                process.Dispose();
                throw new InvalidOperationException("Failed to assign EG-M server process to Windows job object.");
            }

            _ = WindowsPowerThrottling.TryKeepAtFullSpeed(process);
            return new RealEgMProcessHandle(process, job);
        }
    }

    private sealed class RealEgMProcessHandle(Process process, WindowsProcessJob? job) : IEgMProcessHandle
    {
        public int ProcessId => process.Id;

        public bool HasExited => process.HasExited;

        public int ExitCode => process.ExitCode;

        public void Kill(bool entireProcessTree) => process.Kill(entireProcessTree);

        public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
            process.WaitForExitAsync(cancellationToken);

        public void Dispose()
        {
            process.Dispose();
            job?.Dispose();
        }
    }

    private sealed class WindowsVulkanGpuProbe : IEgMGpuProbe
    {
        private const uint VkStructureTypeInstanceCreateInfo = 1;
        private const uint VkPhysicalDeviceTypeIntegratedGpu = 1;
        private const uint VkPhysicalDeviceTypeDiscreteGpu = 2;
        private const uint VkPhysicalDeviceTypeVirtualGpu = 3;

        public bool IsVulkanAvailable(string serverExecutablePath)
        {
            var runtimeDirectory = Path.GetDirectoryName(serverExecutablePath);
            if (string.IsNullOrWhiteSpace(runtimeDirectory) ||
                !File.Exists(Path.Combine(runtimeDirectory, "ggml-vulkan.dll")))
            {
                return false;
            }

            if (!NativeLibrary.TryLoad("vulkan-1.dll", out var library))
            {
                return false;
            }

            var instance = nint.Zero;
            VkDestroyInstance? destroyInstance = null;
            try
            {
                var createInstance = Marshal.GetDelegateForFunctionPointer<VkCreateInstance>(
                    NativeLibrary.GetExport(library, "vkCreateInstance"));
                destroyInstance = Marshal.GetDelegateForFunctionPointer<VkDestroyInstance>(
                    NativeLibrary.GetExport(library, "vkDestroyInstance"));
                var enumeratePhysicalDevices = Marshal.GetDelegateForFunctionPointer<VkEnumeratePhysicalDevices>(
                    NativeLibrary.GetExport(library, "vkEnumeratePhysicalDevices"));
                var getPhysicalDeviceProperties = Marshal.GetDelegateForFunctionPointer<VkGetPhysicalDeviceProperties>(
                    NativeLibrary.GetExport(library, "vkGetPhysicalDeviceProperties"));

                var createInfo = new VkInstanceCreateInfo { SType = VkStructureTypeInstanceCreateInfo };
                if (createInstance(in createInfo, nint.Zero, out instance) != 0 || instance == nint.Zero)
                {
                    return false;
                }

                uint count = 0;
                if (enumeratePhysicalDevices(instance, ref count, null) != 0 || count == 0)
                {
                    return false;
                }

                var capped = Math.Min(count, 16u);
                var devices = new nint[capped];
                var result = enumeratePhysicalDevices(instance, ref capped, devices);
                if (result != 0 && result != 5)
                {
                    return false;
                }

                var propsBuffer = new byte[1024];
                for (var i = 0; i < capped; i++)
                {
                    if (devices[i] == nint.Zero)
                    {
                        continue;
                    }

                    getPhysicalDeviceProperties(devices[i], propsBuffer);
                    var deviceType = BitConverter.ToUInt32(propsBuffer, 16);
                    if (deviceType is VkPhysicalDeviceTypeDiscreteGpu
                        or VkPhysicalDeviceTypeIntegratedGpu
                        or VkPhysicalDeviceTypeVirtualGpu)
                    {
                        return true;
                    }
                }

                return false;
            }
            catch (Exception exception) when (exception is EntryPointNotFoundException or ArgumentException or DllNotFoundException)
            {
                return false;
            }
            finally
            {
                if (instance != nint.Zero && destroyInstance is not null)
                {
                    destroyInstance(instance, nint.Zero);
                }

                NativeLibrary.Free(library);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct VkInstanceCreateInfo
        {
            public uint SType;
            public nint PNext;
            public uint Flags;
            public nint PApplicationInfo;
            public uint EnabledLayerCount;
            public nint PpEnabledLayerNames;
            public uint EnabledExtensionCount;
            public nint PpEnabledExtensionNames;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int VkCreateInstance(in VkInstanceCreateInfo createInfo, nint allocator, out nint instance);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void VkDestroyInstance(nint instance, nint allocator);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int VkEnumeratePhysicalDevices(nint instance, ref uint physicalDeviceCount, [Out] nint[]? physicalDevices);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void VkGetPhysicalDeviceProperties(nint physicalDevice, [Out] byte[] properties);
    }
}
