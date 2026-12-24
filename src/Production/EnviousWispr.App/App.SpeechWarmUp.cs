using EnviousWispr.ASR;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Errors;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Runtime;
using Microsoft.Win32;

namespace EnviousWispr.App;

/// <summary>
/// Getting a Cohere or Whisper model ready on a graphics card before a person dictates with it. It runs outside the session hold, so
/// whatever is serving dictation keeps serving: the previous model on a switch, or the same model on
/// the processor after an app or graphics driver update. Ref: #519.
/// </summary>
public partial class App
{
    // On the check's 11 second clip: a card this quick is used without asking the processor, and one
    // slower than the limit is not used at all. In between, the two are timed against each other.
    private static readonly TimeSpan CohereCardQuickEnough = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan CohereCardLimit = TimeSpan.FromSeconds(4);

    // Whisper takes about 11 seconds for the same clip on a fast processor, so a modest card is a large
    // win: it is used under 1.5 seconds, and otherwise when it takes under 80% of the processor's time,
    // up to 20 seconds. Ref: #521.
    private static readonly TimeSpan WhisperCardQuickEnough = TimeSpan.FromSeconds(1.5);

    private static readonly TimeSpan WhisperCardLimit = TimeSpan.FromSeconds(20);

    private const double WhisperCardShareOfProcessorTime = 0.8;

    // Which Whisper model file is on this PC: an answer for one file says nothing about another.
    private WhisperModelPack _whisperPackOnDisk = WhisperModelPack.Quantized;

    private SpeechWarmUpLedger? _speechWarmUpLedger;
    private readonly SemaphoreSlim _speechWarmUpGate = new(1, 1);

    private SpeechWarmUpLedger WarmUpLedger =>
        _speechWarmUpLedger ??= new SpeechWarmUpLedger(Path.Combine(_dataDirectory, "speech-warmup.json"));

    private static bool IsCohereEngine(FinalAsrEngine engine) =>
        engine is FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall;

    /// <summary>Whether this PC would try the model on a graphics card through Vulkan, after a check.</summary>
    private static bool WantsVulkan(FinalAsrEngine engine, HardwareSnapshot hardware) => engine switch
    {
        FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall =>
            CohereRuntimeSelector.Select(hardware).Provider == RuntimeProviderKind.Vulkan,
        FinalAsrEngine.Whisper => WhisperRuntimeSelector.Select(
            hardware,
            new WhisperModelInventory(QuantizedComplete: true, FullPrecisionComplete: true))
            .Provider == RuntimeProviderKind.Vulkan,
        FinalAsrEngine.Parakeet => false,
    };

    private string WarmUpKey(FinalAsrEngine engine) => engine == FinalAsrEngine.Whisper
        ? $"{SpeechModels.For(engine).ModelId}:{_whisperPackOnDisk}"
        : SpeechModels.For(engine).ModelId;

    /// <summary>Vulkan once this PC's check chose it, the processor until then and after a failure.</summary>
    private RuntimeProviderKind CheckedCardProvider(FinalAsrEngine engine) =>
        WarmUpLedger.ProviderFor(WarmUpKey(engine), WarmUpStamp()) ?? RuntimeProviderKind.Cpu;

    /// <summary>A card that had passed let this PC down: the processor from here. No error reaches the person.</summary>
    private void RecordCardFailure(FinalAsrEngine engine)
    {
        WarmUpLedger.RecordCardFailure(WarmUpKey(engine), WarmUpStamp());
        _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.GraphicsCheckFailed));
    }

    /// <summary>
    /// A take failed on the card, so the engines are also swapped when nothing is being dictated. A card
    /// that will not start needs no swap: the processor engine is started in its place there and then.
    /// </summary>
    private void ReportCardFailure(FinalAsrEngine engine)
    {
        RecordCardFailure(engine);
        _transcriptionReconfigurePending = true;
        PostToLiveWindow(_ => TrySchedulePendingModelRefresh());
    }

    /// <summary>The same inventory meetings offer to transcribe with, so a removed model leaves both.</summary>
    private void PublishInstalledEngines(Dictionary<FinalAsrEngine, SpeechEngineModelState> states)
    {
        var before = _installedFinalEngines;
        foreach (var (engine, state) in states)
        {
            RecordInstalled(engine, state.IsInstalled);
        }

        if (!before.SetEquals(_installedFinalEngines))
        {
            _meetingUiHost?.NotifyStateChanged();
        }
    }

    /// <summary>Which of the two wait times applies: whether this PC would run the model on its graphics card.</summary>
    private bool RunsOnGraphicsHere(FinalAsrEngine engine)
    {
        if (_lastHardwareSnapshot is not { } hardware)
        {
            return false;
        }

        var cuda = hardware.Cuda.IsDriverAvailable && hardware.Cuda.DeviceCount > 0;
        return engine switch
        {
            FinalAsrEngine.Parakeet => cuda && hardware.IsOnnxRuntimeCudaDependencySetAvailable &&
                hardware.HasActiveAdapter(GraphicsVendor.Nvidia),
            FinalAsrEngine.Whisper => (cuda && hardware.IsWhisperCudaDependencySetAvailable) ||
                (WantsVulkan(engine, hardware) &&
                    WarmUpLedger.ProviderFor(WarmUpKey(engine), WarmUpStamp()) != RuntimeProviderKind.Cpu),
            FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall =>
                WantsVulkan(engine, hardware) &&
                WarmUpLedger.ProviderFor(WarmUpKey(engine), WarmUpStamp()) != RuntimeProviderKind.Cpu,
        };
    }

    /// <summary>The app version and every graphics driver version: a change in either makes a model cold again.</summary>
    private string WarmUpStamp()
    {
        var drivers = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            using var displays = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            foreach (var name in displays?.GetSubKeyNames() ?? [])
            {
                if (!name.All(char.IsAsciiDigit))
                {
                    continue;
                }

                using var adapter = displays!.OpenSubKey(name);
                if (adapter?.GetValue("DriverVersion") is string version)
                {
                    drivers.Add(version);
                }
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // Unreadable drivers leave the app version alone to say when to warm up again.
        }

        return $"{CurrentAppVersion()}|{string.Join(',', drivers)}";
    }

    private FinalAsrEngine? _removedSpeechChoice;

    private bool NeedsWarmUp(FinalAsrEngine engine, HardwareSnapshot? hardware)
    {
        if (hardware is null || !WantsVulkan(engine, hardware))
        {
            return false;
        }

        var modelId = WarmUpKey(engine);
        var stamp = WarmUpStamp();
        if (WarmUpLedger.TakeUnfinished(modelId, stamp))
        {
            _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.GraphicsCheckUnfinished));
        }

        return WarmUpLedger.ProviderFor(modelId, stamp) is null;
    }

    /// <summary>Where this PC runs a Cohere model: what the warm-up timed, or the processor until it has.</summary>
    private RuntimeProviderKind CohereProvider(FinalAsrEngine engine, CohereRuntimeSelection selection)
    {
        if (selection.Provider == RuntimeProviderKind.Cpu)
        {
            return selection.Provider;
        }

        return CheckedCardProvider(engine);
    }

    /// <summary>
    /// What has to happen before the engines are swapped, outside the session hold. True when the
    /// caller should look again: the swap was not wanted, warming up took time, or the choice moved.
    /// </summary>
    private async Task<bool> PrepareSpeechSwapAsync()
    {
        var wanted = RequestedFinalEngine();
        var keepRunning = await KeepsRunningSpeechModelAsync(wanted).ConfigureAwait(true);
        if (Leaving || wanted != RequestedFinalEngine())
        {
            return true;
        }

        if (keepRunning)
        {
            _transcriptionReconfigurePending = false;
            _pendingSpeechReconfigureCompletion?.TrySetResult();
            return true;
        }

        if (await WarmUpSpeechModelIfNeededAsync(wanted).ConfigureAwait(true))
        {
            // Nothing to move: a card that was rejected leaves the model where it already runs, and a
            // swap would only refuse dictation while it lasted.
            if (!Leaving && wanted == RequestedFinalEngine() && RunsWhereItBelongs(wanted))
            {
                _transcriptionReconfigurePending = false;
                SetStartupTranscriptionStatus(DictationStatus.EngineReady().AboutTheTranscriptionEngine());
                _pendingSpeechReconfigureCompletion?.TrySetResult();
            }

            return true;
        }

        return Leaving || wanted != RequestedFinalEngine();
    }

    private bool RunsWhereItBelongs(FinalAsrEngine wanted) =>
        _configuredTranscription?.Engine == wanted &&
        _transcriptionEngine is { } running &&
        _lastHardwareSnapshot is { } hardware &&
        running.Provider == (WantsVulkan(wanted, hardware) ? CheckedCardProvider(wanted) : RuntimeProviderKind.Cpu);

    /// <summary>The model a start would use: the saved one, unless the environment names another.</summary>
    private FinalAsrEngine RequestedFinalEngine() =>
        FinalAsrEngineChoices.TryParse(Environment.GetEnvironmentVariable("ENVIOUSWISPR_ASR_ENGINE"), out var engine)
            ? engine
            : _settings.Preferences.Dictation.FinalEngine;

    /// <summary>
    /// A model picked before it is on this PC changes nothing until its download ends: the one that is
    /// running keeps taking dictation.
    /// </summary>
    private async Task<bool> KeepsRunningSpeechModelAsync(FinalAsrEngine wanted) =>
        _transcriptionEngine is not null &&
        _configuredTranscription is { Engine: var running } &&
        running != wanted &&
        await ResolveModelDirectoryAsync(SpeechModels.For(wanted).ModelId).ConfigureAwait(true) is null;

    /// <summary>Warms the model up when it needs it. True when it did the work, so the caller looks again.</summary>
    private async Task<bool> WarmUpSpeechModelIfNeededAsync(FinalAsrEngine engine)
    {
        var token = _startupCancellation.Token;
        try
        {
            await _speechWarmUpGate.WaitAsync(token).ConfigureAwait(true);
            try
            {
                return !Leaving && await WarmUpSpeechModelAsync(engine, token).ConfigureAwait(true);
            }
            finally
            {
                _speechWarmUpGate.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<bool> WarmUpSpeechModelAsync(FinalAsrEngine engine, CancellationToken cancellationToken)
    {
        if (!NeedsWarmUp(engine, _lastHardwareSnapshot))
        {
            return false;
        }

        var hardware = _lastHardwareSnapshot!;
        var modelDirectory = await ResolveModelDirectoryAsync(SpeechModels.For(engine).ModelId).ConfigureAwait(true);
        if (modelDirectory is null)
        {
            return false;
        }

        // The model may already be taking dictation on the processor; only then is it ready meanwhile.
        var alreadyServing = _transcriptionEngine is not null && _configuredTranscription?.Engine == engine;
        if (alreadyServing)
        {
            SetStartupTranscriptionStatus(DictationStatus.ReadyWhileCheckingGraphics().AboutTheTranscriptionEngine());
        }
        else
        {
            SetStartupTranscriptionStatus(
                DictationStatus.ColdStart("Getting dictation ready...", $"{SpeechModels.For(engine).Name} is warming up")
                    .AboutTheTranscriptionEngine());
        }
        var workerExecutable = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
        var whisper = engine == FinalAsrEngine.Whisper;
        var processorThreads = whisper
            ? WhisperRuntimeSelector.Select(
                hardware, new LocalWhisperModelProbe().Probe(modelDirectory), RuntimeProviderPreference.Cpu).ThreadCount
            : CohereRuntimeSelector.Select(hardware).ProcessorFallbackThreads;
        var cardThreads = whisper ? processorThreads : CohereRuntimeSelector.Select(hardware).ThreadCount;
        RuntimeWorkerTranscriptionEngine Create(RuntimeProviderKind provider) => new(new RuntimeWorkerTranscriptionOptions(
            workerExecutable,
            modelDirectory,
            provider,
            ParakeetModelPack.Quantized,
            provider == RuntimeProviderKind.Cpu ? processorThreads : cardThreads,
            CpuFallbackThreads: processorThreads,
            Engine: engine,
            WhisperPack: _whisperPackOnDisk,
            Logger: _logger));
        var stamp = WarmUpStamp();
        var speech = KnownSpeech.Load();
        var limit = whisper ? WhisperCardLimit : CohereCardLimit;

        // Tests of the two answers a real card here cannot be made to give.
        switch (Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_GRAPHICS_CHECK"))
        {
            case "wrong-words":
                speech = speech with { Words = "these are not the words in the clip" };
                break;
            case "too-slow":
                limit = TimeSpan.FromMilliseconds(1);
                break;
        }

        var key = WarmUpKey(engine);
        SpeechWarmUpVerdict verdict;
        try
        {
            var afterInterruption = false;
            while (true)
            {
                await WaitForTheSpeechEngineToBeFreeAsync(afterInterruption, cancellationToken).ConfigureAwait(true);
                var serving = _transcriptionEngine;
                var takes = serving?.TakesStarted ?? 0;

                // A DICTATION STOPS THE CHECK, so the check never slows the words a person is waiting for,
                // and a run that shared the PC says nothing. It starts again from the top once nothing is
                // being dictated, and counts as neither unfinished nor failed. Ref: #521.
                using var check = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                WarmUpLedger.Begin(key, stamp);
                var dictated = CancelWhenADictationStartsAsync(serving, takes, check, over.Token);
                SpeechWarmUpVerdict? finished = null;
                try
                {
                    finished = await Task.Run(() => SpeechWarmUp.RunAsync(
                        speech,
                        whisper ? WhisperCardQuickEnough : CohereCardQuickEnough,
                        limit,
                        () => Create(RuntimeProviderKind.Vulkan),
                        () => Create(RuntimeProviderKind.Cpu),
                        check.Token,
                        whisper ? WhisperCardShareOfProcessorTime : 1.0), check.Token).ConfigureAwait(true);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                }
                finally
                {
                    await over.CancelAsync().ConfigureAwait(true);
                }

                var interrupted = await dictated.ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();

                // A card that was quick anyway needs no second run.
                var quickPass = finished is
                    { Card: GraphicsCheckResult.Passed, Raced: false, Provider: RuntimeProviderKind.Vulkan };
                if (finished is not null && (quickPass || !interrupted))
                {
                    verdict = finished;
                    break;
                }

                WarmUpLedger.Abandon();
                afterInterruption = true;
            }
        }
        catch
        {
            WarmUpLedger.Abandon();
            throw;
        }

        if (verdict.Card != GraphicsCheckResult.Passed)
        {
            _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, verdict.Card switch
            {
                GraphicsCheckResult.WrongWords => AppEventCode.GraphicsCheckWrongWords,
                GraphicsCheckResult.TooSlow => AppEventCode.GraphicsCheckTooSlow,
                _ => AppEventCode.GraphicsCheckFailed,
            }));
        }

        WarmUpLedger.Record(key, stamp, verdict.Provider);
        return true;
    }

    /// <summary>What a check must not run beside: a dictation, a file, or a meeting being transcribed.</summary>
    private bool IsSpeechWanted =>
        HasActiveOrStartingDictation() || IsSpeechEngineBusy || _meetingCoordinator?.HasPendingWork == true;

    /// <summary>Cancels a check when speech is wanted beside it. True when it was.</summary>
    private async Task<bool> CancelWhenADictationStartsAsync(
        RuntimeWorkerTranscriptionEngine? serving,
        long takes,
        CancellationTokenSource check,
        CancellationToken over)
    {
        bool Started() => IsSpeechWanted || (serving?.TakesStarted ?? 0) != takes;

        while (!over.IsCancellationRequested)
        {
            if (Started())
            {
                await check.CancelAsync().ConfigureAwait(true);
                return true;
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), over).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return Started();
    }

    /// <summary>
    /// Waits until nothing wants the speech engine. After a check was stopped it also waits for ten
    /// seconds without a take, so the gaps between the pieces of a file do not start it again each time.
    /// </summary>
    private async Task WaitForTheSpeechEngineToBeFreeAsync(bool afterInterruption, CancellationToken cancellationToken)
    {
        var takes = _transcriptionEngine?.TakesStarted ?? 0;
        var quiet = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var now = _transcriptionEngine?.TakesStarted ?? 0;
            if (IsSpeechWanted || now != takes)
            {
                takes = now;
                quiet.Restart();
            }
            else if (!afterInterruption || quiet.Elapsed >= TimeSpan.FromSeconds(10))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(true);
        }
    }
}
