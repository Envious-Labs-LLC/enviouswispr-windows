using EnviousWispr.Core.Localization;
using EnviousWispr.App.Composition;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Distribution;

namespace EnviousWispr.App;

/// <summary>AI Polish provider selection, local EG-1/Ollama setup and warmup, and mishearing suggestions.</summary>
public partial class App
{
    private IPolishProvider? _polishProvider;

    /// <summary>The model Ollama polish uses this launch, or null; the page will not remove it from under the provider.</summary>
    private string? _ollamaActiveModel;
    private RuntimeResourceKind _polishResource = RuntimeResourceKind.Cpu;
    private bool _polishUsesLocalRuntime;
    private CloudPolishConsent? _cloudPolishConsent;

    // Set for a provider whose words can leave this PC; false once the saved choice names another place (#652).
    private Func<bool>? _polishStillChosen;
    private string? _localPolishNotice;
    private readonly CancellationTokenSource _polishLifetime = new();
    private readonly Lock _polishWarmupLock = new();
    private CancellationTokenSource? _polishWarmupCancellation;
    private readonly Lock _polishKeepAwakeLock = new();
    private CancellationTokenSource? _polishKeepAwakeCancellation;
    private readonly Lock _repolishLock = new();
    private CancellationTokenSource _repolishCancellation = new();
    private int _repolishInFlight;
    private TaskCompletionSource? _repolishDrained;
    private Task? _polishWarmup;
    private PolishModelSource? _polishModelSource;
    private bool _polishSetupCardShownThisLaunch;
    private bool _remoteDesktopDiscoveryShownThisLaunch;

    private void CancelPolishWarmup()
    {
        CancellationTokenSource? active;
        lock (_polishWarmupLock)
        {
            active = _polishWarmupCancellation;
        }

        if (active is null)
        {
            return;
        }

        try
        {
            active.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private RepolishExecutionLease? BeginHistoryRepolishExecution(CancellationToken callerToken)
    {
        CancellationTokenSource? linked = null;
        lock (_repolishLock)
        {
            if (Leaving)
            {
                return null;
            }

            _repolishInFlight++;
            try
            {
                // A new dictation stops a re-polish that shares its work: this PC's processor, or Ollama, which takes
                // one request at a time. A cloud service's run goes on beside it, and is not paid for twice (#703).
                linked = CancellationTokenSource.CreateLinkedTokenSource(
                    callerToken,
                    _repolishCancellation.Token,
                    _polishProvider is CloudPolishProviderBase
                        ? CancellationToken.None
                        : _resourceArbiter.CurrentBackgroundToken);
            }
            catch (ObjectDisposedException)
            {
                _repolishInFlight--;
                if (_repolishInFlight == 0)
                {
                    _repolishDrained?.TrySetResult();
                    _repolishDrained = null;
                }

                return null;
            }
        }

        return new RepolishExecutionLease(() =>
        {
            linked.Dispose();
            EndHistoryRepolishExecution();
        }, linked.Token);
    }

    private void EndHistoryRepolishExecution()
    {
        lock (_repolishLock)
        {
            _repolishInFlight--;
            if (_repolishInFlight == 0)
            {
                _repolishDrained?.TrySetResult();
                _repolishDrained = null;
            }
        }
    }

    private async Task CancelAndDrainRepolishAsync()
    {
        CancellationTokenSource previous;
        Task? drainTask;
        lock (_repolishLock)
        {
            previous = _repolishCancellation;
            _repolishCancellation = new CancellationTokenSource();
            if (_repolishInFlight > 0)
            {
                _repolishDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                drainTask = _repolishDrained.Task;
            }
            else
            {
                drainTask = null;
            }
        }

        try
        {
            previous.Cancel();
        }
        finally
        {
            previous.Dispose();
        }

        if (drainTask is not null)
        {
            try
            {
                await drainTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
            }
            catch (TimeoutException)
            {
            }
        }
    }

    private void AbortPolishRuntime()
    {
        StopPolishKeepAwake();
        CancelPolishWarmup();
        (_polishProvider as EgOnePolishProvider)?.TerminateRuntimeImmediately();
    }

    private void StopPolishKeepAwake()
    {
        CancellationTokenSource? previous;
        lock (_polishKeepAwakeLock)
        {
            previous = _polishKeepAwakeCancellation;
            _polishKeepAwakeCancellation = null;
        }

        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }
    }

    private void SetPolishSessionActive(bool active)
    {
        if (active)
        {
            CancelPolishWarmup();
            _resourceArbiter.PreemptBackgroundWork();
        }

        if (!active || Leaving || _polishProvider is not EgOnePolishProvider egOneProvider)
        {
            StopPolishKeepAwake();
            return;
        }

        if (EgOnePolishProvider.ResolveKeepAwakeInterval(egOneProvider.SleepIdleSeconds) is not { } interval)
        {
            return;
        }

        CancellationTokenSource next;
        lock (_polishKeepAwakeLock)
        {
            _polishKeepAwakeCancellation?.Cancel();
            _polishKeepAwakeCancellation?.Dispose();
            next = CancellationTokenSource.CreateLinkedTokenSource(_polishLifetime.Token);
            _polishKeepAwakeCancellation = next;
        }

        var token = next.Token;
        _ = KeepPolishAwakeDuringSessionAsync(egOneProvider, interval, token);
    }

    private static async Task KeepPolishAwakeDuringSessionAsync(
        EgOnePolishProvider provider,
        TimeSpan interval,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(() => provider.TryPreWakeAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await provider.TryPreWakeAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private PolishWarmup? _polishWarmupRequest;
    private bool _polishStartNoticeShown;
    private ModelFileResolution? _egOneModelResolution;

    private PolishWarmup PolishWarmupRequest => _polishWarmupRequest ??= new(
        () => IsPolishWarmupBlocked,
        StartPolishWarmup,
        () =>
        {
            if (_polishProvider is EgOnePolishProvider or OllamaPolishProvider)
            {
                _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.PolishRuntimeDeferred));
            }
        });

    // A meeting's final transcription must not find the engine's resource taken by a warm-up.
    private bool IsPolishWarmupBlocked =>
        Leaving || IsSpeechEngineBusy || _meetingCoordinator?.HasPendingWork == true;

    /// <summary>Asks for the polish engine to be warmed, now or as soon as the app is idle.</summary>
    private void RequestPolishWarmup() => PolishWarmupRequest.Request();

    private void OnPolishStartFailed(EgOneStartFailure failure)
    {
        if (failure is not (EgOneStartFailure.ServerMissing or EgOneStartFailure.ModelMissing))
        {
            _ = RecheckPolishModelAsync();
        }

        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.PolishRuntimeDegraded,
            AppFailureCategory.LocalPolish,
            Provider: DiagnosticProviderIds.FromProviderId((_polishProvider as EgOnePolishProvider)?.ProviderId ?? "eg-one"),
            ErrorCode: failure switch
            {
                EgOneStartFailure.ServerMissing => AppErrorCode.PolishServerMissing,
                EgOneStartFailure.ModelMissing => AppErrorCode.PolishModelUnavailable,
                EgOneStartFailure.NotReady => AppErrorCode.PolishServerNotReady,
                _ => AppErrorCode.PolishServerExited,
            }));
    }

    private async Task RecheckPolishModelAsync()
    {
        if (_egOneModelResolution is { } resolution &&
            await resolution.PeekAsync(CancellationToken.None).ConfigureAwait(false) is { } modelFile)
        {
            QueueModelRecheck(Path.GetDirectoryName(modelFile));
        }
    }

    private Task<bool> StartPolishWarmup()
    {
        CancellationTokenSource? previous;
        CancellationTokenSource? next = null;
        lock (_polishWarmupLock)
        {
            previous = _polishWarmupCancellation;
            _polishWarmupCancellation = null;
            if (_polishProvider is EgOnePolishProvider or OllamaPolishProvider)
            {
                next = CancellationTokenSource.CreateLinkedTokenSource(_polishLifetime.Token);
                _polishWarmupCancellation = next;
            }
        }

        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            previous.Dispose();
        }

        if (next is null)
        {
            return Task.FromResult(true);
        }

        var warmup = _polishProvider switch
        {
            EgOnePolishProvider egOne => WarmPolishRuntimeAsync(egOne, next.Token),
            OllamaPolishProvider ollama => RunOllamaWarmupAsync(ollama, next.Token),
            _ => Task.FromResult(true),
        };
        _polishWarmup = warmup;
        return warmup;
    }

    private async Task<string> ResolveEgOneConfiguredModelFileAsync(
        string modelId,
        string? environmentOverride,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(environmentOverride))
        {
            return environmentOverride.Trim();
        }

        var normalizedId = EgOneModelCatalog.NormalizeOrDefault(modelId);
        var active = await OfflineModelStore.OpenActiveOfflineAsync(normalizedId, cancellationToken)
            .ConfigureAwait(false);
        if (active.Succeeded &&
            EgOneRuntimeLocator.TryResolveInstalledGgufInDirectory(active.Installed?.DirectoryPath, normalizedId) is { } storeFile)
        {
            return storeFile;
        }

        return EgOneRuntimeLocator.ResolveModelFile(_dataDirectory, normalizedId);
    }

    private async Task RefreshEgOneConfiguredProviderFromStoreAsync(
        PolishPreferences preferences,
        CancellationToken cancellationToken = default)
    {
        if (!EffectivePolishProvider(preferences).IsBuiltInLocal())
        {
            return;
        }

        var modelId = ConfiguredLocalModelId(preferences);
        if (!string.IsNullOrWhiteSpace(ModelFileOverrideFor(modelId)))
        {
            return;
        }

        var active = await Task.Run(
            () => OfflineModelStore.OpenActiveOfflineAsync(modelId, cancellationToken),
            cancellationToken).ConfigureAwait(true);
        if (Leaving ||
            !active.Succeeded ||
            EgOneRuntimeLocator.TryResolveInstalledGgufInDirectory(active.Installed?.DirectoryPath, modelId) is not { } storeFile)
        {
            return;
        }

        // A server already given this file, or waiting on a lookup that finds it, needs no rebuild; one
        // that has asked for nothing yet will find it when it starts.
        var inUse = _egOneModelResolution is { } resolution
            ? await resolution.PeekAsync(cancellationToken).ConfigureAwait(true)
            : null;
        if (Leaving || inUse is null || string.Equals(storeFile, inUse, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // A meeting may be using this server. The next refresh picks the file up.
        if (_meetingCoordinator?.HasPendingWork == true)
        {
            return;
        }

        if (IsSpeechEngineBusy)
        {
            _polishReconfigurePending = true;
            return;
        }

        var attempt = _sessionCoordinator?.TryHold(SessionHolder.SpeechEngineSwitch)
            ?? new SessionHoldAttempt(NoScope.Instance);
        if (attempt.Hold is not { } hold)
        {
            if (attempt.Refusal != SessionHoldRefusal.Closed)
            {
                _polishReconfigurePending = true;
            }

            return;
        }

        using (hold)
        {
            await _engineReconfiguration.WaitAsync(cancellationToken).ConfigureAwait(true);
            try
            {
                // Holding the session, so no take is running: only closing, or a choice changed during the
                // lookup above, can make this rebuild wrong.
                var current = _settings.Preferences.Polish;
                if (Leaving ||
                    !EffectivePolishProvider(current).IsBuiltInLocal() ||
                    !string.Equals(ConfiguredLocalModelId(current), modelId, StringComparison.Ordinal))
                {
                    return;
                }

                await TeardownPolishAsync().ConfigureAwait(true);
                if (Leaving)
                {
                    return;
                }

                ConfigurePolish(_settings.Preferences.Polish);
                RefreshRecordTranslateEligibility();
                RequestPolishWarmup();
            }
            finally
            {
                _engineReconfiguration.Release();
            }
        }
    }

    /// <summary>The model the app would run for this choice: S1-mini, or else the remembered EG-1 size.</summary>
    private static string ConfiguredLocalModelId(PolishPreferences preferences)
    {
        if (EffectivePolishProvider(preferences) == PolishProvider.S1Mini)
        {
            return EgOneModelCatalog.S1MiniId;
        }

        var requested = EnginePolishPresentation.IsKnownEgOneModelId(preferences.EgOneModelId)
            ? preferences.EgOneModelId
            : preferences.ModelId;
        return EnginePolishPresentation.NormalizeEgOneModelId(requested);
    }

    // The developer's model file stands in for EG-1 only: S1-mini is asked in another format (#841).
    private static string? ModelFileOverrideFor(string modelId) =>
        string.Equals(modelId, EgOneModelCatalog.S1MiniId, StringComparison.Ordinal)
            ? null
            : Environment.GetEnvironmentVariable("ENVIOUSWISPR_EG1_MODEL_PATH");

    private static PolishProvider EffectivePolishProvider(PolishPreferences preferences)
    {
        var provider = preferences.Provider;
        var environmentProvider = Environment.GetEnvironmentVariable(
            "ENVIOUSWISPR_POLISH_PROVIDER");
        if (Enum.TryParse<PolishProvider>(environmentProvider, ignoreCase: true, out var parsedProvider))
        {
            return parsedProvider;
        }

        return provider;
    }

    /// <summary>The Ollama address and model a choice names, the environment's overrides included.</summary>
    private static (string? Endpoint, string Model) ConfiguredOllama(PolishPreferences preferences)
    {
        var endpoint = Environment.GetEnvironmentVariable("ENVIOUSWISPR_OLLAMA_ENDPOINT");
        var model = Environment.GetEnvironmentVariable("ENVIOUSWISPR_OLLAMA_MODEL");
        return (
            string.IsNullOrWhiteSpace(endpoint) ? preferences.OllamaEndpoint : endpoint,
            string.IsNullOrWhiteSpace(model) ? preferences.ModelId ?? string.Empty : model);
    }

    /// <summary>Where a choice can send the words off this PC, read as <see cref="ConfigurePolish"/> reads it.</summary>
    private static string? PolishDestinationOf(PolishPreferences preferences)
    {
        var provider = EffectivePolishProvider(preferences);
        var ollama = provider == PolishProvider.Ollama ? ConfiguredOllama(preferences) : default;
        return PolishDestination.Of(
            provider,
            provider == PolishProvider.Ollama ? ollama.Model : ProviderConfiguredCloudModelId(preferences, provider),
            preferences.OpenAiAuthMode,
            ollama.Endpoint);
    }

    private void ConfigurePolish(PolishPreferences preferences)
    {
        _cloudPolishConsent = null;
        _polishStillChosen = null;
        _localPolishNotice = null;
        _ollamaActiveModel = null;
        _polishUsesLocalRuntime = false;
        _polishResource = RuntimeResourceKind.Cpu;
        _egOneModelResolution = null;

        var provider = EffectivePolishProvider(preferences);
        var destination = PolishDestinationOf(preferences);
        Func<bool> stillChosen = () => PolishDestinationOf(_settings.Preferences.Polish) == destination;
        if (destination is not null)
        {
            _polishStillChosen = stillChosen;
        }

        if (provider is PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini)
        {
            var configuredModel = ProviderConfiguredCloudModelId(preferences, provider);
            var fasterPolish = preferences.EffectiveFasterPolishFor(provider) &&
                FastPolishCatalog.IsFastModel(provider, configuredModel);
            _polishProvider = provider switch
            {
                PolishProvider.OpenAI => new OpenAiPolishProvider(
                    _credentialStore,
                    new CloudPolishOptions(
                        PolishProvider.OpenAI,
                        configuredModel,
                        FasterPolish: fasterPolish,
                        OpenAiAuthMode: preferences.OpenAiAuthMode,
                        StillChosen: stillChosen),
                    EnsureChatGptSessionStore()),
                PolishProvider.Anthropic => new AnthropicPolishProvider(
                    _credentialStore,
                    new CloudPolishOptions(
                        PolishProvider.Anthropic,
                        configuredModel,
                        FasterPolish: fasterPolish,
                        StillChosen: stillChosen)),
                PolishProvider.Gemini => new GeminiPolishProvider(
                    _credentialStore,
                    new CloudPolishOptions(PolishProvider.Gemini, configuredModel, StillChosen: stillChosen)),
                _ => null,
            };
            _cloudPolishConsent = CloudPolishConsent.For(provider, preferences.OpenAiAuthMode);
            return;
        }

        if (provider == PolishProvider.Ollama)
        {
            var (endpoint, model) = ConfiguredOllama(preferences);
            var isHostedModel = EnviousWispr.Core.Polish.OllamaModelCatalog.LooksLikeHostedCloudModel(model);
            _ollamaActiveModel = string.IsNullOrWhiteSpace(model) ? null : model;
            _polishProvider = new OllamaPolishProvider(new OllamaPolishOptions(endpoint, model, StillChosen: _polishStillChosen));
            _polishUsesLocalRuntime = !isHostedModel;
            _cloudPolishConsent = isHostedModel ? CloudPolishConsent.ForOllamaHosted(model) : null;
            _localPolishNotice = OllamaEndpointPolicy.TryNormalize(endpoint, out var normalized)
                ? isHostedModel
                    ? Loc.Format("Ollama polish uses {0} with hosted model {1} on Ollama's servers.", normalized, model.Trim())
                    : Loc.Format("Ollama polish uses {0}. Local models stay on this PC; hosted models run on Ollama's servers.", normalized)
                : Loc.T("Ollama polish is disabled until its endpoint is a loopback HTTP or HTTPS address.");
            return;
        }

        if (!provider.IsBuiltInLocal())
        {
            _polishProvider = null;
            return;
        }

        var serverExecutable = EgOneRuntimeLocator.ResolveServerExecutable(
            AppContext.BaseDirectory,
            _dataDirectory,
            _installOrigin.IsReleased(),
            Environment.GetEnvironmentVariable("ENVIOUSWISPR_EG1_SERVER_EXE"));

        var modelId = ConfiguredLocalModelId(preferences);
        var contextTokens = EgOneModelCatalog.DefaultContextTokens(modelId);
        var modelOverride = ModelFileOverrideFor(modelId);
        var modelFile = EgOneRuntimeLocator.ResolveModelFile(_dataDirectory, modelId, modelOverride);

        // THE INSTALLED MODEL IS FOUND WHEN THE SERVER STARTS, not guessed here: a delivered model lives
        // in the store's versions folder, and finding it verifies the file, which startup does not wait for.
        var resolution = new ModelFileResolution(
            token => ResolveEgOneConfiguredModelFileAsync(modelId, modelOverride, token),
            _polishLifetime.Token);
        _egOneModelResolution = resolution;

        int? gpuLayers = null;
        var allowCpuFallback = false;
        var hardwareProfile = EnviousWispr.Services.Diagnostics.HardwareProfileSummary.GetCurrent();
        if (int.TryParse(
                Environment.GetEnvironmentVariable("ENVIOUSWISPR_EG1_GPU_LAYERS"),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsedGpuLayers))
        {
            gpuLayers = parsedGpuLayers;
            if (parsedGpuLayers > 0)
            {
                _polishResource = RuntimeResourceKind.Accelerator;
            }
        }
        else if (!string.IsNullOrWhiteSpace(serverExecutable))
        {
            var runtimeDirectory = Path.GetDirectoryName(serverExecutable) ?? string.Empty;
            var hasCudaBackend = File.Exists(Path.Combine(runtimeDirectory, "ggml-cuda.dll")) &&
                                 hardwareProfile.HasNvidiaGpu;
            var hasVulkanBackend = File.Exists(Path.Combine(runtimeDirectory, "ggml-vulkan.dll")) &&
                                   hardwareProfile.HasVulkanGpu;
            if (hasCudaBackend || hasVulkanBackend)
            {
                gpuLayers = 99;
                allowCpuFallback = true;
                _polishResource = RuntimeResourceKind.Accelerator;
            }
        }

        var (defaultThreads, defaultBatchThreads) =
            EnviousWispr.Services.Diagnostics.HardwareProfileSummary.ChooseCpuThreadCounts();
        int? threads = defaultThreads;
        int? batchThreads = defaultBatchThreads;
        if (int.TryParse(
                Environment.GetEnvironmentVariable("ENVIOUSWISPR_EG1_THREADS"),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsedThreads) &&
            parsedThreads > 0)
        {
            threads = parsedThreads;
            batchThreads = Math.Max(parsedThreads, defaultBatchThreads);
        }

        var sleepIdleSeconds = EgOneIdleSleepPolicy.SleepIdleSeconds(preferences.UnloadPolicy);
        if (int.TryParse(
                Environment.GetEnvironmentVariable("ENVIOUSWISPR_EG1_SLEEP_IDLE_SECONDS"),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsedSleepSeconds))
        {
            sleepIdleSeconds = parsedSleepSeconds > 0 ? parsedSleepSeconds : null;
        }

        var egOneProvider = new EgOnePolishProvider(new EgOnePolishOptions(
            new EgOneServerOptions(
                serverExecutable,
                modelFile,
                ContextTokens: contextTokens,
                GpuLayers: gpuLayers,
                Threads: threads,
                AllowCpuFallback: allowCpuFallback,
                BatchThreads: batchThreads,
                SleepIdleSeconds: sleepIdleSeconds,
                ResolveModelFile: resolution.GetAsync,
                ThinkingOffTemplate: string.Equals(modelId, EgOneModelCatalog.S1MiniId, StringComparison.Ordinal)),
            modelId));
        egOneProvider.StartFailed += OnPolishStartFailed;
        egOneProvider.ServerActivityChanged += OnEgOneServerActivityChanged;
        _polishProvider = egOneProvider;
        _polishUsesLocalRuntime = true;
        NotifyWindowEgOneActivityChanged();
    }

    private Dictionary<string, EgOneServerActivity> QueryEgOneServerActivities()
    {
        if (_polishProvider is not EgOnePolishProvider egOne)
        {
            return new Dictionary<string, EgOneServerActivity>(StringComparer.Ordinal);
        }

        return new Dictionary<string, EgOneServerActivity>(StringComparer.Ordinal)
        {
            [EgOneModelCatalog.NormalizeOrDefault(egOne.ModelId)] = egOne.ServerActivity,
        };
    }

    private void OnEgOneServerActivityChanged(object? sender, EventArgs args) =>
        NotifyWindowEgOneActivityChanged();

    private async Task<EgOneTestLiveOutcome> TestLiveEgOneModelAsync(string modelId)
    {
        if (Leaving || IsSpeechEngineBusy)
        {
            return new EgOneTestLiveOutcome(EgOneTestLiveStatus.Unreachable);
        }

        var normalizedId = EgOneModelCatalog.NormalizeOrDefault(modelId);
        if (_polishProvider is not EgOnePolishProvider existing ||
            !string.Equals(EgOneModelCatalog.NormalizeOrDefault(existing.ModelId), normalizedId, StringComparison.Ordinal))
        {
            await TryReconfigurePolishUnderHoldAsync().ConfigureAwait(true);
        }

        if (Leaving || IsSpeechEngineBusy || _polishProvider is not EgOnePolishProvider provider ||
            !string.Equals(EgOneModelCatalog.NormalizeOrDefault(provider.ModelId), normalizedId, StringComparison.Ordinal))
        {
            return new EgOneTestLiveOutcome(EgOneTestLiveStatus.Unreachable);
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                _polishLifetime.Token,
                _resourceArbiter.CurrentBackgroundToken);
            var acquired = await _resourceArbiter.AcquireAsync(
                EffectivePolishResource(provider),
                RuntimeWorkloadKind.LocalPolishBackground,
                TimeSpan.Zero,
                linked.Token).ConfigureAwait(true);
            if (!acquired.Succeeded || acquired.Lease is null)
            {
                return new EgOneTestLiveOutcome(EgOneTestLiveStatus.Unreachable);
            }

            await using (acquired.Lease.ConfigureAwait(false))
            {
                if (Leaving || IsSpeechEngineBusy)
                {
                    return new EgOneTestLiveOutcome(EgOneTestLiveStatus.Unreachable);
                }

                NotifyWindowEgOneActivityChanged();
                provider.ForgetFailedStarts();
                var health = await provider.ProbeHealthAsync(linked.Token).ConfigureAwait(false);
                var status = health.Health switch
                {
                    EgOneHealth.Green => EgOneTestLiveStatus.Ready,
                    EgOneHealth.Yellow => EgOneTestLiveStatus.Slow,
                    _ => EgOneTestLiveStatus.Unreachable,
                };
                return new EgOneTestLiveOutcome(status, health.Reason);
            }
        }
        catch (OperationCanceledException)
        {
            return new EgOneTestLiveOutcome(EgOneTestLiveStatus.Unreachable);
        }
        catch (ObjectDisposedException)
        {
            return new EgOneTestLiveOutcome(EgOneTestLiveStatus.Unreachable);
        }
        finally
        {
            NotifyWindowEgOneActivityChanged();
        }
    }

    private CloudKeyLaunchChecker? _cloudKeyLaunchChecker;
    private CloudKeyLaunchOutcome? _latestCloudKeyLaunchOutcome;

    private static string ProviderConfiguredCloudModelId(
        PolishPreferences preferences,
        PolishProvider provider) =>
        provider is PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini
            ? CloudPolishOptions.ModelIdLooksLikeProvider(preferences.ModelId, provider)
                ? preferences.ModelId!
                : CloudPolishOptions.DefaultModel(provider, preferences.OpenAiAuthMode)
            : string.Empty;

    private CloudKeyLaunchChecker EnsureCloudKeyLaunchChecker() =>
        _cloudKeyLaunchChecker ??= new CloudKeyLaunchChecker(
            ProbeCloudKeyHealthAsync,
            ApplyCloudKeyLaunchOutcomeFromChecker);

    private async Task<CloudKeyHealthResult> ProbeCloudKeyHealthAsync(
        PolishProvider provider,
        string? configuredModelId,
        CancellationToken cancellationToken)
    {
        using var catalog = new CloudPolishModelCatalog(_credentialStore, _chatGptSessionStore);
        return await catalog.CheckSavedKeyHealthAsync(
                provider,
                configuredModelId,
                _settings.Preferences.Polish.OpenAiAuthMode,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private void StartCloudKeyLaunchCheck(AppSettings settings)
    {
        if (Leaving)
        {
            return;
        }

        var polish = settings.Preferences.Polish;
        var provider = EffectivePolishProvider(polish);
        var modelId = ProviderConfiguredCloudModelId(polish, provider);
        _ = EnsureCloudKeyLaunchChecker().TryStartAsync(
            settings.HasCompletedOnboarding,
            provider,
            polish.OpenAiAuthMode,
            modelId,
            _startupCancellation.Token);
    }

    private void TriggerCloudKeyLaunchRetryOnActivated()
    {
        if (Leaving || _cloudKeyLaunchChecker is not { HasPendingRetry: true } checker)
        {
            return;
        }

        var polish = _settings.Preferences.Polish;
        var provider = EffectivePolishProvider(polish);
        if (provider == PolishProvider.OpenAI && polish.OpenAiAuthMode == OpenAiAuthMode.ChatGptPlan)
        {
            return;
        }

        var modelId = ProviderConfiguredCloudModelId(polish, provider);
        _ = checker.TryRetryOnActivationAsync(provider, modelId, _startupCancellation.Token);
    }

    private void InvalidateCloudKeyLaunchCheck(PolishProvider provider)
    {
        _cloudKeyLaunchChecker?.Invalidate(provider);
        if (_latestCloudKeyLaunchOutcome?.Provider == provider)
        {
            _latestCloudKeyLaunchOutcome = null;
        }
    }

    private void ApplyCloudKeyLaunchOutcomeFromChecker(CloudKeyLaunchOutcome outcome)
    {
        PostToLiveWindow(window =>
        {
            if (_cloudKeyLaunchChecker is { } checker &&
                !checker.IsCurrent(outcome.Provider, outcome.Revision))
            {
                return;
            }

            if (EffectivePolishProvider(_settings.Preferences.Polish) != outcome.Provider)
            {
                return;
            }

            _latestCloudKeyLaunchOutcome = outcome;
            window.ApplyCloudKeyLaunchOutcome(outcome);
        });
    }

    // Posted to the window's thread, where the reading of the card that follows starts too.
    private void NotifyWindowEgOneActivityChanged() => PostToLiveWindow(window =>
    {
        window.NotifyEgOneActivityChanged();
        CheckGraphicsMemoryAfterPolishChange();
    });

    private async Task<bool> RunOllamaWarmupAsync(
        OllamaPolishProvider provider,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ProbeOllamaRuntimeAsync(provider, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<bool> ProbeOllamaRuntimeAsync(
        OllamaPolishProvider provider,
        CancellationToken cancellationToken)
    {
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.PolishRuntimeStarted,
            Provider: DiagnosticProviderIds.FromProviderId(provider.ProviderId)));
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var health = await provider.ProbeHealthAsync(cancellationToken).ConfigureAwait(false);
        var modelProbe = health.Health == OllamaHealth.Ready
            ? await provider.ProbeModelAsync(cancellationToken).ConfigureAwait(false)
            : null;
        timer.Stop();
        if (modelProbe?.Model is { } probedModel)
        {
            _polishUsesLocalRuntime = !probedModel.IsRemote;
            _cloudPolishConsent = probedModel.IsRemote
                ? CloudPolishConsent.ForOllamaHosted(probedModel.Id)
                : null;
            PostToLiveWindow(_ => RefreshRecordTranslateEligibility());
        }
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            health.Health == OllamaHealth.Ready
                ? AppEventCode.PolishRuntimeReady
                : AppEventCode.PolishRuntimeDegraded,
            health.Health == OllamaHealth.Ready
                ? AppFailureCategory.None
                : AppFailureCategory.LocalPolish,
            timer.ElapsedMilliseconds,
            DiagnosticProviderIds.FromProviderId(provider.ProviderId),
            health.Error?.Code));
        PostToLiveWindow(window =>
        {
            window.SetCloudPolishNotice(_cloudPolishConsent?.Notice);
            if (health.Health != OllamaHealth.Ready)
            {
                window.SetSessionStatus(OllamaHealthStatus(health.Health).BehindWhatIsOnThePill());
            }
        });
        if (health.Health != OllamaHealth.Ready || _cloudPolishConsent is not null)
        {
            return true;
        }

        if (IsPolishWarmupBlocked)
        {
            return false;
        }

        CancellationTokenSource? linked = null;
        RuntimeResourceAcquireResult acquired;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _resourceArbiter.CurrentBackgroundToken);
            acquired = await _resourceArbiter.AcquireAsync(
                RuntimeResourceKind.Cpu,
                RuntimeWorkloadKind.LocalPolishBackground,
                TimeSpan.Zero,
                linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            linked?.Dispose();
            return false;
        }
        catch (ObjectDisposedException)
        {
            linked?.Dispose();
            return false;
        }

        using (linked)
        {
            if (!acquired.Succeeded || acquired.Lease is null)
            {
                return false;
            }

            await using (acquired.Lease.ConfigureAwait(false))
            {
                if (IsPolishWarmupBlocked)
                {
                    return false;
                }

                try
                {
                    // A take interrupts this by returning an outcome, not by throwing.
                    return await provider.WarmUpAsync(linked.Token).ConfigureAwait(false) !=
                        OllamaWarmupOutcome.Cancelled;
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    return false;
                }
            }
        }
    }

    private async Task<bool> WarmPolishRuntimeAsync(
        EgOnePolishProvider provider,
        CancellationToken cancellationToken)
    {
        CancellationTokenSource? linked = null;
        RuntimeResourceAcquireResult acquired;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _resourceArbiter.CurrentBackgroundToken);
            acquired = await _resourceArbiter.AcquireAsync(
                EffectivePolishResource(provider),
                RuntimeWorkloadKind.LocalPolishBackground,
                TimeSpan.Zero,
                linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            linked?.Dispose();
            return false;
        }
        catch (ObjectDisposedException)
        {
            linked?.Dispose();
            return false;
        }

        using (linked)
        {
            if (!acquired.Succeeded || acquired.Lease is null)
            {
                return false;
            }

            await using (acquired.Lease.ConfigureAwait(false))
            {
                if (IsPolishWarmupBlocked)
                {
                    return false;
                }

                _logger.Write(new AppLogEntry(
                    DateTimeOffset.UtcNow,
                    AppEventCode.PolishRuntimeStarted,
                    Provider: DiagnosticProviderIds.FromProviderId(provider.ProviderId)));
                var timer = System.Diagnostics.Stopwatch.StartNew();
                EgOneHealthResult health;
                try
                {
                    NotifyWindowEgOneActivityChanged();
                    health = await provider.ProbeHealthAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    return false;
                }
                finally
                {
                    NotifyWindowEgOneActivityChanged();
                }

                timer.Stop();
                _logger.Write(new AppLogEntry(
                    DateTimeOffset.UtcNow,
                    health.Health == EgOneHealth.Green
                        ? AppEventCode.PolishRuntimeReady
                        : AppEventCode.PolishRuntimeDegraded,
                    health.Health == EgOneHealth.Green
                        ? AppFailureCategory.None
                        : AppFailureCategory.LocalPolish,
                    timer.ElapsedMilliseconds,
                    DiagnosticProviderIds.FromProviderId(provider.ProviderId)));

                // Said once a run, by the warm-up only: a take that fails says so on its own pill.
                if (health is { Health: EgOneHealth.Red, Reason: "start_failed" } && !_polishStartNoticeShown)
                {
                    _polishStartNoticeShown = true;
                    PostToLiveWindow(window => window.SetSessionStatus(
                        DictationStatus.Advisory(Loc.T("Local AI polish could not start"), StatusActions.OpenPolish)));
                }

                return true;
            }
        }
    }

    /// <summary>The polish provider in force, and how it is hosted, or null when there is none.</summary>
    private PolishSetup? CurrentPolishSetup()
    {
        // NOTHING FOR A CHOICE THAT HAS MOVED (#652): until the new one is built, the old provider is
        // still here, and a take, a file or "Polish again" asking now must not use it.
        if (_polishProvider is not { } provider || _polishStillChosen?.Invoke() == false)
        {
            return null;
        }

        var modelId = provider switch
        {
            EgOnePolishProvider egOne => egOne.ModelId,
            OllamaPolishProvider => _ollamaActiveModel,
            CloudPolishProviderBase cloud => cloud.ModelId,
            _ => null,
        };
        return new PolishSetup(
            provider,
            _polishUsesLocalRuntime,
            EffectivePolishResource(provider),
            modelId,
            _settings.Preferences.Polish.S1Control);
    }

    internal void MaybeShowPolishSetupCard(DeliveryReport delivered, MainWindow window)
    {
        if (_polishSetupCardShownThisLaunch ||
            delivered.Landing != DeliveryLanding.Landed ||
            CurrentPolishSetup() is not null ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_OVERLAY_STATE")))
        {
            return;
        }

        var provider = EffectivePolishProvider(_settings.Preferences.Polish);
        if (provider == PolishProvider.None)
        {
            return;
        }

        var (title, button) = provider switch
        {
            PolishProvider.Ollama => (Loc.T("Choose a model for Ollama."), Loc.T("Open AI polish settings")),
            PolishProvider.EgOne or PolishProvider.S1Mini => (Loc.T("Local AI polish needs setup."), Loc.T("Set up AI polish")),
            PolishProvider.OpenAI when _settings.Preferences.Polish.OpenAiAuthMode == OpenAiAuthMode.ChatGptPlan =>
                (Loc.T("Sign in with ChatGPT to use AI polish."), Loc.T("Set up AI polish")),
            _ => (Loc.T("Finish AI polish setup."), Loc.T("Set up AI polish")),
        };
        if (window.TryShowPolishSetupCard(title, button))
        {
            _polishSetupCardShownThisLaunch = true;
        }
    }

    internal bool TryConsumeRemoteDesktopDiscoveryForDelivery(DeliveryReport delivered, MainWindow window)
    {
        if (!delivered.IsRemoteDesktopCopyOnly ||
            _remoteDesktopDiscoveryShownThisLaunch ||
            _settings.RemoteDesktopDiscoveryDismissed ||
            _settings.Preferences.CopyInsteadOfPaste ||
            _settings.Preferences.RemoteDesktopPasteMode != RemoteDesktopPasteMode.Off ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_OVERLAY_STATE")))
        {
            return false;
        }

        if (!window.ShowRemoteDesktopDiscoveryForDelivery(delivered))
        {
            return false;
        }

        _remoteDesktopDiscoveryShownThisLaunch = true;
        return true;
    }

    private void OnOverlayStatusChanged(DictationStatus? status)
    {
        try
        {
            _trayIcon?.SetOverlayCardMenu(OverlayCardMenu.Make(status));
        }
        catch (ObjectDisposedException)
        {
        }

        NotifyOverlayStatusChangedForCallPrompt(status);

        // A card Windows would not leave out of captures is shown anyway; the number says why. No card text.
        if (_window?.TakeOverlayCaptureRefusal() is { } refusal)
        {
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.OverlayCaptureExclusionRefused,
                SystemError: refusal));
        }
    }

    private async void OnDismissRemoteDesktopDiscoveryPermanently()
    {
        _remoteDesktopDiscoveryShownThisLaunch = true;
        _settings = _settings with { RemoteDesktopDiscoveryDismissed = true };
        if (Leaving || _presentation is not { } presentation ||
            !presentation.TryEnter(out var lease))
        {
            return;
        }

        try
        {
            using (lease)
            {
                var result = await presentation.Settings
                    .SaveAsync(current => current with { RemoteDesktopDiscoveryDismissed = true })
                    .ConfigureAwait(true);
                if (result.Saved && !Leaving)
                {
                    _settings = presentation.Settings.Current;
                }
                else if (result.Refusal is SettingsSaveRefusal.StorageUnavailable)
                {
                    PostToLiveWindow(window => window.ExplainNotSaved());
                }
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
        }
    }

    private RuntimeResourceKind EffectivePolishResource(IPolishProvider provider) =>
        provider is EgOnePolishProvider { UsesAccelerator: { } usesAccelerator }
            ? (usesAccelerator ? RuntimeResourceKind.Accelerator : RuntimeResourceKind.Cpu)
            : _polishResource;

    private static DictationStatus OllamaHealthStatus(OllamaHealth health) => health switch
    {
        // EVERY UNHEALTHY OLLAMA ROW IS A SETUP PROBLEM THE USER CAN FIX, so it is an advisory
        // rather than an error or, as it was, nothing at all. A user whose polish provider is
        // switched off currently gets a silently plainer result and no pill saying why.
        OllamaHealth.EndpointInvalid =>
            DictationStatus.Advisory(Loc.T("Ollama endpoint must point to this PC"), StatusActions.OpenPolish),
        OllamaHealth.ServerUnavailable =>
            DictationStatus.Advisory(
                Loc.T("Ollama is offline. Cleaned text will still be preserved"), StatusActions.OpenPolish),
        OllamaHealth.ServerUnhealthy =>
            DictationStatus.Advisory(Loc.T("Ollama did not return a usable health response"), StatusActions.OpenPolish),
        OllamaHealth.NoLocalModels =>
            DictationStatus.Advisory(
                Loc.T("Ollama is running, but no local model is installed"), StatusActions.OpenPolish),
        _ => DictationStatus.Quiet(Loc.T("Ollama is ready")),
    };
}
