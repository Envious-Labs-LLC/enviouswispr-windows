using System.Globalization;
using EnviousWispr.ASR;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Onboarding;

namespace EnviousWispr.App;

public partial class App
{
    private SetupRulesRefreshService? _setupRulesRefreshService;

    private void InitializeSetupRules()
    {
        try
        {
            _setupRulesRefreshService = new SetupRulesRefreshService(_dataDirectory);
            _ = _setupRulesRefreshService.LoadTrustedLocalSnapshot();
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // Fail open silently to embedded/built-in rules.
        }
    }

    private void StartSetupRulesRefresh()
    {
        if (Leaving || _startupCancellation.IsCancellationRequested)
        {
            return;
        }

        var service = _setupRulesRefreshService ??= new SetupRulesRefreshService(_dataDirectory);
        var cancellationToken = _startupCancellation.Token;
        _ = Task.Run(() => RefreshSetupRulesInBackgroundAsync(service, cancellationToken), cancellationToken);
    }

    private async Task RefreshSetupRulesInBackgroundAsync(
        SetupRulesRefreshService service,
        CancellationToken cancellationToken)
    {
        try
        {
            if (Leaving || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            _ = await service.RefreshIfDueAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || Leaving)
        {
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // Background setup-rules refresh must never throw or slow startup.
        }
    }

    private void OnOnboardingDualDownloadRequested(string speechModelId, string? polishModelId, bool parallelDownloads)
    {
        if (Leaving)
        {
            return;
        }

        var request = (speechModelId, polishModelId, parallelDownloads);
        if (_onboardingDelivery is { IsCompleted: false })
        {
            // Against what runs next: asking again for the running models must also replace a queued choice (#652).
            if (Nullable.Equals(_pendingOnboardingDownloadRequest ?? _lastOnboardingDownloadRequest, request))
            {
                return;
            }

            _pendingOnboardingDownloadRequest = request;
            _onboardingDownloadCancellation?.Cancel();
            return;
        }

        _pendingOnboardingDownloadRequest = null;
        _lastOnboardingDownloadRequest = request;
        _onboardingDelivery = DeliverOnboardingDualModelsAsync(speechModelId, polishModelId, parallelDownloads);
    }

    private void OnOnboardingDualDownloadCancelRequested()
    {
        _pendingOnboardingDownloadRequest = null;
        _onboardingDownloadCancellation?.Cancel();
    }

    private void OnOnboardingDualDownloadSkipPolishRequested()
    {
        if (_pendingOnboardingDownloadRequest is { } pending)
        {
            _pendingOnboardingDownloadRequest = pending with { PolishModelId = null };
        }

        if (_lastOnboardingDownloadRequest is { } req)
        {
            _lastOnboardingDownloadRequest = req with { PolishModelId = null };
        }

        _activeOnboardingCoordinator?.SkipPolish();
    }

    private void OnEgOneModelDownloadCancelRequested(string modelId)
    {
        if (_activeOnboardingCoordinator?.Snapshot.Polish is { CanCancel: true } polish &&
            EgOneModelCatalog.NormalizeOrDefault(polish.ModelId) == EgOneModelCatalog.NormalizeOrDefault(modelId))
        {
            // Stops EG-1 only; the speech model keeps loading.
            OnOnboardingDualDownloadSkipPolishRequested();
            _ = RefreshEgOneInventoryAsync();
            return;
        }

        _modelDownload?.Cancel();
    }

    private void OnOnboardingDualDownloadRetryRequested()
    {
        if (Leaving || _lastOnboardingDownloadRequest is not { } req)
        {
            return;
        }

        if (_onboardingDelivery is { IsCompleted: false })
        {
            // The other model is still loading: start the run again, which picks up the failed one.
            _pendingOnboardingDownloadRequest = req;
            _onboardingDownloadCancellation?.Cancel();
            return;
        }

        _onboardingDelivery = DeliverOnboardingDualModelsAsync(req.SpeechModelId, req.PolishModelId, req.ParallelDownloads);
    }

    private async Task DeliverOnboardingDualModelsAsync(
        string speechModelId,
        string? polishModelId,
        bool parallelDownloads)
    {
        if (IsSpeechEngineBusy || Leaving)
        {
            return;
        }

        try
        {
            var speechEngine = SpeechModels.All.FirstOrDefault(model => model.ModelId == speechModelId)?.Engine
                ?? FinalAsrEngine.Parakeet;
            var speechState = await ProbeSpeechEngineModelAsync(speechEngine).ConfigureAwait(true);
            var normalizedPolishId = string.IsNullOrWhiteSpace(polishModelId)
                ? null
                : EgOneModelCatalog.NormalizeOrDefault(polishModelId);
            var polishState = normalizedPolishId is null
                ? null
                : await ProbeEgOneModelAsync(normalizedPolishId).ConfigureAwait(true);
            var speechOnDisk = speechState.IsInstalled;
            var polishOnDisk = normalizedPolishId is null || polishState?.IsInstalled == true;

            if (Leaving || _pendingOnboardingDownloadRequest is not null)
            {
                return;
            }

            // Models already present on disk never trigger a network download or spurious "Downloading models" pill;
            // activate them directly if engine configuration has not switched yet.
            if (speechOnDisk && polishOnDisk)
            {
                await ActivateOnDiskOnboardingModelsAsync(speechEngine, normalizedPolishId).ConfigureAwait(true);
                return;
            }

            if (speechOnDisk && !IsExpectedSpeechConfigured(speechEngine))
            {
                await ActivateOnDiskOnboardingModelsAsync(speechEngine, normalizedPolishId: null).ConfigureAwait(true);
                if (Leaving || _pendingOnboardingDownloadRequest is not null)
                {
                    return;
                }
            }

            if (normalizedPolishId is not null && polishOnDisk && !IsExpectedEgOneConfigured(normalizedPolishId))
            {
                await ActivateOnDiskOnboardingModelsAsync(speechEngine: null, normalizedPolishId).ConfigureAwait(true);
                if (Leaving || _pendingOnboardingDownloadRequest is not null)
                {
                    return;
                }
            }

            var verifier = new ModelManifestVerifier(new Dictionary<string, string>());
            var rules = WindowsSetupRules.Current;
            var speechFallbackBytes = rules.SpeechCatalog.TryGetValue(speechModelId, out var speechRule)
                ? speechRule.SizeBytes
                : 0L;
            var (speechTotalBytes, speechDiskBytes) = MeasureBundledDownloadAndDiskBytes(
                speechModelId,
                verifier,
                speechFallbackBytes);

            var polishFallbackBytes = normalizedPolishId is not null &&
                rules.PolishCatalog.TryGetValue(normalizedPolishId, out var polishRule)
                    ? polishRule.SizeBytes
                    : 0L;
            var (polishTotalBytes, polishDiskBytes) = normalizedPolishId is not null
                ? MeasureBundledDownloadAndDiskBytes(normalizedPolishId, verifier, polishFallbackBytes)
                : (0L, 0L);

            var plan = new OnboardingDownloadPlan(
                SpeechModelId: speechModelId,
                SpeechTotalBytes: speechTotalBytes,
                PolishModelId: normalizedPolishId,
                PolishTotalBytes: polishTotalBytes,
                ParallelDownloads: parallelDownloads,
                SpeechAlreadyInstalled: speechOnDisk,
                PolishAlreadyInstalled: polishOnDisk,
                SpeechDiskBytes: speechOnDisk ? 0L : speechDiskBytes,
                PolishDiskBytes: polishOnDisk ? 0L : polishDiskBytes);

            using var cancellation = new CancellationTokenSource();
            _onboardingDownloadCancellation = cancellation;

            using var coordinator = new OnboardingDownloadCoordinator(
                plan,
                provisionAsync: async (modelId, observer, ct) =>
                {
                    if (string.Equals(modelId, ParakeetTranscriptionEngine.ModelId, StringComparison.Ordinal) &&
                        _isSilentParakeetUpgrade &&
                        _modelDelivery is { IsCompleted: false } silentUpgrade)
                    {
                        _modelDownload?.Cancel();
                        try
                        {
                            await silentUpgrade.ConfigureAwait(true);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    }

                    var provisioner = new ModelProvisioner(
                        CreateModelStore(observer),
                        id => BundledModelManifests.Load(id, verifier));
                    return await ProvisionWithUsageAsync(provisioner, modelId, ct).ConfigureAwait(true);
                },
                onSpeechInstalledAsync: ct => DispatchOnUiThreadAsync(async () =>
                {
                    if (!await ApplyOnboardingSpeechChoiceAsync(speechEngine).ConfigureAwait(true) || Leaving)
                    {
                        return;
                    }

                    if (!await EnsureOnboardingActivationAsync(
                        TryReconfigureTranscriptionUnderHoldAsync,
                        () => _transcriptionReconfigurePending,
                        completion => _pendingSpeechReconfigureCompletion = completion,
                        () => IsExpectedSpeechConfigured(speechEngine),
                        $"Could not start the {speechEngine} speech engine after download.",
                        ct).ConfigureAwait(true))
                    {
                        return;
                    }

                    await PresentModelDeliveryAsync().ConfigureAwait(true);
                }, ct),
                onPolishInstalledAsync: ct => DispatchOnUiThreadAsync(async () =>
                {
                    if (Leaving || normalizedPolishId is null)
                    {
                        return;
                    }

                    var wanted = await ApplyOnboardingPolishChoiceAsync(normalizedPolishId).ConfigureAwait(true);
                    if (Leaving)
                    {
                        return;
                    }

                    // A choice made since leaves the files installed and nothing else; the page still shows them.
                    if (wanted && !await EnsureOnboardingActivationAsync(
                        TryReconfigurePolishUnderHoldAsync,
                        () => _polishReconfigurePending,
                        completion => _pendingPolishReconfigureCompletion = completion,
                        () => IsExpectedEgOneConfigured(normalizedPolishId),
                        $"Could not configure local AI polish ({normalizedPolishId}) after download.",
                        ct).ConfigureAwait(true))
                    {
                        return;
                    }

                    await RefreshEgOneInventoryAsync().ConfigureAwait(true);
                }, ct),
                onSnapshotChanged: snapshot => PostToLiveWindow(window => ApplyOnboardingDownloadSnapshot(window, snapshot)),
                diskProbePath: ModelStoreRoot,
                failureFormatter: FailureSentence,
                diskBytesNow: id => MeasureBundledDownloadAndDiskBytes(
                    id,
                    verifier,
                    id == speechModelId ? speechFallbackBytes : polishFallbackBytes).DiskBytes);

            _activeOnboardingCoordinator = coordinator;
            await coordinator.RunAsync(cancellation.Token).ConfigureAwait(true);
        }
        finally
        {
            _activeOnboardingCoordinator = null;
            _onboardingDownloadCancellation = null;
            if (_pendingOnboardingDownloadRequest is { } pending && !Leaving)
            {
                _pendingOnboardingDownloadRequest = null;
                _lastOnboardingDownloadRequest = pending;
                _onboardingDelivery = DeliverOnboardingDualModelsAsync(
                    pending.SpeechModelId,
                    pending.PolishModelId,
                    pending.ParallelDownloads);
            }
        }
    }

    private async Task ActivateOnDiskOnboardingModelsAsync(
        FinalAsrEngine? speechEngine,
        string? normalizedPolishId)
    {
        if (Leaving)
        {
            return;
        }

        if (speechEngine is { } engine && !IsExpectedSpeechConfigured(engine))
        {
            if (await ApplyOnboardingSpeechChoiceAsync(engine).ConfigureAwait(true) && !Leaving)
            {
                await TryReconfigureTranscriptionUnderHoldAsync().ConfigureAwait(true);
                if (!Leaving)
                {
                    await PresentModelDeliveryAsync().ConfigureAwait(true);
                }
            }
        }

        if (normalizedPolishId is not null && !Leaving && !IsExpectedEgOneConfigured(normalizedPolishId))
        {
            if (await ApplyOnboardingPolishChoiceAsync(normalizedPolishId).ConfigureAwait(true) && !Leaving)
            {
                await TryReconfigurePolishUnderHoldAsync().ConfigureAwait(true);
                if (!Leaving)
                {
                    await RefreshEgOneInventoryAsync().ConfigureAwait(true);
                }
            }
        }
    }

    // The speech page's "Try again" is offered again, or gone, whichever way the load ended. Ref: #755.
    private async Task SayRetryEndedAsync(Task retry)
    {
        await retry.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        PostToLiveWindow(window => window.EndSpeechRetry());
    }

    private Task DispatchOnUiThreadAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        if (Leaving || cancellationToken.IsCancellationRequested || _window is not { } window)
        {
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (!Leaving && !cancellationToken.IsCancellationRequested)
                {
                    await action().ConfigureAwait(true);
                }

                tcs.TrySetResult();
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetResult();
        }

        return tcs.Task;
    }

    private void ApplyOnboardingDownloadSnapshot(MainWindow window, OnboardingDownloadSnapshot snapshot)
    {
        window.ObserveOnboardingDownloadSnapshot(snapshot);

        var speechStage = MainWindow.ToSpeechModelDelivery(snapshot.Speech.Stage);
        var speechPresentation = new ModelDeliveryPresentation(
            snapshot.Speech.StatusDetail ?? string.Empty,
            Percent: snapshot.Speech.Stage == OnboardingDownloadStage.Downloading ? snapshot.Speech.Percent : null,
            CanDownload: snapshot.Speech.CanRetry,
            CanCancel: snapshot.Speech.CanCancel,
            Stage: speechStage);
        var speechEngine = SpeechModels.All.FirstOrDefault(model => model.ModelId == snapshot.Speech.ModelId)?.Engine
            ?? FinalAsrEngine.Parakeet;
        window.SetSpeechEngineDelivery(speechEngine, speechPresentation);
        window.SetModelDelivery(speechPresentation);

        if (snapshot.Polish is { } polish)
        {
            var polishStage = MainWindow.ToSpeechModelDelivery(polish.Stage);
            var polishPresentation = new ModelDeliveryPresentation(
                polish.StatusDetail ?? string.Empty,
                Percent: polish.Stage == OnboardingDownloadStage.Downloading ? polish.Percent : null,
                CanDownload: polish.CanRetry,
                CanCancel: polish.CanCancel,
                Stage: polishStage);
            window.SetEgOneDelivery(EgOneModelCatalog.NormalizeOrDefault(polish.ModelId), polishPresentation);
        }

        if (!IsSpeechEngineBusy && snapshot.BackgroundPillSummary is { } pillSummary)
        {
            window.SetSessionStatus(DictationStatus.Quiet(pillSummary).BehindWhatIsOnThePill());
        }
    }

    private (long TotalBytes, long DiskBytes) MeasureBundledDownloadAndDiskBytes(
        string modelId,
        ModelManifestVerifier verifier,
        long fallbackBytes)
    {
        var loaded = BundledModelManifests.Load(modelId, verifier);
        if (!loaded.Succeeded || loaded.Manifest is null)
        {
            return (fallbackBytes, fallbackBytes);
        }

        var totalBytes = loaded.Manifest.Payload.Files.Sum(file => file.SizeBytes);
        var diskBytes = OfflineModelStore.RemainingDiskBytes(loaded.Manifest);
        return (totalBytes, diskBytes);
    }

    private async Task<(bool SpeechInstalled, bool PolishInstalled)> ProbeOnboardingModelsInstalledAsync(
        FinalAsrEngine speechEngine,
        string? egOneModelId)
    {
        StartSetupRulesRefresh();
        await PresentModelDeliveryAsync().ConfigureAwait(true);
        var speechState = await ProbeSpeechEngineModelAsync(speechEngine).ConfigureAwait(true);
        var polishInstalled = true;
        if (!string.IsNullOrWhiteSpace(egOneModelId))
        {
            await RefreshEgOneInventoryAsync().ConfigureAwait(true);
            var normalized = EgOneModelCatalog.NormalizeOrDefault(egOneModelId);
            var egState = await ProbeEgOneModelAsync(normalized).ConfigureAwait(true);
            polishInstalled = egState.IsInstalled;
        }

        return (speechState.IsInstalled, polishInstalled);
    }

    private async Task<bool> ApplyOnboardingSpeechChoiceAsync(FinalAsrEngine engine)
    {
        var current = _presentation?.Settings.Current ?? _settings;
        _settings = current;
        if (current.Preferences.Dictation.FinalEngine == engine)
        {
            return !Leaving;
        }

        // AFTER SETUP A DOWNLOAD NEVER CHANGES A CHOICE (#652): setup saved it, and what was picked since wins.
        if (current.HasCompletedOnboarding)
        {
            return false;
        }

        return await TrySaveOnboardingSettingsAsync(latest => latest with
        {
            Preferences = latest.Preferences with
            {
                Dictation = latest.Preferences.Dictation with { FinalEngine = engine },
            },
        }).ConfigureAwait(true);
    }

    /// <param name="speechEngine">Null writes the AI polish choice alone and leaves the speech engine as it is.</param>
    private async Task<bool> ApplyOnboardingSelectedEnginesAsync(
        FinalAsrEngine? speechEngine,
        OnboardingPolishChoiceKind polishChoice,
        string? egOneModelId,
        string? cloudModelId)
    {
        if (Leaving)
        {
            return false;
        }

        var choices = new OnboardingChoices(
            SpeechEngine: speechEngine ?? FinalAsrEngine.Parakeet,
            PolishChoice: polishChoice,
            EgOneModelId: egOneModelId,
            CloudModelId: cloudModelId);
        var openAiKeyStored = _credentialStore.GetStatus(PolishProvider.OpenAI) == ApiKeyReadStatus.Found;
        var openAiKeyEntered = _window?.OnboardingEnteredOpenAiKey == true;
        var saved = await TrySaveOnboardingSettingsAsync(say: true, transform: latest => OnboardingFlow.WithEngineChoices(
            latest,
            // Read inside the save: a speech model that lands meanwhile is not written back over.
            choices with { SpeechEngine = speechEngine ?? latest.Preferences.Dictation.FinalEngine },
            (provider, mode) => _presentation?.Provider.SuggestedModel(provider, mode, latest.Preferences.Polish),
            openAiKeyStored,
            openAiKeyEntered)).ConfigureAwait(true);
        if (!saved || Leaving)
        {
            return false;
        }

        if (speechEngine is not null)
        {
            await TryReconfigureTranscriptionUnderHoldAsync().ConfigureAwait(true);
        }

        if (!Leaving)
        {
            await TryReconfigurePolishUnderHoldAsync().ConfigureAwait(true);
        }

        return true;
    }

    private async Task<bool> ApplyOnboardingPolishChoiceAsync(string egOneModelId)
    {
        var current = _presentation?.Settings.Current ?? _settings;
        _settings = current;
        var currentPolish = current.Preferences.Polish;
        if (currentPolish.Provider == PolishProvider.EgOne &&
            string.Equals(ConfiguredLocalModelId(currentPolish), egOneModelId, StringComparison.Ordinal))
        {
            return !Leaving;
        }

        if (current.HasCompletedOnboarding)
        {
            return false;
        }

        return await TrySaveOnboardingSettingsAsync(latest => OnboardingFlow.WithEngineChoices(
            latest,
            new OnboardingChoices(
                SpeechEngine: latest.Preferences.Dictation.FinalEngine,
                PolishChoice: OnboardingPolishChoiceKind.EgOne,
                EgOneModelId: egOneModelId,
                CloudModelId: null),
            (_, _) => null,
            openAiKeyStored: false,
            openAiKeyEntered: false)).ConfigureAwait(true);
    }

    /// <param name="say">
    /// Says a refusal on the window and returns false, where nothing above would tell the person (#783). Elsewhere
    /// it throws, and the caller turns that into its own words or the download's Retry.
    /// </param>
    private async Task<bool> TrySaveOnboardingSettingsAsync(Func<AppSettings, AppSettings> transform, bool say = false)
    {
        if (Leaving)
        {
            return false;
        }

        if (_presentation is { } presentation)
        {
            if (!presentation.TryEnter(out var lease))
            {
                return false;
            }

            SettingsSaveResult result;
            using (lease)
            {
                result = await presentation.Settings
                    .SaveAsync(transform)
                    .ConfigureAwait(true);
            }

            if (!result.Saved)
            {
                if (result.Refusal is { } refusal && refusal != SettingsSaveRefusal.Closing)
                {
                    _logger.Write(new AppLogEntry(
                        DateTimeOffset.UtcNow,
                        AppEventCode.SettingsRecovered,
                        AppFailureCategory.StorageUnavailable));
                    if (!say)
                    {
                        throw new InvalidOperationException(
                            $"Could not persist onboarding settings ({result.Refusal}).");
                    }

                    _window?.ShowSettingsRefusal(refusal);
                }

                return false;
            }

            var saved = presentation.Settings.Current;
            _settings = saved;
            _trayIcon?.SetEngineAndPolishSummary(
                saved.Preferences.Dictation.FinalEngine,
                saved.Preferences.Polish.Provider);
            _window?.SyncExternalSettingsUpdate();
            return !Leaving;
        }

        var updated = transform(_settings);
        _settings = updated;
        _trayIcon?.SetEngineAndPolishSummary(
            updated.Preferences.Dictation.FinalEngine,
            updated.Preferences.Polish.Provider);
        try
        {
            await _settingsStore.SaveAsync(updated).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.SettingsRecovered,
                AppFailureCategory.StorageUnavailable));
            throw new InvalidOperationException("Could not save onboarding settings.", ex);
        }

        return !Leaving;
    }

    private async Task<bool> TryReconfigurePolishUnderHoldAsync()
    {
        var attempt = _sessionCoordinator?.TryHold(SessionHolder.SpeechEngineSwitch)
            ?? new SessionHoldAttempt(NoScope.Instance);
        if (attempt.Hold is not { } hold)
        {
            if (attempt.Refusal != SessionHoldRefusal.Closed)
            {
                _polishReconfigurePending = true;
            }

            return false;
        }

        using (hold)
        {
            await ReconfigurePolishRuntimeAsync().ConfigureAwait(true);
            return true;
        }
    }

    private bool IsExpectedSpeechConfigured(FinalAsrEngine engine) =>
        _transcriptionEngine is not null &&
        _configuredTranscription?.Engine == engine &&
        _settings.Preferences.Dictation.FinalEngine == engine;

    private bool IsExpectedEgOneConfigured(string modelId) =>
        _polishProvider is EgOnePolishProvider egOne &&
        string.Equals(egOne.ModelId, modelId, StringComparison.Ordinal) &&
        _settings.Preferences.Polish.Provider == PolishProvider.EgOne &&
        string.Equals(ConfiguredLocalModelId(_settings.Preferences.Polish), modelId, StringComparison.Ordinal);

    private async Task<bool> EnsureOnboardingActivationAsync(
        Func<Task<bool>> tryReconfigureAsync,
        Func<bool> isPending,
        Action<TaskCompletionSource?> setCompletion,
        Func<bool> isConfigured,
        string failureMessage,
        CancellationToken cancellationToken)
    {
        var reconfigured = await tryReconfigureAsync().ConfigureAwait(true);
        if (Leaving)
        {
            return false;
        }

        if (!reconfigured)
        {
            if (!isPending())
            {
                throw new InvalidOperationException(failureMessage);
            }

            while (isPending() && !Leaving)
            {
                var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                setCompletion(wait);
                try
                {
                    TrySchedulePendingModelRefresh();
                    await wait.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
                }
                finally
                {
                    setCompletion(null);
                }
            }

            if (Leaving)
            {
                return false;
            }
        }

        if (!isConfigured())
        {
            throw new InvalidOperationException(failureMessage);
        }

        return true;
    }

    private async Task PresentMissingModelsAsync()
    {
        _missingModelIds = await MissingModelIdsAsync(_settings.Preferences).ConfigureAwait(true);
        if (_missingModelIds.Count == 0)
        {
            _window?.SetModelDelivery(new(
                Loc.T("The speech model this build pins is installed and verified."),
                Stage: SpeechModelDelivery.Installed));
        }
        else
        {
            var installable = _missingModelIds.Where(id => BundledModelManifests.TryRead(id) is not null).ToArray();
            if (installable.Length == 0)
            {
                _window?.SetModelDelivery(new(
                    Loc.T("This build cannot download the model it needs. Reinstall EnviousWispr."),
                    Stage: SpeechModelDelivery.CannotDownload));
            }
            else
            {
                var totalBytes = installable.Sum(id =>
                    BundledModelManifests.Load(id, new ModelManifestVerifier(new Dictionary<string, string>()))
                        .Manifest?.Payload.Files.Sum(file => file.SizeBytes) ?? 0);
                _window?.SetModelDelivery(new(
                    installable.Length == 1
                        ? Loc.Format(
                            "{0} is not installed on this PC. About {1} MB to download, verified file by file.",
                            SentenceStart(DescribeModels(installable)),
                            Megabytes(totalBytes))
                        : Loc.Format(
                            "{0} are not installed on this PC. About {1} MB to download, verified file by file.",
                            SentenceStart(DescribeModels(installable)),
                            Megabytes(totalBytes)),
                    CanDownload: true,
                    Stage: SpeechModelDelivery.Missing));
            }
        }
    }

    /// <summary>
    /// Hashes a model in full after it failed to load, in the background, and shows it as not
    /// installed when its files are damaged (#530).
    /// </summary>
    /// <remarks>
    /// NOTHING WAITS FOR THIS. The fallback has already had its turn and a dictation in progress keeps
    /// its words; the store hashes a folder once until one of its files changes.
    /// </remarks>
    private void RecheckModelAfterLoadFailure(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || Leaving)
        {
            return;
        }

        var store = OfflineModelStore;
        _ = RecheckAsync();

        async Task RecheckAsync()
        {
            try
            {
                if (!await Task.Run(() => store.RecheckAsync(directory)).ConfigureAwait(true) || Leaving)
                {
                    return;
                }

                await RefreshLivePreviewModelInventoryAsync().ConfigureAwait(true);
                await RefreshSpeechEngineInventoryAsync().ConfigureAwait(true);
                await RefreshEgOneInventoryAsync().ConfigureAwait(true);
                await PresentMissingModelsAsync().ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                _logger.Write(new AppLogEntry(
                    DateTimeOffset.UtcNow,
                    AppEventCode.UnhandledFailure,
                    AppFailureCategory.Unknown));
            }
        }
    }

    /// <summary>The same, asked from whichever thread met the failure.</summary>
    private void QueueModelRecheck(string? directory) =>
        _window?.DispatcherQueue.TryEnqueue(() => RecheckModelAfterLoadFailure(directory));

    private static string DescribeModels(IReadOnlyList<string> modelIds)
    {
        var names = modelIds.Select(ModelDisplayName).ToArray();
        return names.Length switch
        {
            1 => names[0],
            2 => Loc.Format("{0} and {1}", names[0], names[1]),
            _ => Loc.Format("{0} and {1}", string.Join(", ", names[..^1]), names[^1]),
        };
    }

    // LOWER CASE, BECAUSE A NAME SITS INSIDE SENTENCES. "Downloading The Whisper speech model" and "the Live
    // Preview model is not installed" both came from mixed casing here; the sentence capitalises its start.
    private static string SentenceStart(string text) =>
        text.Length == 0 ? text : char.ToUpper(text[0], CultureInfo.CurrentCulture) + text[1..];

    private static bool IsCohereModel(string modelId) =>
        modelId is CohereModelIds.Large or CohereModelIds.Small;

    private static bool ModelIsComplete(string modelId, string directory)
    {
        if (string.Equals(modelId, ParakeetTranscriptionEngine.ModelId, StringComparison.Ordinal) ||
            string.Equals(modelId, ParakeetModelIds.LegacyV3, StringComparison.Ordinal))
        {
            return ParakeetModelLocator.IsModelComplete(directory);
        }

        if (IsCohereModel(modelId))
        {
            return File.Exists(Path.Combine(directory, CohereModelIds.FileName(modelId)));
        }

        var whisper = new LocalWhisperModelProbe().Probe(directory);
        return string.Equals(modelId, WhisperModelIds.Preview, StringComparison.Ordinal)
            ? whisper.PreviewSmallComplete
            : whisper.QuantizedComplete || whisper.FullPrecisionComplete;
    }

    private static string ModelDisplayName(string modelId) => modelId switch
    {
        ParakeetTranscriptionEngine.ModelId => Loc.T("the Parakeet speech model"),
        WhisperModelIds.Final => Loc.T("the Whisper speech model"),
        CohereModelIds.Large => Loc.T("the Cohere Large speech model"),
        CohereModelIds.Small => Loc.T("the Cohere Small speech model"),
        WhisperModelIds.Preview => Loc.T("the Live Preview model"),
        EgOneModelCatalog.FullId or EgOneModelCatalog.MiniId or EgOneModelCatalog.MicroId =>
            CloudModelDisplayNames.Format(modelId, PolishProvider.EgOne),
        EgOneModelCatalog.S1MiniId => "S1-mini",
        _ => modelId,
    };

    private static string Megabytes(long bytes) =>
        ((bytes + (1024 * 1024) - 1) / (1024 * 1024)).ToString(CultureInfo.CurrentCulture);

    /// <summary>
    /// One sentence per failure, each naming what the person can do about it.
    /// </summary>
    private static string FailureSentence(ModelDeliveryResult result) => result.Failure switch
    {
        ModelDeliveryFailure.NetworkUnavailable =>
            Loc.T("Could not reach the model server. Check your connection and try again; the download resumes where it stopped."),
        ModelDeliveryFailure.SourceRejected =>
            Loc.T("The model server refused the request. Try again later."),
        ModelDeliveryFailure.ProxySignInRefused =>
            Loc.T("Your network asks for a sign-in that Windows could not give. Ask the person who runs your network."),
        ModelDeliveryFailure.FilesInUse =>
            Loc.T("Another program is using the files. Try again in a moment."),
        ModelDeliveryFailure.InsufficientDisk =>
            Loc.Format(
                "Not enough free disk space: about {0} MB needed, {1} MB free.",
                Megabytes(result.RequiredBytes),
                Megabytes(result.AvailableBytes)),
        ModelDeliveryFailure.IntegrityMismatch =>
            Loc.T("A downloaded file did not match its published checksum, so it was discarded. Try again."),
        ModelDeliveryFailure.StorageUnavailable =>
            Loc.T("The model folder could not be written. Check that this PC's app data folder is not read-only."),
        ModelDeliveryFailure.AppVersionTooOld =>
            Loc.T("This model needs a newer EnviousWispr. Check for updates first."),
        ModelDeliveryFailure.Cancelled =>
            ModelDownloadWords.Paused,
        _ => Loc.T("This build's model manifest is not valid. Reinstall EnviousWispr."),
    };

    private sealed class ModelDeliveryProgressObserver(Action<ModelDeliveryEvent, bool> report) : IModelDeliveryObserver
    {
        private DateTimeOffset _lastReport = DateTimeOffset.MinValue;
        private ModelDeliveryEvent? _lastBytes;
        private bool _lineLost;

        public void Observe(ModelDeliveryEvent deliveryEvent)
        {
            // A LOST LINE HOLDS UNTIL BYTES ARRIVE. The tries in between report a resume each, and drawn as
            // progress they would take the words away and put them back every few seconds.
            if (deliveryEvent.Code is ModelDeliveryEventCode.ConnectionLost or ModelDeliveryEventCode.ConnectionRestored)
            {
                _lineLost = deliveryEvent.Code == ModelDeliveryEventCode.ConnectionLost;
                if (_lastBytes is { } last)
                {
                    report(last, _lineLost);
                }

                return;
            }

            if (deliveryEvent is { TotalBytes: > 0, CompletedBytes: not null })
            {
                _lastBytes = deliveryEvent;
            }

            // THE STORE REPORTS EVERY 128 KB CHUNK. A window repainted that often is a window doing
            // nothing else, so progress reaches it about four times a second and on every milestone.
            // THE LAST BYTE IS NEVER THROTTLED AWAY: what follows it is the check, and only this report says so.
            var milestone = deliveryEvent.Code is not ModelDeliveryEventCode.DownloadStarted ||
                deliveryEvent.CompletedBytes >= deliveryEvent.TotalBytes;
            var now = DateTimeOffset.UtcNow;
            if (!milestone && now - _lastReport < TimeSpan.FromMilliseconds(250))
            {
                return;
            }

            _lastReport = now;
            report(deliveryEvent, _lineLost);
        }
    }
}
