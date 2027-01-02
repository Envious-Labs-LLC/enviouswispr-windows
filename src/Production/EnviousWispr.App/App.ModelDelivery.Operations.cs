using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.ASR;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;

namespace EnviousWispr.App;

public partial class App
{
    private void OnModelDownloadRequested()
    {
        // ONE AT A TIME, READ OFF THE TASK ITSELF: a delivery still running refuses a second request;
        // one that has ended - including one that refused synchronously because a dictation was in
        // flight - does not, so "finish the current dictation, then download" can be followed.
        if (Leaving)
        {
            return;
        }

        if (_modelDelivery is { IsCompleted: false } existing)
        {
            // A graphics card check gives way to a click, as the silent upgrade does. A download the person
            // asked for does not, even with a check running beside it (#652).
            if (!_isSilentParakeetUpgrade && (_modelDownload is not null || !TryStopGraphicsCheck()))
            {
                return;
            }

            _modelDownload?.Cancel();
            _modelDelivery = RunAfterExistingDeliveryAsync(existing, DeliverModelsAsync);
            return;
        }

        // ONE TRACKED TASK, from the request to the replaced engines: the exit policy cancels its
        // download and the lifetime joins the whole of it under Quiesce, so a delivery is never
        // tearing engines down or building them beside the exit's own disposals.
        _modelDelivery = DeliverModelsAsync();
    }

    private async Task DeliverModelsAsync()
    {
        if (IsSpeechEngineBusy)
        {
            _window?.SetModelDelivery(new(
                Loc.T("Finish the current dictation, then download."),
                CanDownload: true,
                Stage: SpeechModelDelivery.Failed));
            return;
        }

        var wanted = _missingModelIds.Where(id => BundledModelManifests.TryRead(id) is not null).ToArray();
        if (wanted.Length == 0)
        {
            await PresentModelDeliveryAsync().ConfigureAwait(true);
            return;
        }

        using var download = new CancellationTokenSource();
        _modelDownload = download;
        _activeDeliveryMirrorsSelectedEngine = true;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.ModelDeliveryStarted));
        _window?.SetModelDelivery(new(
            Loc.Format("Downloading {0}…", DescribeModels(wanted)),
            Percent: 0,
            CanCancel: true,
            Stage: SpeechModelDelivery.Downloading));
        try
        {
            var provisioner = CreateBundledProvisioner();
            foreach (var modelId in wanted)
            {
                _activeDownloadModelId = modelId;
                RefreshEgMOtherDownloadInFlight();
                _speechEngineDeliveries[modelId] = new(
                    SpeechModelDelivery.Downloading,
                    Percent: 0,
                    Detail: Loc.Format("Downloading {0}…", ModelDisplayName(modelId)));
                await RefreshSpeechEngineInventoryAsync().ConfigureAwait(true);
                var result = await ProvisionWithUsageAsync(provisioner, modelId, download.Token).ConfigureAwait(true);
                if (!result.Succeeded)
                {
                    _logger.Write(new AppLogEntry(
                        DateTimeOffset.UtcNow,
                        AppEventCode.ModelDeliveryFailed,
                        AppFailureCategory.ModelDelivery,
                        clock.ElapsedMilliseconds));
                    _modelDownload = null;
                    _activeDownloadModelId = null;
                    _activeDeliveryMirrorsSelectedEngine = false;
                    var failureStage = result.Failure == ModelDeliveryFailure.Cancelled
                        ? SpeechModelDelivery.Cancelled
                        : SpeechModelDelivery.Failed;
                    var failureSentence = FailureSentence(result);
                    _speechEngineDeliveries[modelId] = new(failureStage, Detail: failureSentence);
                    await RefreshSpeechEngineInventoryAsync().ConfigureAwait(true);
                    _window?.SetModelDelivery(new(
                        failureSentence,
                        CanDownload: true,
                        Stage: failureStage));
                    return;
                }

                _speechEngineDeliveries.Remove(modelId);
            }

            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.ModelDeliveryCompleted,
                ElapsedMilliseconds: clock.ElapsedMilliseconds));
        }
        finally
        {
            _modelDownload = null;
            _activeDownloadModelId = null;
            _activeDeliveryMirrorsSelectedEngine = false;
            RefreshEgMOtherDownloadInFlight();
        }

        // THE DOWNLOADED MODEL TAKES THE LAUNCH PATH. Tearing the engines down and re-running the
        // same configuration the app runs at startup means there is exactly one way a model becomes
        // "ready", and a download cannot drift from it. NOT UNDER AN EXIT: the engines are the
        // lifetime's to dispose once leaving has begun, and none are built after it.
        if (Leaving)
        {
            return;
        }

        _window?.SetModelDelivery(new(Loc.T("Download verified. Starting local transcription…"), Stage: SpeechModelDelivery.Activating));
        _transcriptionReconfigurePending = true;
        await PresentModelDeliveryAsync().ConfigureAwait(true);
    }

    private async Task<bool> TryReconfigureTranscriptionUnderHoldAsync()
    {
        var attempt = _sessionCoordinator?.TryHold(SessionHolder.SpeechEngineSwitch)
            ?? new SessionHoldAttempt(NoScope.Instance);
        if (attempt.Hold is not { } hold)
        {
            if (attempt.Refusal != SessionHoldRefusal.Closed)
            {
                _transcriptionReconfigurePending = true;
            }

            return false;
        }

        using (hold)
        {
            await ReconfigureTranscriptionAsync().ConfigureAwait(true);
            return true;
        }
    }

    // A download Setup left running is Setup's to stop: the speech and EG-1 cards offer Cancel for it too.
    private void OnModelDownloadCancelRequested()
    {
        if (_modelDownload is null && _activeOnboardingCoordinator?.Snapshot.Speech.CanCancel == true)
        {
            OnOnboardingDualDownloadCancelRequested();
            return;
        }

        _modelDownload?.Cancel();
    }

    private ModelProvisioner CreateBundledProvisioner()
    {
        var verifier = new ModelManifestVerifier(new Dictionary<string, string>());
        return new ModelProvisioner(CreateModelStore(), id => BundledModelManifests.Load(id, verifier));
    }

    // A press that cannot start is said on the page it came from. A closing app says nothing.
    private void ScheduleModelDelivery(Func<Task> start, Action<string> refused)
    {
        if (Leaving)
        {
            return;
        }

        var existing = _modelDelivery;
        if (existing is { IsCompleted: false })
        {
            if (!_isSilentParakeetUpgrade && (_modelDownload is not null || !TryStopGraphicsCheck()))
            {
                refused(EnginePolishPresentation.ModelDeliveryBusyNotice);
                return;
            }

            _modelDownload?.Cancel();
            _modelDelivery = RunAfterExistingDeliveryAsync(existing, () => RunScheduledDeliveryAsync(start));
            return;
        }

        _modelDelivery = RunScheduledDeliveryAsync(start);
    }

    private async Task RunAfterExistingDeliveryAsync(Task existing, Func<Task> next)
    {
        try
        {
            await existing.ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }

        if (!Leaving)
        {
            await next().ConfigureAwait(true);
        }
    }

    private async Task RunSilentParakeetUpgradeAsync()
    {
        try
        {
            if (IsSpeechEngineBusy || Leaving)
            {
                _silentParakeetUpgradePending = true;
                _silentParakeetUpgradeAttemptedThisSession = false;
                return;
            }

            var resolution = await ResolveParakeetModelAsync().ConfigureAwait(true);
            if (Leaving || !resolution.ShouldTriggerSilentUpgrade || BundledModelManifests.TryRead(ParakeetModelIds.Final) is null)
            {
                return;
            }

            using var download = new CancellationTokenSource();
            _modelDownload = download;
            _activeDownloadModelId = ParakeetModelIds.Final;
            _isSilentParakeetUpgrade = true;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.ModelDeliveryStarted));
            try
            {
                var result = await ProvisionWithUsageAsync(
                    CreateBundledProvisioner(), ParakeetModelIds.Final, download.Token).ConfigureAwait(true);
                if (!result.Succeeded)
                {
                    _logger.Write(new AppLogEntry(
                        DateTimeOffset.UtcNow, AppEventCode.ModelDeliveryFailed, AppFailureCategory.ModelDelivery, clock.ElapsedMilliseconds));
                    return;
                }

                _logger.Write(new AppLogEntry(
                    DateTimeOffset.UtcNow, AppEventCode.ModelDeliveryCompleted, ElapsedMilliseconds: clock.ElapsedMilliseconds));
            }
            finally
            {
                _modelDownload = null;
                _activeDownloadModelId = null;
                _isSilentParakeetUpgrade = false;
            }

            if (Leaving)
            {
                return;
            }

            var needsFinal = IsConfiguredTranscriptionUsingLegacyV3() ||
                _settings.Preferences.Dictation.FinalEngine == FinalAsrEngine.Parakeet;
            var needsPreview = !needsFinal && _settings.Preferences.LivePreviewEnabled && _previewEngine is not null;
            _retireLegacyParakeetPending = true;
            if (needsFinal)
            {
                if (IsSpeechEngineBusy || !await TryReconfigureTranscriptionUnderHoldAsync().ConfigureAwait(true))
                {
                    _transcriptionReconfigurePending = true;
                    return;
                }
            }
            else if (needsPreview)
            {
                var outcome = IsSpeechEngineBusy
                    ? PreviewReconfigureOutcome.Busy
                    : await ReconfigureLivePreviewOnlyAsync().ConfigureAwait(true);
                if (Leaving || outcome == PreviewReconfigureOutcome.Closed)
                {
                    return;
                }

                if (outcome == PreviewReconfigureOutcome.Busy)
                {
                    _livePreviewReconfigurePending = true;
                    return;
                }
            }

            if (Leaving)
            {
                return;
            }

            if (!IsSpeechEngineBusy && !IsConfiguredTranscriptionUsingLegacyV3())
            {
                _retireLegacyParakeetPending = false;
                await ParakeetModelLocator.RetireLegacyV3AfterUltraInstalledAsync(
                    OfflineModelStore, ModelStoreRoot, () => Task.CompletedTask, DevelopmentModelDirectory(ParakeetModelIds.LegacyV3)).ConfigureAwait(true);
            }

            if (!Leaving)
            {
                await PresentModelDeliveryAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            if (!Leaving && !IsSpeechEngineBusy &&
                (_livePreviewReconfigurePending || _transcriptionReconfigurePending || _polishReconfigurePending || _retireLegacyParakeetPending))
            {
                PostToLiveWindow(_ => TrySchedulePendingModelRefresh());
            }
        }
    }

    private void OnSpeechEngineDownloadRequested(FinalAsrEngine engine) =>
        ScheduleModelDelivery(() => DeliverSpeechEngineModelAsync(engine), busy => _window?.ShowSpeechEngineNotice(busy));

    private async Task DeliverSpeechEngineModelAsync(FinalAsrEngine engine)
    {
        var modelId = SpeechEngineModelId(engine);
        if (IsSpeechEngineBusy)
        {
            var busyMessage = Loc.T("Finish the current dictation or file transcription, then download.");
            _speechEngineDeliveries[modelId] = new(SpeechModelDelivery.Failed, Detail: busyMessage);
            await RefreshSpeechEngineInventoryAsync().ConfigureAwait(true);
            if (_settings.Preferences.Dictation.FinalEngine == engine)
            {
                _window?.SetModelDelivery(new(
                    busyMessage,
                    CanDownload: true,
                    Stage: SpeechModelDelivery.Failed));
            }

            return;
        }

        if (engine == FinalAsrEngine.Parakeet)
        {
            var resolution = await ResolveParakeetModelAsync().ConfigureAwait(true);
            // Live words need the small pack, which a folder with only the full one does not have.
            if (resolution is { IsUltra: true, DirectoryPath: { } ultra } && new LocalParakeetModelProbe().Probe(ultra).Int8Complete)
            {
                _speechEngineDeliveries.Remove(modelId);
                await PresentModelDeliveryAsync().ConfigureAwait(true);
                return;
            }
        }
        else
        {
            var existingDirectory = await ResolveModelDirectoryAsync(modelId).ConfigureAwait(true);
            if (existingDirectory is not null && ModelIsComplete(modelId, existingDirectory))
            {
                _speechEngineDeliveries.Remove(modelId);
                await PresentModelDeliveryAsync().ConfigureAwait(true);
                return;
            }
        }

        if (BundledModelManifests.TryRead(modelId) is null)
        {
            _speechEngineDeliveries[modelId] = new(
                SpeechModelDelivery.CannotDownload,
                Detail: Loc.T("This build cannot download this speech model. Reinstall EnviousWispr."));
            await RefreshSpeechEngineInventoryAsync().ConfigureAwait(true);
            return;
        }

        using var download = new CancellationTokenSource();
        _modelDownload = download;
        _activeDownloadModelId = modelId;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.ModelDeliveryStarted));
        _speechEngineDeliveries[modelId] = new(
            SpeechModelDelivery.Downloading,
            Percent: 0,
            Detail: Loc.Format("Downloading {0}…", ModelDisplayName(modelId)));
        await RefreshSpeechEngineInventoryAsync().ConfigureAwait(true);
        if (_settings.Preferences.Dictation.FinalEngine == engine)
        {
            _window?.SetModelDelivery(new(
                Loc.Format("Downloading {0}…", ModelDisplayName(modelId)),
                Percent: 0,
                CanCancel: true,
                Stage: SpeechModelDelivery.Downloading));
        }

        try
        {
            var result = await ProvisionWithUsageAsync(CreateBundledProvisioner(), modelId, download.Token).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                _logger.Write(new AppLogEntry(
                    DateTimeOffset.UtcNow,
                    AppEventCode.ModelDeliveryFailed,
                    AppFailureCategory.ModelDelivery,
                    clock.ElapsedMilliseconds));
                _modelDownload = null;
                _activeDownloadModelId = null;
                var failureStage = result.Failure == ModelDeliveryFailure.Cancelled
                    ? SpeechModelDelivery.Cancelled
                    : SpeechModelDelivery.Failed;
                var failureSentence = FailureSentence(result);
                _speechEngineDeliveries[modelId] = new(failureStage, Detail: failureSentence);
                await RefreshSpeechEngineInventoryAsync().ConfigureAwait(true);
                if (_settings.Preferences.Dictation.FinalEngine == engine)
                {
                    _window?.SetModelDelivery(new(
                        failureSentence,
                        CanDownload: true,
                        Stage: failureStage));
                }

                return;
            }

            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.ModelDeliveryCompleted,
                ElapsedMilliseconds: clock.ElapsedMilliseconds));
        }
        finally
        {
            _modelDownload = null;
            _activeDownloadModelId = null;
        }

        if (Leaving)
        {
            return;
        }

        _speechEngineDeliveries[modelId] = new(
            SpeechModelDelivery.Activating,
            Detail: Loc.T("Download verified. Starting local transcription…"));
        await RefreshSpeechEngineInventoryAsync().ConfigureAwait(true);
        if (_settings.Preferences.Dictation.FinalEngine == engine)
        {
            _window?.SetModelDelivery(new(
                Loc.T("Download verified. Starting local transcription…"),
                Stage: SpeechModelDelivery.Activating));
        }

        // The same road as a settings change: it warms up first, and keeps the running model if the
        // one downloaded is not the one wanted and that one is still missing.
        _speechEngineDeliveries.Remove(modelId);
        if (engine == RequestedFinalEngine() || _configuredTranscription is null)
        {
            _transcriptionReconfigurePending = true;
        }

        await PresentModelDeliveryAsync().ConfigureAwait(true);
    }

    private void OnSpeechEngineRemoveRequested(FinalAsrEngine engine)
    {
        if (IsSpeechEngineBusy)
        {
            _window?.ShowSpeechEngineNotice(EnginePolishPresentation.RemovalBlockedBusyNotice);
            return;
        }

        ScheduleModelDelivery(() => RemoveSpeechEngineModelAsync(engine), busy => _window?.ShowSpeechEngineNotice(busy));
    }

    private async Task RemoveSpeechEngineModelAsync(FinalAsrEngine engine)
    {
        if (IsSpeechEngineBusy)
        {
            _window?.ShowSpeechEngineNotice(EnginePolishPresentation.RemovalBlockedBusyNotice);
            return;
        }

        var attempt = _sessionCoordinator?.TryHold(SessionHolder.SpeechEngineSwitch)
            ?? new SessionHoldAttempt(NoScope.Instance);
        if (attempt.Hold is not { } hold)
        {
            _window?.ShowSpeechEngineNotice(EnginePolishPresentation.RemovalBlockedBusyNotice);
            return;
        }

        var modelId = SpeechEngineModelId(engine);
        _speechEngineDeliveries.Remove(modelId);
        // Removing the chosen model pauses dictation, as the confirmation says; no other stands in.
        if (engine == _settings.Preferences.Dictation.FinalEngine)
        {
            _removedSpeechChoice = engine;
        }

        using (hold)
        {
            ModelPackageRemovalOutcome removalOutcome;
            var keepFinal = false;
            await _engineReconfiguration.WaitAsync().ConfigureAwait(true);
            try
            {
                if (Leaving)
                {
                    return;
                }

                keepFinal = _transcriptionEngine is not null &&
                    _configuredTranscription is { Engine: var running } &&
                    running != engine;
                removalOutcome = await ModelPackageCleaner.RemoveAsync(
                    OfflineModelStore,
                    modelId,
                    Path.Combine(ModelStoreRoot, modelId),
                    async () =>
                    {
                        if (engine == FinalAsrEngine.Parakeet) { ForgetMeetingLiveWordsModel(parakeet: true); }
                        if (!keepFinal)
                        {
                            await TeardownTranscriptionAsync().ConfigureAwait(true);
                        }
                        else if (_livePreviewOptions?.Engine == engine && _previewEngine is { } preview)
                        {
                            _previewEngine = null;
                            _livePreviewOptions = null;
                            _livePreviewReconfigurePending = true;
                            await preview.DisposeAsync().ConfigureAwait(true);
                        }
                    }).ConfigureAwait(true);
                if (!Leaving && engine == FinalAsrEngine.Parakeet)
                {
                    var legacyOutcome = await ParakeetModelLocator.RemoveLegacyV3FromStoreOrDataAsync(
                        OfflineModelStore,
                        ModelStoreRoot,
                        () => Task.CompletedTask,
                        DevelopmentModelDirectory(ParakeetModelIds.LegacyV3)).ConfigureAwait(true);
                    if (!legacyOutcome.Succeeded && removalOutcome.Succeeded)
                    {
                        removalOutcome = legacyOutcome;
                    }
                }
            }
            finally
            {
                _engineReconfiguration.Release();
            }

            if (!removalOutcome.Succeeded)
            {
                _window?.ShowSpeechEngineNotice(
                    Loc.T("Could not remove all files for this speech model because another process is using them. Try again in a moment."));
            }

            if (Leaving)
            {
                return;
            }

            if (!keepFinal)
            {
                await ReconfigureTranscriptionAsync().ConfigureAwait(true);
            }
        }

        if (Leaving)
        {
            return;
        }

        await PresentModelDeliveryAsync().ConfigureAwait(true);
    }

    private void OnEgOneModelDownloadRequested(string modelId) =>
        ScheduleModelDelivery(() => DeliverEgOneModelAsync(modelId), busy => _window?.ShowEgOneNotice(busy));

    private async Task DeliverEgOneModelAsync(string modelId)
    {
        var normalizedId = EgOneModelCatalog.NormalizeOrDefault(modelId);
        if (IsSpeechEngineBusy)
        {
            _egOneDeliveries[normalizedId] = new(
                SpeechModelDelivery.Failed,
                Detail: EnginePolishPresentation.EgOneDownloadBlockedBusyNotice);
            _window?.ShowEgOneNotice(EnginePolishPresentation.EgOneDownloadBlockedBusyNotice);
            await RefreshEgOneInventoryAsync().ConfigureAwait(true);
            return;
        }

        var existingState = await ProbeEgOneModelAsync(normalizedId).ConfigureAwait(true);
        if (existingState.IsInstalled)
        {
            _egOneDeliveries.Remove(normalizedId);
            await RefreshEgOneInventoryAsync().ConfigureAwait(true);
            return;
        }

        if (BundledModelManifests.TryRead(normalizedId) is null)
        {
            var unavailable = EnginePolishPresentation.DescribeEgOneUnavailableNotice(normalizedId);
            _egOneDeliveries[normalizedId] = new(
                SpeechModelDelivery.CannotDownload,
                Detail: unavailable);
            _window?.ShowEgOneNotice(unavailable);
            await RefreshEgOneInventoryAsync().ConfigureAwait(true);
            return;
        }

        using var download = new CancellationTokenSource();
        _modelDownload = download;
        _activeDownloadModelId = normalizedId;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var tierTitle = EnginePolishPresentation.LocalModelTitle(normalizedId);
        _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.ModelDeliveryStarted));
        _egOneDeliveries[normalizedId] = new(
            SpeechModelDelivery.Downloading,
            Percent: 0,
            Detail: Loc.Format("Downloading {0}…", tierTitle));
        await RefreshEgOneInventoryAsync().ConfigureAwait(true);

        try
        {
            var result = await ProvisionWithUsageAsync(CreateBundledProvisioner(), normalizedId, download.Token).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                _logger.Write(new AppLogEntry(
                    DateTimeOffset.UtcNow,
                    AppEventCode.ModelDeliveryFailed,
                    AppFailureCategory.ModelDelivery,
                    clock.ElapsedMilliseconds));
                _modelDownload = null;
                _activeDownloadModelId = null;
                var failureStage = result.Failure == ModelDeliveryFailure.Cancelled
                    ? SpeechModelDelivery.Cancelled
                    : SpeechModelDelivery.Failed;
                var failureSentence = FailureSentence(result);
                _egOneDeliveries[normalizedId] = new(failureStage, Detail: failureSentence);
                _window?.ShowEgOneNotice(failureSentence);
                await RefreshEgOneInventoryAsync().ConfigureAwait(true);
                return;
            }

            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.ModelDeliveryCompleted,
                ElapsedMilliseconds: clock.ElapsedMilliseconds));
        }
        finally
        {
            _modelDownload = null;
            _activeDownloadModelId = null;
        }

        if (Leaving)
        {
            return;
        }

        _egOneDeliveries[normalizedId] = new(
            SpeechModelDelivery.Activating,
            Detail: normalizedId == EgOneModelCatalog.S1MiniId
                ? Loc.T("Download verified. Activating S1-mini…")
                : Loc.T("Download verified. Activating EG-1…"));
        await RefreshEgOneInventoryAsync().ConfigureAwait(true);

        var attempt = _sessionCoordinator?.TryHold(SessionHolder.SpeechEngineSwitch)
            ?? new SessionHoldAttempt(NoScope.Instance);
        if (attempt.Hold is not { } hold)
        {
            if (attempt.Refusal != SessionHoldRefusal.Closed)
            {
                _polishReconfigurePending = true;
                _egOneDeliveries.Remove(normalizedId);
                await RefreshEgOneInventoryAsync().ConfigureAwait(true);
            }

            return;
        }

        using (hold)
        {
            _egOneDeliveries.Remove(normalizedId);
            await ReconfigurePolishRuntimeAsync().ConfigureAwait(true);
        }

        if (Leaving)
        {
            return;
        }

        await RefreshEgOneInventoryAsync().ConfigureAwait(true);
    }

    private void OnEgOneModelRemoveRequested(string modelId)
    {
        if (IsSpeechEngineBusy)
        {
            _window?.ShowEgOneNotice(EnginePolishPresentation.EgOneRemovalBlockedBusyNotice);
            return;
        }

        ScheduleModelDelivery(() => RemoveEgOneModelAsync(modelId), busy => _window?.ShowEgOneNotice(busy));
    }

    private async Task RemoveEgOneModelAsync(string modelId)
    {
        if (IsSpeechEngineBusy)
        {
            _window?.ShowEgOneNotice(EnginePolishPresentation.EgOneRemovalBlockedBusyNotice);
            return;
        }

        var attempt = _sessionCoordinator?.TryHold(SessionHolder.SpeechEngineSwitch)
            ?? new SessionHoldAttempt(NoScope.Instance);
        if (attempt.Hold is not { } hold)
        {
            _window?.ShowEgOneNotice(EnginePolishPresentation.EgOneRemovalBlockedBusyNotice);
            return;
        }

        var normalizedId = EgOneModelCatalog.NormalizeOrDefault(modelId);
        _egOneDeliveries.Remove(normalizedId);

        using (hold)
        {
            ModelPackageRemovalOutcome removalOutcome;
            await _engineReconfiguration.WaitAsync().ConfigureAwait(true);
            try
            {
                if (Leaving)
                {
                    return;
                }

                // Stop llama-server.exe via AbortPolishRuntime before removing ModelStore versions + legacy directory.
                removalOutcome = await ModelPackageCleaner.RemoveAsync(
                    OfflineModelStore,
                    normalizedId,
                    Path.Combine(ModelStoreRoot, normalizedId),
                    TeardownPolishAsync).ConfigureAwait(true);
            }
            finally
            {
                _engineReconfiguration.Release();
            }

            if (!removalOutcome.Succeeded)
            {
                _window?.ShowEgOneNotice(
                    normalizedId == EgOneModelCatalog.S1MiniId
                        ? Loc.T("Could not remove all files for S1-mini because another process is using them. Try again in a moment.")
                        : Loc.T("Could not remove all files for this EG-1 model because another process is using them. Try again in a moment."));
            }

            if (Leaving)
            {
                return;
            }

            await ReconfigurePolishRuntimeAsync().ConfigureAwait(true);
        }

        if (Leaving)
        {
            return;
        }

        await RefreshEgOneInventoryAsync().ConfigureAwait(true);
    }

    private void OnPreviewModelDownloadRequested() =>
        ScheduleModelDelivery(
            DeliverPreviewModelAsync,
            busy => _window?.ShowLivePreviewNotice(busy));

    private async Task DeliverPreviewModelAsync()
    {
        if (IsSpeechEngineBusy)
        {
            // Nothing was downloaded or failed, so the card keeps what it says.
            _window?.ShowLivePreviewNotice(Loc.T("Finish the current dictation, then download."));
            return;
        }

        var previewModelId = RequiredPreviewModelId(LivePreviewEngineChoice.Whisper);
        if (BundledModelManifests.TryRead(previewModelId) is null)
        {
            _window?.SetLivePreviewWhisperDelivery(new(
                Loc.T("This build cannot download the model it needs. Reinstall EnviousWispr."),
                Stage: SpeechModelDelivery.CannotDownload));
            return;
        }

        using var download = new CancellationTokenSource();
        _activeDownloadModelId = previewModelId;
        _modelDownload = download;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.ModelDeliveryStarted));
        _window?.SetLivePreviewWhisperDelivery(new(
            Loc.Format("Downloading {0}…", ModelDisplayName(previewModelId)),
            Percent: 0,
            CanCancel: true,
            Stage: SpeechModelDelivery.Downloading));
        try
        {
            var result = await ProvisionWithUsageAsync(CreateBundledProvisioner(), previewModelId, download.Token).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.ModelDeliveryFailed, AppFailureCategory.ModelDelivery, clock.ElapsedMilliseconds));
                _modelDownload = null;
                _window?.SetLivePreviewWhisperDelivery(new(FailureSentence(result), CanDownload: true,
                    Stage: result.Failure == ModelDeliveryFailure.Cancelled ? SpeechModelDelivery.Cancelled : SpeechModelDelivery.Failed));
                return;
            }

            _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.ModelDeliveryCompleted, ElapsedMilliseconds: clock.ElapsedMilliseconds));
        }
        finally
        {
            _modelDownload = null;
            _activeDownloadModelId = null;
        }

        if (Leaving)
        {
            return;
        }

        _window?.SetLivePreviewWhisperDelivery(new(Loc.T("Download verified. Starting Live Preview…"), Stage: SpeechModelDelivery.Activating));
        await TryReconfigureTranscriptionUnderHoldAsync().ConfigureAwait(true);
        if (Leaving)
        {
            return;
        }

        await PresentModelDeliveryAsync().ConfigureAwait(true);
    }

    // Not the preview line: it says nothing under a model that is installed.
    private void OnPreviewModelRemoveRequested() =>
        ScheduleModelDelivery(RemovePreviewModelAsync, busy => _window?.ShowLivePreviewNotice(busy));

    private async Task RemovePreviewModelAsync()
    {
        if (IsSpeechEngineBusy)
        {
            return;
        }

        var attempt = _sessionCoordinator?.TryHold(SessionHolder.SpeechEngineSwitch)
            ?? new SessionHoldAttempt(NoScope.Instance);
        if (attempt.Hold is not { } hold)
        {
            return;
        }

        using (hold)
        {
            await ModelPackageCleaner.RemoveAsync(
                OfflineModelStore,
                WhisperModelIds.Preview,
                Path.Combine(ModelStoreRoot, WhisperModelIds.Preview),
                async () =>
                {
                    ForgetMeetingLiveWordsModel(parakeet: false);
                    if (_previewEngine is not null)
                    {
                        await _previewEngine.DisposeAsync().ConfigureAwait(true);
                        _previewEngine = null;
                    }
                }).ConfigureAwait(true);

            if (Leaving)
            {
                return;
            }

            // Only the preview lost its files: rebuild the preview alone.
            _livePreviewReconfigurePending = _configuredTranscription is not null;
        }

        await PresentModelDeliveryAsync().ConfigureAwait(true);
    }

    private void ReportModelDeliveryProgress(ModelDeliveryEvent deliveryEvent, bool lineLost)
    {
        if (deliveryEvent.TotalBytes is not > 0 || deliveryEvent.CompletedBytes is null)
        {
            return;
        }

        var percent = Math.Clamp(100.0 * deliveryEvent.CompletedBytes.Value / deliveryEvent.TotalBytes.Value, 0, 100);
        var checking = ModelDownloadWords.IsChecking(deliveryEvent.CompletedBytes.Value, deliveryEvent.TotalBytes.Value);
        var completedMb = Megabytes(deliveryEvent.CompletedBytes.Value);
        var totalMb = Megabytes(deliveryEvent.TotalBytes.Value);
        PostToLiveWindow(window =>
        {
            // A LATE REPORT MUST NOT REDRAW A FINISHED DOWNLOAD, as the graphics runtime's already knows: reports
            // are queued to the window, and one that runs after a cancel or a failure would put the progress bar
            // back over the outcome - and tell the first-run checklist a stopped download is still running.
            if (_modelDownload is not null && !_isSilentParakeetUpgrade)
            {
                var presentation = new ModelDeliveryPresentation(
                    checking
                        ? ModelDownloadWords.Checking
                        : lineLost
                            ? ModelDownloadWords.ConnectionLost
                            : Loc.Format("Downloading… {0} of {1} MB, verified as it arrives.", completedMb, totalMb),
                    Percent: percent,
                    CanCancel: true,
                    Stage: SpeechModelDelivery.Downloading);
                if (!EgMModelCatalog.IsModelId(_activeDownloadModelId)) { window.SetEgMOtherDownloadInFlight(true); }
                if (string.Equals(_activeDownloadModelId, WhisperModelIds.Preview, StringComparison.Ordinal))
                {
                    window.SetLivePreviewWhisperDelivery(presentation);
                }
                else if (EgOneModelCatalog.IsKnown(_activeDownloadModelId))
                {
                    var egOneId = EgOneModelCatalog.NormalizeOrDefault(_activeDownloadModelId);
                    _egOneDeliveries[egOneId] = new(SpeechModelDelivery.Downloading, percent, presentation.Text);
                    window.SetEgOneDelivery(egOneId, presentation);
                }
                else if (EgMModelCatalog.IsModelId(_activeDownloadModelId))
                {
                    _egMDelivery = new(SpeechModelDelivery.Downloading, percent, presentation.Text);
                    window.SetEgMDelivery(presentation);
                }
                else
                {
                    var activeModelId = SpeechEngineModelId(_settings.Preferences.Dictation.FinalEngine);
                    if (_activeDeliveryMirrorsSelectedEngine || string.Equals(_activeDownloadModelId, activeModelId, StringComparison.Ordinal))
                    {
                        window.SetModelDelivery(presentation);
                    }

                    if (SpeechModels.All.FirstOrDefault(model => model.ModelId == _activeDownloadModelId) is { } downloading)
                    {
                        _speechEngineDeliveries[downloading.ModelId] = new(SpeechModelDelivery.Downloading, percent, presentation.Text);
                        window.SetSpeechEngineDelivery(downloading.Engine, presentation);
                    }
                }
            }
        });
    }
}
