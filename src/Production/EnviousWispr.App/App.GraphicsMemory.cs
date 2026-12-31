using EnviousWispr.App.Composition;
using EnviousWispr.ASR;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.App;

/// <summary>
/// What the app does when the graphics card runs short of memory (#549). The card is read after a load,
/// after a take, after a dictation and when the AI polish server changes, never on the way to a dictation.
/// The chosen model never changes; only where speech runs.
/// </summary>
/// <remarks>
/// Everything here runs on the window's thread; only the reading itself leaves it.
/// </remarks>
public partial class App
{
    private readonly GraphicsMemoryReader _graphicsMemory = new();
    private readonly GraphicsMemoryPolicy _graphicsMemoryPolicy = new(TimeProvider.System);
    private readonly SemaphoreSlim _graphicsMemoryGate = new(1, 1);

    private bool _graphicsMemoryUnreadableLogged;
    private bool _timingProcessor;

    // The sentence the status line last heard: each change is said once, a change of reason included.
    private string? _graphicsMemorySaid;

    // Speech has to change device, even if the model that is running is not the one that was chosen.
    private bool _graphicsMemoryMoveDue;

    // Models whose processor could not be timed in this run: not asked again after every take.
    private readonly HashSet<string> _processorNotTimed = new(StringComparer.Ordinal);

    private bool IsMovedForMemory(FinalAsrEngine engine) =>
        _graphicsMemoryPolicy.Placement == GraphicsMemoryPlacement.Processor &&
        _graphicsMemoryPolicy.IsAbout(WarmUpKey(engine));

    /// <summary>What a model that was just loaded is watched for, and the first reading of the card.</summary>
    private void WatchGraphicsMemory(FinalAsrEngine engine)
    {
        FollowGraphicsMemoryModel(engine);
        _graphicsMemoryMoveDue = false;

        // The load wrote the status line itself: it has said the processor, and never a short card.
        _graphicsMemorySaid = _graphicsMemoryPolicy.Placement == GraphicsMemoryPlacement.Processor
            ? GraphicsMemoryNotice(engine)
            : null;
        if (_transcriptionEngine is { Provider: not RuntimeProviderKind.Cpu } onCard)
        {
            onCard.GraphicsTakeCompleted += take =>
                PostToLiveWindow(_ => CheckGraphicsMemory(engine, take));
        }

        ShowGraphicsMemory(engine);
        CheckGraphicsMemory(engine, take: null);
    }

    private void FollowGraphicsMemoryModel(FinalAsrEngine engine)
    {
        var key = WarmUpKey(engine);
        if (!_graphicsMemoryPolicy.IsAbout(key))
        {
            _graphicsMemoryPolicy.Follow(key);
            _graphicsMemorySaid = null;
        }
    }

    /// <summary>
    /// The AI polish server came up, left memory, ended or was replaced (#562). Its model loads after speech
    /// and on its own schedule, so no reading tied to speech can be counted on to see it.
    /// </summary>
    private void CheckGraphicsMemoryAfterPolishChange() => CheckGraphicsMemoryAfterDictation();

    /// <summary>After a dictation: the card may have room again, or may have filled up.</summary>
    private void CheckGraphicsMemoryAfterDictation()
    {
        if (_configuredTranscription?.Engine is { } engine)
        {
            CheckGraphicsMemory(engine, take: null);
        }
    }

    private async void CheckGraphicsMemory(FinalAsrEngine engine, GraphicsTake? take)
    {
        try
        {
            var cancellation = _startupCancellation.Token;
            await _graphicsMemoryGate.WaitAsync(cancellation).ConfigureAwait(true);
            try
            {
                var key = WarmUpKey(engine);
                if (Leaving || !_graphicsMemoryPolicy.IsAbout(key) || (take is null && !_graphicsMemoryPolicy.ReadingDue))
                {
                    return;
                }

                var polishBefore = PolishOnTheCard();
                var polishWasLoaded = polishBefore?.ServerActivity == EgOneServerActivity.Ready;
                var reading = await ReadGraphicsMemoryAsync(engine, cancellation).ConfigureAwait(true);

                // Another model may have been chosen while the card was read: none of this is about it.
                if (Leaving || !_graphicsMemoryPolicy.IsAbout(key))
                {
                    return;
                }

                var before = _graphicsMemoryPolicy.Placement;

                // Speech on the processor because the card was tried or checked and did not serve.
                var ruledOut = _transcriptionEngine is { Provider: RuntimeProviderKind.Cpu } &&
                    WarmUpLedger.ProviderFor(key, WarmUpStamp()) == RuntimeProviderKind.Cpu;
                _graphicsMemoryPolicy.Reading(
                    key, reading, GraphicsMemoryNeed(engine), ruledOut, GraphicsMemoryMost(engine));

                // Loaded from before the reading to after it, or the figure may be of a model on its way.
                var polish = PolishOnTheCard();
                _graphicsMemoryPolicy.PolishReading(
                    polish?.ModelId,
                    polishWasLoaded && ReferenceEquals(polish, polishBefore) &&
                        polish?.ServerActivity == EgOneServerActivity.Ready,
                    reading,
                    polish is null
                        ? null
                        : GraphicsMemoryNeeds.Together(
                            SpeechOnTheCard(GraphicsMemoryNeeds.SpeechOnceLoaded(engine, _whisperPackOnDisk)),
                            GraphicsMemoryNeeds.Polish(polish.ModelId),
                            PreviewOnTheCard()),
                    polish is null
                        ? null
                        : GraphicsMemoryNeeds.Together(
                            SpeechOnTheCard(GraphicsMemoryNeeds.Speech(engine, _whisperPackOnDisk)),
                            GraphicsMemoryNeeds.PolishMost(polish.ModelId),
                            PreviewOnTheCard()));
                var processorTime = WarmUpLedger.ProcessorTimeFor(key, WarmUpStamp());
                if (take is { Warm: true })
                {
                    var clip = KnownSpeech.Load().Audio;
                    _graphicsMemoryPolicy.CardTake(
                        key,
                        take.Took,
                        take.Audio,
                        processorTime,
                        TimeSpan.FromSeconds(clip.Samples.Length / (double)clip.SampleRate));
                }

                var after = _graphicsMemoryPolicy.Placement;
                if (after != before)
                {
                    ApplyGraphicsMemoryPlacement(engine, before, after);
                }

                if (_graphicsMemoryPolicy.CheckWaitsForRoom &&
                    CardFit(engine, reading) is GraphicsMemoryFit.Fits or GraphicsMemoryFit.TooSmall)
                {
                    _graphicsMemoryPolicy.RoomFound();
                    AskForGraphicsCheckWhenFree(afterInterruption: false);
                }

                // The sentence can change while speech stays where it is. The same words are not announced twice.
                ShowGraphicsMemory(engine);
                SayGraphicsMemory(engine);
                if (after == GraphicsMemoryPlacement.CardButShort && processorTime is null)
                {
                    TimeProcessorWhenFree(engine);
                }
            }
            finally
            {
                _graphicsMemoryGate.Release();
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            NoteGraphicsMemoryFailure(exception);
        }
    }

    /// <summary>
    /// The checks run after every take on the window's thread, unawaited: one that fails costs a line in
    /// the log, never the app. Closing cancels them, which is not a failure.
    /// </summary>
    private void NoteGraphicsMemoryFailure(Exception exception)
    {
        if (exception is not (OperationCanceledException or ObjectDisposedException))
        {
            _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.GraphicsMemoryCheckFailed));
        }
    }

    /// <summary>The card a model would run on here, or null when it runs on none that was measured.</summary>
    private static RuntimeProviderKind? CardProviderFor(FinalAsrEngine engine, HardwareSnapshot hardware)
    {
        RuntimeProviderKind? provider = engine switch
        {
            FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => CohereRuntimeSelector.Select(hardware).Provider,
            FinalAsrEngine.Whisper => WhisperRuntimeSelector.Select(
                hardware, new WhisperModelInventory(QuantizedComplete: true, FullPrecisionComplete: true)).Provider,
            FinalAsrEngine.Parakeet => null,
        };
        return provider is RuntimeProviderKind.Vulkan ? provider : null;
    }

    /// <summary>Everything a load of that model has to find room for on the card, not only speech.</summary>
    private long? GraphicsMemoryNeed(FinalAsrEngine engine) =>
        WithTheRest(GraphicsMemoryNeeds.SpeechOnceLoaded(engine, _whisperPackOnDisk));

    /// <summary>The same with the most that model holds after many dictations.</summary>
    private long? GraphicsMemoryMost(FinalAsrEngine engine) =>
        WithTheRest(GraphicsMemoryNeeds.Speech(engine, _whisperPackOnDisk));

    private long? WithTheRest(long? speech) =>
        GraphicsMemoryNeeds.Together(speech, PolishShare(), PreviewOnTheCard());

    private long PolishShare() =>
        PolishOnTheCard() is { } polish ? GraphicsMemoryNeeds.Polish(polish.ModelId) : 0;

    // The dictation's Live Preview engine is made for the card (#557); its process is counted as our own.
    private bool PreviewOnTheCard() => _previewEngine?.ResourceKind == RuntimeResourceKind.Accelerator;

    /// <summary>The local AI polish server meant to run on the card, or null when there is none.</summary>
    private EgOnePolishProvider? PolishOnTheCard() =>
        _polishResource == RuntimeResourceKind.Accelerator &&
        _polishProvider is EgOnePolishProvider polish && polish.UsesAccelerator != false
            ? polish
            : null;

    // What speech holds beside AI polish: nothing when it runs on the processor, as Parakeet does.
    private long SpeechOnTheCard(long? speech) =>
        _transcriptionEngine is { Provider: not RuntimeProviderKind.Cpu } ? speech ?? 0 : 0;

    private GraphicsMemoryFit CardFit(FinalAsrEngine engine, GraphicsMemoryReading? reading) =>
        GraphicsMemoryNeeds.Fit(reading, GraphicsMemoryNeed(engine));

    private async Task<GraphicsMemoryReading?> ReadGraphicsMemoryAsync(
        FinalAsrEngine engine,
        CancellationToken cancellationToken)
    {
        if (_lastHardwareSnapshot is not { } hardware)
        {
            return null;
        }

        // Speech may run on no card while AI polish does.
        if (CardProviderFor(engine, hardware) is null && PolishOnTheCard() is null)
        {
            return null;
        }

        var card = GraphicsCardChoice.VulkanOwnMemoryFirst;
        var own = new[]
            {
                _transcriptionEngine?.WorkerProcessId,
                _previewEngine?.WorkerProcessId,
                (_polishProvider as EgOnePolishProvider)?.OwnedProcessId,
            }
            .OfType<int>()
            .ToArray();
        var reading = await _graphicsMemory
            .ReadAsync(
                card,
                own,
                _transcriptionEngine?.WorkerProcessId,
                PolishOnTheCard()?.OwnedProcessId,
                cancellationToken)
            .ConfigureAwait(true);
        if (reading is null && !_graphicsMemoryUnreadableLogged)
        {
            _graphicsMemoryUnreadableLogged = true;
            _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.GraphicsMemoryUnreadable));
        }

        return reading;
    }

    private void ApplyGraphicsMemoryPlacement(
        FinalAsrEngine engine,
        GraphicsMemoryPlacement before,
        GraphicsMemoryPlacement after)
    {
        _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, after switch
        {
            GraphicsMemoryPlacement.Card => AppEventCode.GraphicsMemoryFreed,
            GraphicsMemoryPlacement.CardButShort => AppEventCode.GraphicsMemoryShort,
            GraphicsMemoryPlacement.Processor => AppEventCode.GraphicsMemoryMovedToProcessor,
        }));
        ShowGraphicsMemory(engine);
        if (before == GraphicsMemoryPlacement.Processor || after == GraphicsMemoryPlacement.Processor)
        {
            // The engines are swapped when nothing is being dictated, and the swap says its own status.
            _graphicsMemoryMoveDue = true;
            _transcriptionReconfigurePending = true;
            TrySchedulePendingModelRefresh();
        }
    }

    /// <summary>
    /// The status line's sentence for a card that stays in use. It is not written during a dictation, so a
    /// change found after a take is said once the dictation is over.
    /// </summary>
    private void SayGraphicsMemory(FinalAsrEngine engine)
    {
        var sentence = GraphicsMemoryNotice(engine);

        // A move to the processor is said by the swap that makes it; a check that waits swaps nothing.
        var saidBySwap = _graphicsMemoryPolicy.Placement == GraphicsMemoryPlacement.Processor;
        if (sentence == _graphicsMemorySaid || saidBySwap || HasActiveOrStartingDictation())
        {
            return;
        }

        _graphicsMemorySaid = sentence;
        SetStartupTranscriptionStatus(
            (GraphicsMemoryStatus(engine) ?? DictationStatus.Quiet(Loc.T("Local transcription ready")))
                .AboutTheTranscriptionEngine());
    }

    private void ShowGraphicsMemory(FinalAsrEngine engine) =>
        _window?.ShowGraphicsMemoryNotice(GraphicsMemoryNotice(engine));

    private DictationStatus? GraphicsMemoryStatus(FinalAsrEngine engine) =>
        GraphicsMemoryNotice(engine) is { } notice
            ? DictationStatus.Advisory(notice, StatusActions.OpenTranscription)
            : null;

    private string? GraphicsMemoryNotice(FinalAsrEngine engine) =>
        EnginePolishPresentation.GraphicsMemoryNotice(_graphicsMemoryPolicy, SpeechModels.For(engine).Name);

    /// <summary>The first check of a card with no room waits, and the processor it waits on is said.</summary>
    private void WaitForRoomToCheckTheCard(FinalAsrEngine engine)
    {
        var key = WarmUpKey(engine);
        _graphicsMemoryPolicy.WaitForRoom(key);

        // A check for a model that is not loaded yet says nothing; the one after its load does.
        if (_graphicsMemoryPolicy.IsAbout(key))
        {
            ShowGraphicsMemory(engine);
            SayGraphicsMemory(engine);
        }
    }

    /// <summary>
    /// A checked card that would not start, or failed a take. Short on memory, that is not its fault;
    /// otherwise it counts against the card.
    /// </summary>
    private async Task RecordCardFailureUnlessShortAsync(FinalAsrEngine engine)
    {
        if (!await MoveOffShortCardAsync(engine).ConfigureAwait(true))
        {
            RecordCardFailure(engine);
        }
    }

    /// <summary>
    /// A card that would not start, or failed a take, while short on memory: the processor serves until
    /// it has room. False when the card had room, or its memory cannot be read.
    /// </summary>
    private async Task<bool> MoveOffShortCardAsync(FinalAsrEngine engine)
    {
        var reading = await ReadGraphicsMemoryAsync(engine, _startupCancellation.Token).ConfigureAwait(true);
        // A card too small for it is judged as any other: nothing to close would bring it back.
        if (CardFit(engine, reading) != GraphicsMemoryFit.DoesNotFit)
        {
            return false;
        }

        // A meeting's or a file's own model, or one left while the card was read, moves nothing.
        var before = _graphicsMemoryPolicy.Placement;
        if (!_graphicsMemoryPolicy.CardFailed(WarmUpKey(engine)))
        {
            return true;
        }

        _graphicsMemoryMoveDue = true;
        if (before != GraphicsMemoryPlacement.Processor)
        {
            _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.GraphicsMemoryMovedToProcessor));
        }

        ShowGraphicsMemory(engine);
        return true;
    }

    /// <summary>
    /// How fast this PC's processor runs the model, asked once while the card is short and speech is free.
    /// Given up, to be asked again, as soon as anything wants speech.
    /// </summary>
    private async void TimeProcessorWhenFree(FinalAsrEngine engine)
    {
        if (_timingProcessor || Leaving || _processorNotTimed.Contains(WarmUpKey(engine)))
        {
            return;
        }

        _timingProcessor = true;
        try
        {
            var token = _startupCancellation.Token;
            await WaitForTheSpeechEngineToBeFreeAsync(afterInterruption: false, token).ConfigureAwait(true);
            await _speechWarmUpGate.WaitAsync(token).ConfigureAwait(true);
            try
            {
                var modelDirectory = await ResolveModelDirectoryAsync(SpeechModels.For(engine).ModelId).ConfigureAwait(true);
                if (modelDirectory is null || _lastHardwareSnapshot is not { } hardware || Leaving)
                {
                    return;
                }

                var key = WarmUpKey(engine);
                var stamp = WarmUpStamp();
                var clip = KnownSpeech.Load().Audio;
                var serving = _transcriptionEngine;
                var takes = serving?.TakesStarted ?? 0;
                using var stop = new CancellationTokenSource();
                _graphicsCheckStop = stop;
                try
                {
                    var verdict = await SpeechWarmUp.RunWhileFreeAsync(
                        check => Task.Run(
                            async () => new SpeechWarmUpVerdict(
                                RuntimeProviderKind.Cpu,
                                GraphicsCheckResult.Passed,
                                Raced: true,
                                await SpeechWarmUp.TimeProcessorAsync(
                                    () => CreateSpeechProbe(engine, modelDirectory, hardware, RuntimeProviderKind.Cpu),
                                    clip,
                                    check).ConfigureAwait(false)),
                            check),
                        () => IsSpeechWanted || (serving?.TakesStarted ?? 0) != takes || engine != RequestedFinalEngine(),
                        stop,
                        token).ConfigureAwait(true);
                    if (verdict?.ProcessorTime is { } took)
                    {
                        WarmUpLedger.RecordProcessorTime(key, stamp, took);
                    }
                    else if (verdict is not null)
                    {
                        _processorNotTimed.Add(key);
                    }
                }
                finally
                {
                    _graphicsCheckStop = null;
                }
            }
            finally
            {
                _speechWarmUpGate.Release();
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // A processor that cannot be timed is not tried again after every take.
            _processorNotTimed.Add(WarmUpKey(engine));
            NoteGraphicsMemoryFailure(exception);
        }
        finally
        {
            _timingProcessor = false;
        }
    }
}
