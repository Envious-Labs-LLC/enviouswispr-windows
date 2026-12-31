using System.Diagnostics;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A graphics card short on memory, and what the app does about it (#549).</summary>
public sealed class GraphicsMemoryTests
{
    private const long MiB = 1024 * 1024;
    private const string Model = "model";
    private const long Need = 1000 * MiB;
    private const long PolishNeed = 3000 * MiB;
    private const long PolishMost = 3400 * MiB;
    private static readonly TimeSpan Clip = TimeSpan.FromSeconds(6);

    [Fact]
    public void TheSpeechWorkerStartsWithTheDriversMemoryStepOff()
    {
        var start = RuntimeWorkerSupervisor.WorkerStartInfo("worker.exe", ["--transcribe"]);

        Assert.Equal("1", start.Environment["GGML_VK_DISABLE_COOPMAT2"]);
        Assert.Contains("--transcribe", start.ArgumentList);
    }

    [Fact]
    public void WhatTheAppItselfHoldsOnTheCardIsFreeToIt()
    {
        var reading = new GraphicsMemoryReading(8000 * MiB, UsedBytes: 7000 * MiB, OwnBytes: 2500 * MiB);

        Assert.Equal(3500 * MiB, reading.AvailableToAppBytes);
    }

    [Fact]
    public void AModelFitsOnlyWithTheMarginToSpare()
    {
        var need = 1741 * MiB;
        Assert.Equal(GraphicsMemoryFit.Fits, GraphicsMemoryNeeds.Fit(Free(need + GraphicsMemoryNeeds.MarginBytes), need));
        Assert.Equal(
            GraphicsMemoryFit.DoesNotFit,
            GraphicsMemoryNeeds.Fit(Free(need + GraphicsMemoryNeeds.MarginBytes - 1), need));
    }

    [Fact]
    public void NotKnowingIsNeverReadAsAFullOrAnEmptyCard()
    {
        var full = new GraphicsMemoryReading(8000 * MiB, 8000 * MiB, 0);

        Assert.Equal(GraphicsMemoryFit.Unknown, GraphicsMemoryNeeds.Fit(null, MiB));
        Assert.Equal(GraphicsMemoryFit.Unknown, GraphicsMemoryNeeds.Fit(new GraphicsMemoryReading(0, 0, 0), MiB));
        Assert.Equal(GraphicsMemoryFit.Unknown, GraphicsMemoryNeeds.Fit(full, needBytes: null));
    }

    [Fact]
    public void OnlyMeasuredModelsHaveAFigure()
    {
        Assert.Equal(1741 * MiB, GraphicsMemoryNeeds.Speech(FinalAsrEngine.CohereLarge, WhisperModelPack.Quantized));
        Assert.Equal(948 * MiB, GraphicsMemoryNeeds.Speech(FinalAsrEngine.CohereSmall, WhisperModelPack.Quantized));
        Assert.Equal(894 * MiB, GraphicsMemoryNeeds.Speech(FinalAsrEngine.Whisper, WhisperModelPack.Quantized));
        Assert.Null(GraphicsMemoryNeeds.Speech(FinalAsrEngine.Whisper, WhisperModelPack.FullPrecision));
        Assert.Null(GraphicsMemoryNeeds.Speech(FinalAsrEngine.Parakeet, WhisperModelPack.Quantized));

        Assert.Equal(1355 * MiB, GraphicsMemoryNeeds.SpeechOnceLoaded(FinalAsrEngine.CohereLarge, WhisperModelPack.Quantized));
        Assert.Equal(381 * MiB, GraphicsMemoryNeeds.SpeechOnceLoaded(FinalAsrEngine.CohereSmall, WhisperModelPack.Quantized));
        Assert.Equal(562 * MiB, GraphicsMemoryNeeds.SpeechOnceLoaded(FinalAsrEngine.Whisper, WhisperModelPack.Quantized));
        // Live Preview's own process, counted beside the final engine before it may take the card (#557).
        Assert.Equal(534 * MiB, GraphicsMemoryNeeds.Speech(FinalAsrEngine.Whisper, WhisperModelPack.PreviewSmall));
        Assert.Null(GraphicsMemoryNeeds.SpeechOnceLoaded(FinalAsrEngine.Whisper, WhisperModelPack.FullPrecision));
        Assert.Null(GraphicsMemoryNeeds.SpeechOnceLoaded(FinalAsrEngine.Parakeet, WhisperModelPack.Quantized));

        // What each polish model held after long texts (#562); asked only when the loaded sizes fit.
        Assert.Equal(4639 * MiB, GraphicsMemoryNeeds.PolishMost("eg-1"));
        Assert.Equal(2940 * MiB, GraphicsMemoryNeeds.PolishMost("eg-1-mini"));
        Assert.Equal(1352 * MiB, GraphicsMemoryNeeds.PolishMost("eg-1-micro"));
    }

    // Card sizes in GiB, what other programs hold in MiB, and the cleanup model loaded beside speech.
    // Only "DoesNotFit" makes a card check wait, or tells a person to close something.
    [Theory]
    [InlineData(2, 300, null, FinalAsrEngine.CohereLarge, GraphicsMemoryFit.TooSmall)]
    [InlineData(2, 300, null, FinalAsrEngine.CohereSmall, GraphicsMemoryFit.Fits)]
    [InlineData(2, 300, null, FinalAsrEngine.Whisper, GraphicsMemoryFit.Fits)]
    [InlineData(2, 600, null, FinalAsrEngine.Whisper, GraphicsMemoryFit.TooSmall)]
    [InlineData(3, 300, null, FinalAsrEngine.CohereLarge, GraphicsMemoryFit.Fits)]
    [InlineData(3, 300, null, FinalAsrEngine.CohereSmall, GraphicsMemoryFit.Fits)]
    [InlineData(3, 300, null, FinalAsrEngine.Whisper, GraphicsMemoryFit.Fits)]
    [InlineData(4, 300, null, FinalAsrEngine.CohereLarge, GraphicsMemoryFit.Fits)]
    [InlineData(4, 300, null, FinalAsrEngine.CohereSmall, GraphicsMemoryFit.Fits)]
    [InlineData(4, 300, null, FinalAsrEngine.Whisper, GraphicsMemoryFit.Fits)]
    [InlineData(4, 300, "eg-1-mini", FinalAsrEngine.CohereLarge, GraphicsMemoryFit.TooSmall)]
    [InlineData(4, 300, "eg-1-mini", FinalAsrEngine.CohereSmall, GraphicsMemoryFit.Fits)]
    [InlineData(4, 300, "eg-1-mini", FinalAsrEngine.Whisper, GraphicsMemoryFit.Fits)]
    [InlineData(4, 300, "eg-1", FinalAsrEngine.CohereSmall, GraphicsMemoryFit.TooSmall)]
    [InlineData(4, 2000, null, FinalAsrEngine.CohereLarge, GraphicsMemoryFit.DoesNotFit)]
    [InlineData(4, 2000, null, FinalAsrEngine.CohereSmall, GraphicsMemoryFit.Fits)]
    [InlineData(8, 6000, null, FinalAsrEngine.Whisper, GraphicsMemoryFit.Fits)]
    [InlineData(8, 7000, null, FinalAsrEngine.Whisper, GraphicsMemoryFit.DoesNotFit)]
    public void ASmallCardIsJudgedByWhatALoadNeedsAndNeverWaitsForRoomItCannotHave(
        int cardGiB, int othersMiB, string? cleanup, FinalAsrEngine engine, GraphicsMemoryFit expected)
    {
        var need = GraphicsMemoryNeeds.SpeechOnceLoaded(engine, WhisperModelPack.Quantized)!.Value +
            (cleanup is null ? 0 : GraphicsMemoryNeeds.Polish(cleanup));
        var reading = new GraphicsMemoryReading(cardGiB * 1024 * MiB, othersMiB * MiB, 0);

        Assert.Equal(expected, GraphicsMemoryNeeds.Fit(reading, need));
    }

    [Theory]
    [InlineData(4d, FinalAsrEngine.CohereSmall)]
    [InlineData(24d, FinalAsrEngine.CohereLarge)]
    [InlineData(5d, FinalAsrEngine.CohereLarge)]
    [InlineData(6d, FinalAsrEngine.CohereSmall)]
    [InlineData(7d, FinalAsrEngine.CohereLarge)]
    [InlineData(null, FinalAsrEngine.CohereLarge)]
    public void SetupSuggestsLargeOnlyOnACardThatCanHoldIt(double? videoMemoryGiB, FinalAsrEngine expected)
    {
        var pc = new SetupHardwareSnapshot(
            InstalledRamGb: 32,
            GpuKind: GpuAccelerationKind.DiscreteVulkan,
            DedicatedVramGb: videoMemoryGiB,
            PhysicalCoreCount: 8,
            PerformanceCoreCount: 8,
            Architecture: ProcessorArchitectureKind.X64,
            AvailableDiskGb: 100,
            SelectedLanguageCode: "ja",
            SystemLanguageCode: "en-US");

        Assert.Equal(expected, WindowsSetupRecommender.RecommendForSetup(pc).Speech.PrimaryEngine);
    }

    [Fact]
    public void ACardShortOnMemoryKeepsSpeechUntilThisPcsProcessorHasBeatenItTwice()
    {
        var policy = Short();
        var processor = TimeSpan.FromSeconds(2);
        void Take(double seconds) =>
            policy.CardTake(Model, TimeSpan.FromSeconds(seconds), Clip, processor, Clip);

        Take(3);
        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Placement);
        Take(1);
        Take(3);
        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Placement);
        Take(3);
        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Placement);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(30d)]
    public void SpeechStaysOnTheCardWhereTheProcessorIsUnknownOrSlower(double? processorSeconds)
    {
        var policy = Short();
        TimeSpan? processor = processorSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

        for (var take = 0; take < 4; take++)
        {
            policy.CardTake(Model, TimeSpan.FromSeconds(3), Clip, processor, Clip);
        }

        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Placement);
    }

    [Fact]
    public void ALongerTakeIsGivenThatMuchLongerAndAShortOneNoLess()
    {
        var policy = Short();
        var processor = TimeSpan.FromSeconds(2);

        // Thirty seconds of speech is five clips, so eight seconds on the card still beats the processor.
        policy.CardTake(Model, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(30), processor, Clip);
        policy.CardTake(Model, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(30), processor, Clip);
        policy.CardTake(Model, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(1), processor, Clip);
        policy.CardTake(Model, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(1), processor, Clip);

        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Placement);
    }

    [Theory]
    [InlineData(12, false)]
    [InlineData(39, false)]
    [InlineData(380, true)]
    [InlineData(1355, true)]
    public void AModelInThePcsMemoryIsSpilledAndStagingBuffersAreNot(long mebibytes, bool spilled) =>
        Assert.Equal(spilled, new GraphicsMemoryReading(8000 * MiB, 0, 0, mebibytes * MiB).SpeechSpilled);

    [Theory]
    [InlineData(true, false, GraphicsMemoryPlacement.CardButShort)]
    [InlineData(true, true, GraphicsMemoryPlacement.Card)]
    [InlineData(false, false, GraphicsMemoryPlacement.Card)]
    [InlineData(false, true, GraphicsMemoryPlacement.Card)]
    public void SpeechIsShortOnlyWhenItSpilledAndTheCardIsShort(
        bool spilled, bool room, GraphicsMemoryPlacement expected)
    {
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);
        var free = room ? Need + GraphicsMemoryNeeds.MarginBytes : Need + GraphicsMemoryNeeds.MarginBytes - 1;

        policy.Reading(Model, spilled ? Spilled(free) : Free(free), Need);

        Assert.Equal(expected, policy.Placement);
    }

    [Fact]
    public void ASpilledModelThatMovedBackIsNotShortAnyMore()
    {
        var policy = Short();

        // Other programs still hold the card, but the model is on it again.
        policy.Reading(Model, Free(0), Need);

        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);
    }

    [Fact]
    public void ASpillFigureThatCouldNotBeReadChangesNothing()
    {
        var policy = Short();

        policy.Reading(Model, Free(0) with { SpeechInPcMemoryBytes = null }, Need);

        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Placement);
    }

    [Fact]
    public void ASlowTakeBeforeARecoveryIsNotCountedAfterIt()
    {
        var policy = Short();
        var slow = TimeSpan.FromSeconds(3);
        var processor = TimeSpan.FromSeconds(1);
        policy.CardTake(Model, slow, Clip, processor, Clip);

        policy.Reading(Model, Free(0), Need);
        policy.Reading(Model, Spilled(0), Need);
        policy.CardTake(Model, slow, Clip, processor, Clip);

        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Placement);
    }

    [Fact]
    public void ASlowerProcessorNeverTakesAModelThatSpilled()
    {
        // Whisper spilled took about 5 seconds; this PC's processor takes 8 (#549).
        var policy = Short();
        for (var take = 0; take < 4; take++)
        {
            policy.CardTake(Model, TimeSpan.FromSeconds(5), Clip, TimeSpan.FromSeconds(8), Clip);
        }

        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Placement);
    }

    [Fact]
    public void AMovedModelGoesBackOnlyWithRoomForAWholeLoad()
    {
        var clock = new Deterministic.ManualClock();
        var policy = new GraphicsMemoryPolicy(clock);
        policy.Follow(Model);
        Assert.True(policy.CardFailed(Model));
        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Placement);
        Assert.False(policy.ReadingDue);

        clock.Advance(GraphicsMemoryPolicy.ReturnCheckInterval);
        Assert.True(policy.ReadingDue);
        policy.Reading(Model, Free(Need + GraphicsMemoryNeeds.MarginBytes - 1), Need);
        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Placement);
        policy.Reading(Model, Free(Need + GraphicsMemoryNeeds.MarginBytes), Need);

        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);
    }

    // Card sizes in GiB where Cohere Large and its cleanup serve although the sum says too small.
    [Theory]
    [InlineData(6, "eg-1", 500)]
    [InlineData(4, "eg-1-mini", 300)]
    public void AModelThatServedASmallCardGoesBackToItOnceTheOtherProgramsAreGone(
        int cardGiB, string cleanup, int desktopMiB)
    {
        var need = GraphicsMemoryNeeds.SpeechOnceLoaded(FinalAsrEngine.CohereLarge, WhisperModelPack.Quantized)!.Value +
            GraphicsMemoryNeeds.Polish(cleanup);
        GraphicsMemoryReading Card(int othersMiB, long? inPcMemory) =>
            new(cardGiB * 1024 * MiB, othersMiB * MiB, 0, inPcMemory);
        var game = desktopMiB + 3000;
        var spilled = 1000 * MiB;
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);

        void SlowTwice()
        {
            for (var take = 0; take < 2; take++)
            {
                policy.CardTake(Model, TimeSpan.FromSeconds(9), Clip, TimeSpan.FromSeconds(1), Clip);
            }
        }

        Assert.Equal(GraphicsMemoryFit.TooSmall, GraphicsMemoryNeeds.Fit(Card(desktopMiB, null), need));
        policy.Reading(Model, Card(desktopMiB, 20 * MiB), need);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);

        // A game takes the card, the model spills and two slow takes move speech.
        policy.Reading(Model, Card(game, spilled), need);
        SlowTwice();
        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Placement);
        policy.Reading(Model, Card(game, null), need);
        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Placement);

        // The game closes.
        policy.Reading(Model, Card(desktopMiB, null), need);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);

        // Slow again with nothing else on the card: it stays on the processor.
        policy.Reading(Model, Card(desktopMiB, spilled), need);
        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Placement);
        SlowTwice();
        policy.Reading(Model, Card(desktopMiB, null), need);
        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Placement);

        // A card that would not start beside a game is tried again once the game is gone.
        policy.Reset();
        Assert.True(policy.CardFailed(Model));
        policy.Reading(Model, Card(desktopMiB, null), need);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);
    }

    [Fact]
    public void AReadingThatCouldNotBeMadeChangesNothing()
    {
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);
        policy.Reading(Model, null, Need);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);

        policy.Reading(Model, Spilled(0), Need);
        policy.Reading(Model, null, Need);
        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Placement);
    }

    [Fact]
    public void ACheckWaitingForRoomIsSaidAsTheProcessorUntilThereIsRoom()
    {
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);
        policy.WaitForRoom("another");
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Shown);

        policy.WaitForRoom(Model);
        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Shown);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);
        policy.RoomFound();
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Shown);

        policy.WaitForRoom(Model);
        policy.Follow("another");
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Shown);
    }

    [Fact]
    public void NothingAboutAModelThatIsNotTheChosenOneMovesSpeech()
    {
        var policy = Short();

        // Chosen while the card was still being read, or the meetings' own model.
        policy.Follow("another");
        policy.Reading(Model, Spilled(0), Need);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);
        Assert.False(policy.CardFailed(Model));
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);
    }

    [Theory]
    [InlineData(new uint[] { 1, 2 }, 1)]
    [InlineData(new uint[] { 4, 2, 2 }, 1)]
    [InlineData(new uint[] { 2, 1 }, 0)]
    [InlineData(new uint[] { 1 }, null)]
    public void OnAPcWithTwoGraphicsChipsTheOneTheLibraryOpensIsMeasured(uint[] deviceTypes, int? expected) =>
        Assert.Equal(expected, GraphicsCard.Choose(deviceTypes));

    [Fact]
    public async Task AReadingThatFailsOrHangsAnswersNothingWithoutBeingWaitedFor()
    {
        var broken = new GraphicsMemoryReader(
            (_, _, _, _) => throw new InvalidOperationException("no driver"), TimeSpan.FromSeconds(5));
        Assert.Null(await broken.ReadAsync(GraphicsCardChoice.VulkanOwnMemoryFirst, [], null, null, CancellationToken.None));

        using var release = new ManualResetEventSlim();
        var started = 0;
        var stuck = new GraphicsMemoryReader(
            (_, _, _, _) =>
            {
                Interlocked.Increment(ref started);
                release.Wait(TimeSpan.FromSeconds(30));
                return new GraphicsMemoryReading(MiB, 0, 0);
            },
            TimeSpan.FromMilliseconds(50));
        var clock = Stopwatch.StartNew();
        Assert.Null(await stuck.ReadAsync(GraphicsCardChoice.VulkanOwnMemoryFirst, [], null, null, CancellationToken.None));

        // While it is stuck no second read is started, and nobody waits past the limit.
        Assert.Null(await stuck.ReadAsync(GraphicsCardChoice.VulkanOwnMemoryFirst, [], null, null, CancellationToken.None));
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Equal(1, Volatile.Read(ref started));
        release.Set();
    }

    [Fact]
    public async Task AReadingAskedForWhileAnotherRunsWaitsForItsTurnAndMakesItsOwn()
    {
        using var release = new ManualResetEventSlim();
        var reader = new GraphicsMemoryReader(
            (_, pids, _, polish) =>
            {
                release.Wait(TimeSpan.FromSeconds(30));
                return new GraphicsMemoryReading(8000 * MiB, 0, pids.Single() * MiB, PolishInPcMemoryBytes: polish);
            },
            TimeSpan.FromSeconds(30));

        var first = reader.ReadAsync(GraphicsCardChoice.VulkanOwnMemoryFirst, [1], null, 7, CancellationToken.None);
        var second = reader.ReadAsync(GraphicsCardChoice.VulkanOwnMemoryFirst, [2], null, null, CancellationToken.None);
        Assert.False(second.IsCompleted);
        release.Set();

        Assert.Equal(1 * MiB, (await first)?.OwnBytes);
        Assert.Equal(2 * MiB, (await second)?.OwnBytes);

        // The polish server's process is the one asked about, never the speech process's.
        Assert.Equal(7, (await first)?.PolishInPcMemoryBytes);
        Assert.Null((await second)?.PolishInPcMemoryBytes);
    }

    [Fact]
    public void ACardThatGotANewIdentityIsFoundAgain()
    {
        var cards = new Queue<GraphicsCard?>(
            [null, new GraphicsCard(1, 0, 8000 * MiB), new GraphicsCard(2, 0, 8000 * MiB)]);
        var known = 1u;
        var readings = new GraphicsCardReadings(
            _ => cards.Dequeue(),
            (card, _, _, _) => card.LuidLow == known ? new GraphicsMemoryReading(card.TotalBytes, 0, 0) : null);
        GraphicsMemoryReading? Read() => readings.Read(GraphicsCardChoice.VulkanOwnMemoryFirst, [], null, null);

        Assert.Null(Read());
        Assert.NotNull(Read());
        Assert.NotNull(Read());
        Assert.Single(cards);

        // A driver restart: the counters no longer know the old identifier.
        known = 2;
        Assert.Null(Read());
        Assert.NotNull(Read());
        Assert.Empty(cards);
    }

    [Fact]
    public async Task AListenerThatThrowsAfterATakeNeverCostsTheWords()
    {
        var worker = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
        await using var supervisor = new RuntimeWorkerSupervisor(worker, ["--test-transcribe-stub"], maximumRestarts: 0);
        await using var engine = new RuntimeWorkerTranscriptionEngine(
            supervisor,
            "test:card",
            provider: RuntimeProviderKind.Vulkan);
        var raised = 0;
        engine.GraphicsTakeCompleted += _ =>
        {
            raised++;
            throw new InvalidOperationException("a listener");
        };

        var audio = new CapturedAudio(DictationSessionId.Create(), new float[16000], 16000, 1);
        var transcript = await engine.TranscribeAsync(audio);

        Assert.Equal(1, raised);
        Assert.NotEmpty(transcript.EngineId);
    }

    [Fact]
    public void APretendReadingForTestsIsReadInMebibytes()
    {
        Assert.True(GraphicsMemoryReader.TryParseUatReading("total=8000,used=7000,own=500,spilled=600", out var reading));
        Assert.Equal(new GraphicsMemoryReading(8000 * MiB, 7000 * MiB, 500 * MiB, 600 * MiB), reading);
        Assert.True(GraphicsMemoryReader.TryParseUatReading("total=8000,polish=900", out var polish));
        Assert.Equal(900 * MiB, polish?.PolishInPcMemoryBytes);
        Assert.False(GraphicsMemoryReader.TryParseUatReading("used=7000", out _));
        Assert.False(GraphicsMemoryReader.TryParseUatReading(null, out _));
    }

    [Theory]
    [InlineData(GraphicsCheckResult.TooSlow, RuntimeProviderKind.Cpu, GraphicsMemoryFit.DoesNotFit, false)]
    [InlineData(GraphicsCheckResult.Failed, RuntimeProviderKind.Cpu, GraphicsMemoryFit.DoesNotFit, false)]
    [InlineData(GraphicsCheckResult.TooSlow, RuntimeProviderKind.Cpu, GraphicsMemoryFit.Fits, true)]
    [InlineData(GraphicsCheckResult.TooSlow, RuntimeProviderKind.Cpu, GraphicsMemoryFit.Unknown, true)]
    [InlineData(GraphicsCheckResult.Passed, RuntimeProviderKind.Vulkan, GraphicsMemoryFit.DoesNotFit, true)]
    [InlineData(GraphicsCheckResult.TooSlow, RuntimeProviderKind.Cpu, GraphicsMemoryFit.TooSmall, true)]
    public void ASlowAnswerFromAFullCardIsNotRecordedAgainstIt(
        GraphicsCheckResult card, RuntimeProviderKind provider, GraphicsMemoryFit memoryAfter, bool stands) =>
        Assert.Equal(stands, SpeechWarmUp.VerdictStands(new SpeechWarmUpVerdict(provider, card), memoryAfter));

    [Theory]
    [InlineData(RuntimeProviderKind.Vulkan, GraphicsMemoryFit.DoesNotFit, false)]
    [InlineData(RuntimeProviderKind.Cpu, GraphicsMemoryFit.DoesNotFit, false)]
    [InlineData(RuntimeProviderKind.Vulkan, GraphicsMemoryFit.Fits, true)]
    public void ARaceRunOnAFullCardIsNotRecordedEitherWay(
        RuntimeProviderKind winner, GraphicsMemoryFit memoryAfter, bool stands) =>
        Assert.Equal(
            stands,
            SpeechWarmUp.VerdictStands(
                new SpeechWarmUpVerdict(winner, GraphicsCheckResult.Passed, Raced: true), memoryAfter));

    [Fact]
    public void ACardTooSmallAndRuledOutIsSaidAsSuch()
    {
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);
        var small = new GraphicsMemoryReading(2048 * MiB, 300 * MiB, 0);
        var large = 1355 * MiB;

        // Still on the card, not spilled: nothing to say.
        policy.Reading(Model, small with { SpeechInPcMemoryBytes = 20 * MiB }, large);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Shown);

        // The card was checked and the processor won.
        policy.Reading(Model, small, large, cardRuledOut: true);
        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Shown);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);
        Assert.True(policy.CardTooSmall);

        // Room found later: nothing to say again.
        policy.Reading(Model, Free(large + GraphicsMemoryNeeds.MarginBytes), large, cardRuledOut: true);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Shown);

        // A game on a card ruled out for its size changes nothing that is said.
        var withCleanup = large + GraphicsMemoryNeeds.Polish("eg-1");
        policy.Reading(Model, new GraphicsMemoryReading(6144 * MiB, 500 * MiB, 0), withCleanup, cardRuledOut: true);
        policy.Reading(Model, new GraphicsMemoryReading(6144 * MiB, 3500 * MiB, 0), withCleanup, cardRuledOut: true);
        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Shown);
        Assert.True(policy.CardTooSmall);
    }

    [Fact]
    public void AModelThatGrewPastTheRoomIsSaidAndOnlyGoesBackWithRoomForWhatItGrewTo()
    {
        var loaded = GraphicsMemoryNeeds.SpeechOnceLoaded(FinalAsrEngine.Whisper, WhisperModelPack.Quantized)!.Value;
        var most = GraphicsMemoryNeeds.Speech(FinalAsrEngine.Whisper, WhisperModelPack.Quantized)!.Value;
        GraphicsMemoryReading Card(int othersMiB, long? inPcMemory) => new(8192 * MiB, othersMiB * MiB, 0, inPcMemory);
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);

        // A load fits beside 6300 MiB, what the model grows to does not.
        policy.Reading(Model, Card(6300, 20 * MiB), loaded, mostBytes: most);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);
        policy.Reading(Model, Card(6300, 1000 * MiB), loaded, mostBytes: most);
        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Placement);
        Assert.False(policy.CardTooSmall);

        for (var take = 0; take < 2; take++)
        {
            policy.CardTake(Model, TimeSpan.FromSeconds(9), Clip, TimeSpan.FromSeconds(1), Clip);
        }

        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Placement);
        policy.Reading(Model, Card(6300, null), loaded, mostBytes: most);
        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Placement);
        policy.Reading(Model, Card(6000, null), loaded, mostBytes: most);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);
    }

    [Fact]
    public void AWaitForRoomAsksForSomethingToBeClosedWhateverWasReadBefore()
    {
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);
        policy.Reading(Model, new GraphicsMemoryReading(2048 * MiB, 0, 0), 1355 * MiB);
        Assert.True(policy.CardTooSmall);

        policy.WaitForRoom(Model);

        Assert.False(policy.CardTooSmall);
        Assert.Equal(GraphicsMemoryPlacement.Processor, policy.Shown);
    }

    [Theory]
    [InlineData(GraphicsMemoryPlacement.CardButShort, "so dictation may be slower.")]
    [InlineData(GraphicsMemoryPlacement.Processor, "so it is running on your processor.")]
    public void ACardTooSmallNeverAsksForAnythingToBeClosed(GraphicsMemoryPlacement placement, string end) =>
        Assert.Equal(
            "Your graphics card has too little memory for Cohere Large, " + end,
            EnginePolishPresentation.GraphicsMemoryNotice(placement, "Cohere Large", cardTooSmall: true));

    [Fact]
    public void TheProcessorsTimeIsKeptWithoutSayingAnythingAboutTheCard()
    {
        var path = Path.Combine(Path.GetTempPath(), $"warmup-{Guid.NewGuid():N}.json");
        try
        {
            new SpeechWarmUpLedger(path).RecordProcessorTime("model", "app|driver", TimeSpan.FromSeconds(1.5));
            var restarted = new SpeechWarmUpLedger(path);

            Assert.Equal(TimeSpan.FromSeconds(1.5), restarted.ProcessorTimeFor("model", "app|driver"));
            Assert.Null(restarted.ProviderFor("model", "app|driver"));
            Assert.Null(restarted.ProcessorTimeFor("model", "app|newer-driver"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheSpeechPageSaysOneThingWhileTheCardIsShortAndNothingAfter()
    {
        Assert.Null(EnginePolishPresentation.GraphicsMemoryNotice(GraphicsMemoryPlacement.Card, "Cohere Large"));
        Assert.Equal(
            "Your graphics card is full, so dictation may be slower until you close games or video apps.",
            EnginePolishPresentation.GraphicsMemoryNotice(GraphicsMemoryPlacement.CardButShort, "Cohere Large"));
        Assert.Equal(
            "Your graphics card is full, so Cohere Large is running on your processor until you close games or video apps.",
            EnginePolishPresentation.GraphicsMemoryNotice(GraphicsMemoryPlacement.Processor, "Cohere Large"));
    }

    [Fact]
    public void APolishModelThatSpilledOnAShortCardIsSaidAndNeverMovesSpeech()
    {
        var policy = PolishSpilledBesideSpeechOnTheCard();

        Assert.Equal(
            "Your graphics card is full, so dictation may be slower until you close games or video apps.",
            EnginePolishPresentation.GraphicsMemoryNotice(policy, "Cohere Large"));
        for (var take = 0; take < 3; take++)
        {
            policy.CardTake(Model, Clip * 10, Clip, TimeSpan.FromSeconds(1), Clip);
        }

        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Placement);
    }

    [Fact]
    public void PolishGoingIdleOnAFullCardNeitherTakesTheWordsAwayNorSaysThemAgain()
    {
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);
        var said = new List<string?>();

        // The status line's own rule: a sentence is said when it differs from the last one.
        void Read(bool loaded, GraphicsMemoryReading? reading)
        {
            policy.PolishReading("eg-1", loaded, reading, PolishNeed, PolishNeed);
            var sentence = EnginePolishPresentation.GraphicsMemoryNotice(policy, "Cohere Large");
            if (said.Count == 0 || said[^1] != sentence)
            {
                said.Add(sentence);
            }
        }

        Read(loaded: true, PolishSpilled(2000 * MiB));
        Read(loaded: false, Free(2000 * MiB) with { PolishInPcMemoryBytes = 30 * MiB });
        Read(loaded: false, reading: null);
        Read(loaded: true, PolishSpilled(2000 * MiB));
        Assert.NotNull(Assert.Single(said));

        // Asleep, and the card has room again.
        Read(loaded: false, Free(7000 * MiB));
        Assert.Null(said[^1]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("eg-1-mini")]
    public void PolishSwitchedOffOrChangedTakesItsWordsAwayAtOnce(string? next)
    {
        var policy = PolishSpilledBesideSpeechOnTheCard();

        policy.PolishReading(next, loaded: false, reading: null, needBytes: null, mostBytes: null);

        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Shown);
    }

    [Fact]
    public void ACardTooSmallForPolishAloneNamesPolishAndNotTheSpeechModel()
    {
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);
        var reading = new GraphicsMemoryReading(4096 * MiB, 600 * MiB, 0, 20 * MiB, 900 * MiB);
        policy.Reading(Model, reading, Need);

        policy.PolishReading("eg-1", loaded: true, reading, 4837 * MiB, 4837 * MiB);

        Assert.Equal(
            "Your graphics card has too little memory for AI polish, so dictation may be slower.",
            EnginePolishPresentation.GraphicsMemoryNotice(policy, "Cohere Large"));
    }

    [Fact]
    public void APolishSpillWhereOnlyTheLoadedSizesFitIsAskedAboutAgainWithTheMost()
    {
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);
        void Read(long available) => policy.PolishReading(
            "eg-1", loaded: true, PolishSpilled(available), PolishNeed, PolishMost);

        Read(PolishNeed + GraphicsMemoryNeeds.MarginBytes);
        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Shown);

        // Gone idle on the same card: the words stay, or they would be said again at every wake-up.
        policy.PolishReading(
            "eg-1", loaded: false, Free(PolishNeed + GraphicsMemoryNeeds.MarginBytes), PolishNeed, PolishMost);
        Assert.Equal(GraphicsMemoryPlacement.CardButShort, policy.Shown);

        // Room for the most, and the model has not moved back yet: nothing is short.
        Read(PolishMost + GraphicsMemoryNeeds.MarginBytes);
        Assert.Equal(GraphicsMemoryPlacement.Card, policy.Shown);
    }

    /// <summary>
    /// A card preview's process counts as our own in a reading, so its size has to be part of what is asked
    /// for. This card has room for speech and polish, and not for the preview beside them (#557, #562).
    /// </summary>
    [Theory]
    [InlineData(false, GraphicsMemoryPlacement.Card)]
    [InlineData(true, GraphicsMemoryPlacement.CardButShort)]
    public void ACardPreviewsShareCanBeAllThatMakesSpeechOrPolishShort(
        bool previewOnCard, GraphicsMemoryPlacement shown)
    {
        var preview = GraphicsMemoryNeeds.Speech(FinalAsrEngine.Whisper, WhisperModelPack.PreviewSmall)!.Value;
        var need = GraphicsMemoryNeeds.Together(Need, PolishNeed, previewOnCard);
        Assert.Equal(Need + PolishNeed + (previewOnCard ? preview : 0), need);
        var available = Need + PolishNeed + GraphicsMemoryNeeds.MarginBytes + preview - MiB;

        var speech = new GraphicsMemoryPolicy(TimeProvider.System);
        speech.Follow(Model);
        speech.Reading(Model, Spilled(available), need);
        Assert.Equal(shown, speech.Shown);

        var polish = new GraphicsMemoryPolicy(TimeProvider.System);
        polish.Follow(Model);
        polish.PolishReading("eg-1", loaded: true, PolishSpilled(available), need, need);
        Assert.Equal(shown, polish.Shown);
    }

    // Speech fits and stays in place; only the polish model is partly off the card.
    private static GraphicsMemoryPolicy PolishSpilledBesideSpeechOnTheCard()
    {
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);
        policy.Reading(Model, PolishSpilled(2000 * MiB), Need);
        policy.PolishReading("eg-1", loaded: true, PolishSpilled(2000 * MiB), PolishNeed, PolishNeed);
        return policy;
    }

    private static GraphicsMemoryReading PolishSpilled(long bytes) =>
        Free(bytes) with { PolishInPcMemoryBytes = 900 * MiB };

    // A speech process on the card keeps a few MiB of the PC's memory there.
    private static GraphicsMemoryReading Free(long bytes) => new(8000 * MiB, (8000 * MiB) - bytes, 0, 20 * MiB);

    private static GraphicsMemoryReading Spilled(long bytes) =>
        Free(bytes) with { SpeechInPcMemoryBytes = 1000 * MiB };

    private static GraphicsMemoryPolicy Short()
    {
        var policy = new GraphicsMemoryPolicy(TimeProvider.System);
        policy.Follow(Model);
        policy.Reading(Model, Spilled(0), Need);
        return policy;
    }
}
