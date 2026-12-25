using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Services.Runtime;
using Xunit;

namespace EnviousWispr.Architecture.Tests;

public sealed class GraphicsSpeechCheckTests
{
    private static readonly KnownSpeech Speech = KnownSpeech.Load();

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan QuickEnough = TimeSpan.FromMilliseconds(150);

    // For the cases that do not ask about speed: no pause of a busy build machine reaches it.
    private static readonly TimeSpan NoLimit = TimeSpan.FromMinutes(1);

    [Fact]
    public void TheShippedClipIsElevenSecondsOfSpeech() =>
        Assert.Equal(11 * 16_000, Speech.Audio.Samples.Length);

    [Theory]
    [InlineData("and so my fellow americans ask not what your country can do for you ask what you can do for your country", true)]
    [InlineData("And so, my fellow American: ask not what your country can do for you; ask what you could do for your country!", true)]
    [InlineData("And so my fellow Americans.", false)]
    [InlineData("the the the the the the the the the the the the the the the the the the the the the the", false)]
    [InlineData("", false)]
    public void WordsAreComparedWithoutCapitalsOrPunctuation(string heard, bool same) =>
        Assert.Equal(same, GraphicsSpeechCheck.SaysTheSame(heard, Speech.Words));

    [Fact]
    public async Task ACardThatHearsRightAndSoonPasses() =>
        Assert.Equal(GraphicsCheckResult.Passed, await CheckAsync(new Engine(Speech.Words)));

    [Fact]
    public async Task WrongWordsFail() =>
        Assert.Equal(GraphicsCheckResult.WrongWords, await CheckAsync(new Engine("something else entirely")));

    [Fact]
    public async Task ASlowSecondRunFails() =>
        Assert.Equal(
            GraphicsCheckResult.TooSlow,
            await CheckAsync(new Engine(Speech.Words, secondRunDelay: TimeSpan.FromSeconds(30)), Limit));

    [Fact]
    public async Task AnEngineThatStopsFails() =>
        Assert.Equal(GraphicsCheckResult.Failed, await CheckAsync(new Engine(Speech.Words, crashes: true)));

    [Fact]
    public async Task ACardThatQuietlyRanSomewhereElseFails() =>
        Assert.Equal(GraphicsCheckResult.Failed, await CheckAsync(new Engine(Speech.Words, fellBack: true)));

    [Fact]
    public async Task ClosingTheAppIsNotAVerdict()
    {
        using var closing = new CancellationTokenSource();
        await closing.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GraphicsSpeechCheck.RunAsync(
            new Engine(Speech.Words), Speech, Limit, closing.Token));
    }

    [Fact]
    public async Task ABadCardIsLeftForTheProcessorWithoutTimingIt()
    {
        var processorStarted = false;

        var verdict = await SpeechWarmUp.RunAsync(
            Speech,
            QuickEnough,
            Limit,
            () => new Engine(Speech.Words, crashes: true),
            () =>
            {
                processorStarted = true;
                return new Engine(Speech.Words);
            },
            CancellationToken.None);

        Assert.Equal(new SpeechWarmUpVerdict(RuntimeProviderKind.Cpu, GraphicsCheckResult.Failed), verdict);
        Assert.False(processorStarted);
    }

    [Theory]
    [InlineData(0, 60_000, RuntimeProviderKind.Vulkan, false)]
    [InlineData(300, 150, RuntimeProviderKind.Cpu, true)]
    public async Task OnlyASlowCardIsRacedAgainstTheProcessor(
        int cardDelay, int quickEnough, RuntimeProviderKind used, bool raced)
    {
        var processorStarted = false;

        var verdict = await SpeechWarmUp.RunAsync(
            Speech,
            TimeSpan.FromMilliseconds(quickEnough),
            NoLimit,
            () => new Engine(Speech.Words, secondRunDelay: TimeSpan.FromMilliseconds(cardDelay)),
            () =>
            {
                processorStarted = true;
                return new Engine(Speech.Words);
            },
            CancellationToken.None,
            // The fake processor takes no time: a held-up run of it must not hand the slow card the race.
            cardMustTakeUnder: 0.01);

        Assert.Equal(new SpeechWarmUpVerdict(used, GraphicsCheckResult.Passed, raced), verdict with { ProcessorTime = null });
        Assert.Equal(raced, processorStarted);

        // A race also answers how long the processor took, which a card short on memory is held against (#549).
        Assert.Equal(raced, verdict.ProcessorTime is not null);
    }

    [Fact]
    public void TheVerdictIsRememberedAfterARestartUntilSomethingChanges()
    {
        var directory = Directory.CreateTempSubdirectory("ew-graphics-check").FullName;
        try
        {
            var path = Path.Combine(directory, "speech-warmup.json");
            new SpeechWarmUpLedger(path).Record("model", "app|driver", RuntimeProviderKind.Cpu);

            var restarted = new SpeechWarmUpLedger(path);

            Assert.Equal(RuntimeProviderKind.Cpu, restarted.ProviderFor("model", "app|driver"));
            Assert.Null(restarted.ProviderFor("model", "app|newer driver"));
            Assert.Null(restarted.ProviderFor("another model", "app|driver"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ACheckThatNeverEndedCountsAsAFailedCard()
    {
        var directory = Directory.CreateTempSubdirectory("ew-graphics-check").FullName;
        try
        {
            var path = Path.Combine(directory, "speech-warmup.json");
            var frozen = new SpeechWarmUpLedger(path);
            frozen.Begin("model", "app|driver");
            Assert.Null(frozen.ProviderFor("model", "app|driver"));
            Assert.False(frozen.TakeUnfinished("model", "app|driver"));

            var restarted = new SpeechWarmUpLedger(path);

            Assert.True(restarted.TakeUnfinished("model", "app|driver"));
            Assert.False(restarted.TakeUnfinished("model", "app|driver"));
            Assert.Equal(RuntimeProviderKind.Cpu, restarted.ProviderFor("model", "app|driver"));
            Assert.Null(restarted.ProviderFor("model", "app|newer driver"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ACheckGivenUpByClosingTheAppRunsAgain()
    {
        var directory = Directory.CreateTempSubdirectory("ew-graphics-check").FullName;
        try
        {
            var path = Path.Combine(directory, "speech-warmup.json");
            var closing = new SpeechWarmUpLedger(path);
            closing.Begin("model", "app|driver");
            closing.Abandon();

            var restarted = new SpeechWarmUpLedger(path);

            Assert.False(restarted.TakeUnfinished("model", "app|driver"));
            Assert.Null(restarted.ProviderFor("model", "app|driver"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void OneFailedTakeDoesNotCostTheCardAndTheSecondDoes()
    {
        var directory = Directory.CreateTempSubdirectory("ew-graphics-check").FullName;
        try
        {
            var path = Path.Combine(directory, "speech-warmup.json");
            var first = new SpeechWarmUpLedger(path);
            first.Record("model", "app|driver", RuntimeProviderKind.Vulkan);
            first.RecordCardFailure("model", "app|driver");
            first.RecordCardFailure("model", "app|driver");
            Assert.Equal(RuntimeProviderKind.Cpu, first.ProviderFor("model", "app|driver"));

            // The next run checks the card again, and it passes.
            var second = new SpeechWarmUpLedger(path);
            Assert.Null(second.ProviderFor("model", "app|driver"));
            second.Begin("model", "app|driver");
            second.Record("model", "app|driver", RuntimeProviderKind.Vulkan);
            Assert.Equal(RuntimeProviderKind.Vulkan, second.ProviderFor("model", "app|driver"));

            // A check that passed is not repeated at the next start.
            var third = new SpeechWarmUpLedger(path);
            Assert.Equal(RuntimeProviderKind.Vulkan, third.ProviderFor("model", "app|driver"));

            third.RecordCardFailure("model", "app|driver");

            Assert.Equal(RuntimeProviderKind.Cpu, new SpeechWarmUpLedger(path).ProviderFor("model", "app|driver"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ACheckGivenUpLeavesWhatWasThereBefore()
    {
        var directory = Directory.CreateTempSubdirectory("ew-graphics-check").FullName;
        try
        {
            var path = Path.Combine(directory, "speech-warmup.json");
            var first = new SpeechWarmUpLedger(path);
            first.Record("model", "app|driver", RuntimeProviderKind.Vulkan);
            first.RecordCardFailure("model", "app|driver");

            var second = new SpeechWarmUpLedger(path);
            second.Begin("model", "app|driver");
            second.Abandon();

            // Still to be checked again, still one failure behind it, and not counted as unfinished.
            var third = new SpeechWarmUpLedger(path);
            Assert.False(third.TakeUnfinished("model", "app|driver"));
            Assert.Null(third.ProviderFor("model", "app|driver"));
            third.RecordCardFailure("model", "app|driver");
            Assert.Equal(RuntimeProviderKind.Cpu, new SpeechWarmUpLedger(path).ProviderFor("model", "app|driver"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ACheckRunsOnlyWhileNothingWantsTheSpeechEngine()
    {
        var quick = new SpeechWarmUpVerdict(RuntimeProviderKind.Vulkan, GraphicsCheckResult.Passed);
        var raced = quick with { Raced = true };
        using var stop = new CancellationTokenSource();

        var free = await SpeechWarmUp.RunWhileFreeAsync(
            _ => Task.FromResult(raced), () => false, stop, CancellationToken.None);
        Assert.Equal(raced, free);

        var ran = false;
        var busy = await SpeechWarmUp.RunWhileFreeAsync(
            _ =>
            {
                ran = true;
                return Task.FromResult(raced);
            },
            () => true,
            stop,
            CancellationToken.None);
        Assert.Null(busy);
        Assert.False(ran);
    }

    [Fact]
    public async Task ACheckIsGivenUpWhenSpeechIsWantedOrAClickStopsIt()
    {
        var wanted = false;
        using var unclicked = new CancellationTokenSource();
        var interrupted = await SpeechWarmUp.RunWhileFreeAsync(
            async token =>
            {
                wanted = true;
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The check was not stopped.");
            },
            () => wanted,
            unclicked,
            CancellationToken.None);
        Assert.Null(interrupted);

        using var clicked = new CancellationTokenSource();
        var stopped = await SpeechWarmUp.RunWhileFreeAsync(
            async token =>
            {
                await clicked.CancelAsync();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The check was not stopped.");
            },
            () => false,
            clicked,
            CancellationToken.None);
        Assert.Null(stopped);
    }

    [Fact]
    public async Task ACardThatWasQuickKeepsItsAnswerThroughAnInterruption()
    {
        var quick = new SpeechWarmUpVerdict(RuntimeProviderKind.Vulkan, GraphicsCheckResult.Passed);
        var wanted = false;
        using var stop = new CancellationTokenSource();

        var verdict = await SpeechWarmUp.RunWhileFreeAsync(
            _ =>
            {
                wanted = true;
                return Task.FromResult(quick);
            },
            () => wanted,
            stop,
            CancellationToken.None);

        Assert.Equal(quick, verdict);
    }

    private static async Task<GraphicsCheckResult> CheckAsync(Engine engine, TimeSpan? limit = null) =>
        (await GraphicsSpeechCheck.RunAsync(engine, Speech, limit ?? NoLimit, CancellationToken.None)).Result;

    private sealed class Engine(
        string text,
        TimeSpan secondRunDelay = default,
        bool crashes = false,
        bool fellBack = false) : ITranscriptionEngine
    {
        private int _runs;

        public string EngineId => "fake";

        public async Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (crashes)
            {
                throw new TranscriptionEngineException(new AppError(
                    AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: true));
            }

            if (++_runs > 1)
            {
                await Task.Delay(secondRunDelay, cancellationToken);
            }

            return new Transcript(audio.SessionId, text, EngineId, [], UsedFallback: fellBack);
        }
    }
}
