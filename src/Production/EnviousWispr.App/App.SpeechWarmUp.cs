using EnviousWispr.Core.Localization;
using EnviousWispr.ASR;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Localization;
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
        CardCheck(engine) ?? RuntimeProviderKind.Cpu;

    /// <summary>What the check says, or null while it has said nothing. Read once per decision.</summary>
    private RuntimeProviderKind? CardCheck(FinalAsrEngine engine) =>
        WarmUpLedger.ProviderFor(WarmUpKey(engine), WarmUpStamp());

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
        // Reading the card takes the window's thread; without a window there is nothing to move.
        if (Leaving || _window is null)
        {
            RecordCardFailure(engine);
            return;
        }

        PostToLiveWindow(_ => HandleCardFailure(engine));
    }

    private async void HandleCardFailure(FinalAsrEngine engine)
    {
        try
        {
            await RecordCardFailureUnlessShortAsync(engine).ConfigureAwait(true);
            _transcriptionReconfigurePending = true;
            TrySchedulePendingModelRefresh();
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            NoteGraphicsMemoryFailure(exception);
        }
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

        return engine switch
        {
            FinalAsrEngine.Parakeet => false,
            FinalAsrEngine.Whisper or FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall =>
                WantsVulkan(engine, hardware) &&
                WarmUpLedger.ProviderFor(WarmUpKey(engine), WarmUpStamp()) == RuntimeProviderKind.Vulkan,
        } && !IsMovedForMemory(engine);
    }

    /// <summary>
    /// The app version, the speech library's file and every graphics driver version: a change in any of
    /// them makes a model cold again. A rebuild of one version can carry another library, and what the
    /// card did under the old one says nothing about it.
    /// </summary>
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

        var library = new FileInfo(Path.Combine(CohereWorkerEngine.DefaultLibraryDirectory, "transcribe.dll"));
        var libraryBuild = library.Exists ? $"{library.Length}.{library.LastWriteTimeUtc.Ticks}" : "none";
        return $"{CurrentAppVersion()}|{libraryBuild}|{string.Join(',', drivers)}";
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

        var check = await CheckGraphicsIfDueAsync(wanted).ConfigureAwait(true);
        if (check == GraphicsCheckRun.Ran)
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

        // NEVER WAITED FOR HERE. This runs inside the one delivery task, and while that is open Download,
        // Remove and Retry do nothing. A choice not yet serving goes on to the swap and starts on the
        // processor; the check comes later. Ref: #521.
        if (check is GraphicsCheckRun.NotFree or GraphicsCheckRun.GivenUp or GraphicsCheckRun.NoRoom &&
            !Leaving && wanted == RequestedFinalEngine() && RunsWhereItBelongs(wanted))
        {
            _transcriptionReconfigurePending = false;
            _pendingSpeechReconfigureCompletion?.TrySetResult();
            return true;
        }

        return Leaving || wanted != RequestedFinalEngine();
    }

    private bool RunsWhereItBelongs(FinalAsrEngine wanted) =>
        _configuredTranscription?.Engine == wanted &&
        _transcriptionEngine is { } running &&
        _lastHardwareSnapshot is { } hardware &&
        running.Provider == (WantsVulkan(wanted, hardware) && !IsMovedForMemory(wanted)
            ? CheckedCardProvider(wanted)
            : RuntimeProviderKind.Cpu);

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
        !_graphicsMemoryMoveDue &&
        _transcriptionEngine is not null &&
        _configuredTranscription is { Engine: var running } &&
        running != wanted &&
        await ResolveModelDirectoryAsync(SpeechModels.For(wanted).ModelId).ConfigureAwait(true) is null;

    private enum GraphicsCheckRun
    {
        NotDue,
        Ran,
        NotFree,
        GivenUp,

        /// <summary>The card has no room for the model, so its answer would be about memory, not the card.</summary>
        NoRoom,
    }

    /// <summary>Set only while a check is running, so a click can stop it.</summary>
    private CancellationTokenSource? _graphicsCheckStop;

    private bool _graphicsCheckAsked;

    /// <summary>What a check must not run beside: a dictation, a file, or a meeting being transcribed.</summary>
    private bool IsSpeechWanted =>
        HasActiveOrStartingDictation() || IsSpeechEngineBusy || _meetingCoordinator?.HasPendingWork == true;

    /// <summary>Stops a check for something the person asked for. True when one was running.</summary>
    private bool TryStopGraphicsCheck()
    {
        if (_graphicsCheckStop is not { IsCancellationRequested: false } running)
        {
            return false;
        }

        running.Cancel();
        return true;
    }

    /// <summary>
    /// Asks for the check again once speech is free. One waiter at a time, outside the delivery task, and
    /// it ends when the app closes.
    /// </summary>
    private async void AskForGraphicsCheckWhenFree(bool afterInterruption)
    {
        if (_graphicsCheckAsked || Leaving)
        {
            return;
        }

        _graphicsCheckAsked = true;
        try
        {
            var token = _startupCancellation.Token;
            await WaitForTheSpeechEngineToBeFreeAsync(afterInterruption, token).ConfigureAwait(true);
            while (_modelDelivery is { IsCompleted: false })
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(true);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        finally
        {
            _graphicsCheckAsked = false;
        }

        // A swap for a check that is no longer due would load the serving model again for nothing: the
        // choice may have moved, or another delivery may have checked the card meanwhile.
        if (Leaving || !NeedsWarmUp(RequestedFinalEngine(), _lastHardwareSnapshot))
        {
            return;
        }

        _transcriptionReconfigurePending = true;
        TrySchedulePendingModelRefresh();
    }

    /// <summary>
    /// Checks the card when the model needs it and speech is free. Anything else that happens is asked
    /// for again later; it counts as neither unfinished nor failed.
    /// </summary>
    private async Task<GraphicsCheckRun> CheckGraphicsIfDueAsync(FinalAsrEngine engine)
    {
        if (_startupCancellation.IsCancellationRequested)
        {
            return GraphicsCheckRun.NotDue;
        }

        var token = _startupCancellation.Token;
        try
        {
            await _speechWarmUpGate.WaitAsync(token).ConfigureAwait(true);
            try
            {
                return Leaving
                    ? GraphicsCheckRun.NotDue
                    : await CheckGraphicsAsync(engine, token).ConfigureAwait(true);
            }
            finally
            {
                _speechWarmUpGate.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return GraphicsCheckRun.NotDue;
        }
    }

    private async Task<GraphicsCheckRun> CheckGraphicsAsync(FinalAsrEngine engine, CancellationToken cancellationToken)
    {
        if (!NeedsWarmUp(engine, _lastHardwareSnapshot))
        {
            return GraphicsCheckRun.NotDue;
        }

        var modelDirectory = await ResolveModelDirectoryAsync(SpeechModels.For(engine).ModelId).ConfigureAwait(true);
        if (modelDirectory is null)
        {
            return GraphicsCheckRun.NotDue;
        }

        var hardware = _lastHardwareSnapshot!;

        // A card with no room for the model answers "too slow", or fails, for a reason that is not the
        // card's, so it is not checked now and is asked again once it has room (#549). A card too small
        // is checked anyway: it has no room to wait for, and the measured speed decides.
        if (await HasNoRoomForSpeechAsync(engine, cancellationToken).ConfigureAwait(true))
        {
            WaitForRoomToCheckTheCard(engine);
            return GraphicsCheckRun.NoRoom;
        }

        if (_graphicsMemoryPolicy.IsAbout(WarmUpKey(engine)))
        {
            _graphicsMemoryPolicy.RoomFound();
            ShowGraphicsMemory(engine);
        }

        var whisper = engine == FinalAsrEngine.Whisper;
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
        var serving = _transcriptionEngine;
        var takes = serving?.TakesStarted ?? 0;
        var alreadyServing = serving is not null && _configuredTranscription?.Engine == engine;
        var began = false;
        bool Wanted() =>
            IsSpeechWanted || (serving?.TakesStarted ?? 0) != takes || engine != RequestedFinalEngine() ||
            _livePreviewReconfigurePending || _polishReconfigurePending;
        Task<SpeechWarmUpVerdict> Run(CancellationToken check)
        {
            began = true;
            ShowGraphicsCheckStatus(engine, alreadyServing);
            WarmUpLedger.Begin(key, stamp);
            return Task.Run(
                () => SpeechWarmUp.RunAsync(
                    speech,
                    whisper ? WhisperCardQuickEnough : CohereCardQuickEnough,
                    limit,
                    () => CreateSpeechProbe(engine, modelDirectory, hardware, RuntimeProviderKind.Vulkan),
                    () => CreateSpeechProbe(engine, modelDirectory, hardware, RuntimeProviderKind.Cpu),
                    check,
                    whisper ? WhisperCardShareOfProcessorTime : 1.0),
                check);
        }

        SpeechWarmUpVerdict? verdict;
        using var stop = new CancellationTokenSource();
        _graphicsCheckStop = stop;
        try
        {
            verdict = await SpeechWarmUp.RunWhileFreeAsync(Run, Wanted, stop, cancellationToken).ConfigureAwait(true);
        }
        catch
        {
            WarmUpLedger.Abandon();
            throw;
        }
        finally
        {
            _graphicsCheckStop = null;
        }

        if (verdict is null)
        {
            WarmUpLedger.Abandon();
            if (began && alreadyServing)
            {
                SetStartupTranscriptionStatus(
                    DictationStatus.Quiet(Loc.T("Local transcription ready")).AboutTheTranscriptionEngine());
            }

            AskForGraphicsCheckWhenFree(afterInterruption: true);
            return began ? GraphicsCheckRun.GivenUp : GraphicsCheckRun.NotFree;
        }

        // The card may have filled while it was being checked: an answer other than a quick pass says
        // nothing then, so it is given up, not recorded.
        if (!SpeechWarmUp.VerdictStands(
                verdict,
                CardFit(engine, await ReadGraphicsMemoryAsync(engine, cancellationToken).ConfigureAwait(true))))
        {
            WarmUpLedger.Abandon();
            if (alreadyServing)
            {
                SetStartupTranscriptionStatus(
                    DictationStatus.Quiet(Loc.T("Local transcription ready")).AboutTheTranscriptionEngine());
            }

            WaitForRoomToCheckTheCard(engine);
            return GraphicsCheckRun.NoRoom;
        }

        if (verdict.ProcessorTime is { } processorTook)
        {
            WarmUpLedger.RecordProcessorTime(key, stamp, processorTook);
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

        // A card too small and ruled out is said now, not after the next dictation.
        CheckGraphicsMemory(engine, take: null);
        return GraphicsCheckRun.Ran;
    }

    private async Task<bool> HasNoRoomForSpeechAsync(FinalAsrEngine engine, CancellationToken cancellationToken) =>
        CardFit(engine, await ReadGraphicsMemoryAsync(engine, cancellationToken).ConfigureAwait(true)) ==
        GraphicsMemoryFit.DoesNotFit;

    /// <summary>An engine of its own for one check or timing of a Cohere or Whisper model.</summary>
    private RuntimeWorkerTranscriptionEngine CreateSpeechProbe(
        FinalAsrEngine engine,
        string modelDirectory,
        HardwareSnapshot hardware,
        RuntimeProviderKind provider)
    {
        var whisper = engine == FinalAsrEngine.Whisper;
        var processorThreads = whisper
            ? WhisperRuntimeSelector.Select(
                hardware, new LocalWhisperModelProbe().Probe(modelDirectory), RuntimeProviderPreference.Cpu).ThreadCount
            : CohereRuntimeSelector.Select(hardware).ProcessorFallbackThreads;
        var cardThreads = whisper ? processorThreads : CohereRuntimeSelector.Select(hardware).ThreadCount;
        return new RuntimeWorkerTranscriptionEngine(new RuntimeWorkerTranscriptionOptions(
            Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe"),
            modelDirectory,
            provider,
            ParakeetModelPack.Quantized,
            provider == RuntimeProviderKind.Cpu ? processorThreads : cardThreads,
            CpuFallbackThreads: processorThreads,
            Engine: engine,
            WhisperPack: _whisperPackOnDisk,
            Logger: _logger));
    }

    // The model may already be taking dictation on the processor; only then is it ready meanwhile.
    private void ShowGraphicsCheckStatus(FinalAsrEngine engine, bool alreadyServing)
    {
        if (alreadyServing)
        {
            SetStartupTranscriptionStatus(DictationStatus.ReadyWhileCheckingGraphics().AboutTheTranscriptionEngine());
        }
        else
        {
            SetStartupTranscriptionStatus(
                DictationStatus.ColdStart(Loc.T("Getting dictation ready..."), Loc.Format("{0} is warming up", SpeechModels.For(engine).Name))
                    .AboutTheTranscriptionEngine());
        }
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
