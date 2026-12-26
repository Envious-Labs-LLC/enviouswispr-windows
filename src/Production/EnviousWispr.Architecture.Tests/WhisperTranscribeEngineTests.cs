using EnviousWispr.ASR;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The Whisper engine on transcribe.cpp, without the native library or a model. Ref: #547.</summary>
public sealed class WhisperTranscribeEngineTests : IDisposable
{
    private const int Ok = 0;
    private const int Aborted = 13;
    private const int OutputRepetition = 19;

    private readonly string _model = Path.GetTempFileName();

    public WhisperTranscribeEngineTests() => File.WriteAllBytes(_model, [1]);

    public void Dispose() => File.Delete(_model);

    [Fact]
    public void AMissingModelIsATypedUnavailableErrorBeforeTheLibraryIsLoaded()
    {
        var exception = Assert.Throws<TranscriptionEngineException>(() =>
            new WhisperTranscribeEngine(new WhisperEngineOptions(
                Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.bin"),
                RuntimeProviderKind.Cpu,
                WhisperModelPack.Quantized,
                ThreadCount: 2)));

        Assert.Equal(AppErrorCode.ModelPackUnavailable, exception.Error.Code);
    }

    [Fact]
    public async Task TheSessionIsKeptAfterATake()
    {
        var model = new FakeModel(_ => Run("Hello."));
        using var engine = Engine(model);

        var first = await engine.TranscribeAsync(Take());
        var second = await engine.TranscribeAsync(Take());

        Assert.Equal("Hello.", first.Text);
        Assert.Equal("Hello.", second.Text);
        Assert.Single(model.Sessions);
        Assert.False(model.Sessions[0].Disposed);
    }

    [Theory]
    [InlineData(Aborted)]
    [InlineData(5)]
    public async Task ASessionWhoseRunDidNotFinishIsThrownAwayAndTheModelStays(int status)
    {
        var runs = 0;
        var model = new FakeModel(_ => ++runs == 1 ? new WhisperRun(status, [], [], []) : Run("Again."));
        using var engine = Engine(model);

        await Assert.ThrowsAnyAsync<Exception>(() => engine.TranscribeAsync(Take()));
        var next = await engine.TranscribeAsync(Take());

        Assert.Equal("Again.", next.Text);
        Assert.Equal(2, model.Sessions.Count);
        Assert.True(model.Sessions[0].Disposed);
        Assert.False(model.Disposed);
    }

    [Fact]
    public async Task ATakeCancelledWhileItRunsIsNotDeliveredAndItsSessionIsThrownAway()
    {
        using var cancel = new CancellationTokenSource();
        var model = new FakeModel(_ =>
        {
            cancel.Cancel();
            return Run("Too late.");
        });
        using var engine = Engine(model);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.TranscribeAsync(Take(), cancel.Token));

        Assert.True(model.Sessions[0].Disposed);
    }

    [Fact]
    public async Task ALibraryFailureDuringATakeIsATranscriptionFailure()
    {
        var model = new FakeModel(_ => throw new TranscribeLibraryException("gone"));
        using var engine = Engine(model);

        var failure = await Assert.ThrowsAsync<TranscriptionEngineException>(() => engine.TranscribeAsync(Take()));

        Assert.Equal(AppErrorCode.TranscriptionFailed, failure.Error.Code);
        Assert.True(model.Sessions[0].Disposed);
    }

    // The app remakes a card take on the processor for this code (RuntimeWorkerTranscriptionEngine), and a
    // second engine in the same process takes it only when it is marked retryable.
    [Fact]
    public async Task AnErrorStatusFromARunIsATranscriptionFailureTheProcessorMayTake()
    {
        var model = new FakeModel(_ => new WhisperRun(5, [], [], []));
        using var engine = Engine(model);

        var failure = await Assert.ThrowsAsync<TranscriptionEngineException>(() => engine.TranscribeAsync(Take()));

        Assert.Equal(AppErrorCode.TranscriptionFailed, failure.Error.Code);
        Assert.True(failure.Error.CanRetry);
    }

    [Fact]
    public async Task AStuckRepeatDeliversItsTextMarkedAsCutShort()
    {
        var model = new FakeModel(_ => Run("So so so.") with { Status = OutputRepetition });
        using var engine = Engine(model);

        var transcript = await engine.TranscribeAsync(Take());

        Assert.Equal("So so so.", transcript.Text);
        Assert.True(transcript.CutShort);
    }

    [Fact]
    public void ACardEngineThatLandsOnTheProcessorIsRefusedAndFreesTheModel()
    {
        var model = new FakeModel(_ => Run("never")) { Backend = "CPU" };

        var failure = Assert.Throws<TranscriptionEngineException>(() => Engine(model, RuntimeProviderKind.Vulkan));

        Assert.Equal(AppErrorCode.RuntimeProviderUnavailable, failure.Error.Code);
        Assert.True(model.Disposed);
        Assert.Empty(model.Sessions);
    }

    [Fact]
    public void ACardEngineOnTheCardLoads()
    {
        var model = new FakeModel(_ => Run("ok")) { Backend = "Vulkan0" };

        using var engine = Engine(model, RuntimeProviderKind.Vulkan);

        Assert.Equal($"{WhisperModelIds.Final}:vulkan", engine.EngineId);
    }

    [Fact]
    public void WindowScoresGoToSegmentsByCountNotByTime()
    {
        // The second window starts before the first one's last segment ends.
        var scores = WhisperTranscribeEngine.NoSpeechPerSegment(3, [new(0.9f, 2), new(0.1f, 1)]);

        Assert.Equal([0.9f, 0.9f, 0.1f], scores);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void CountsThatDoNotAddUpScoreNothing(int segments)
    {
        var scores = WhisperTranscribeEngine.NoSpeechPerSegment(segments, [new(0.9f, 2), new(0.9f, 1)]);

        Assert.All(scores, score => Assert.Equal(0f, score));
    }

    [Theory]
    [InlineData(0.01f, 0.95f, "Hello")]
    [InlineData(0.95f, 0.01f, "Hello...")]
    public async Task ASegmentIsJudgedByItsOwnWindowsScore(float first, float second, string text)
    {
        var model = new FakeModel(_ => new WhisperRun(
            Ok,
            [Segment(" Hello", 0, 1), Segment("...", 1, 2)],
            [],
            [new(first, 1), new(second, 1)]));
        using var engine = Engine(model);

        Assert.Equal(text, (await engine.TranscribeAsync(Take())).Text);
    }

    [Fact]
    public async Task AutomaticLanguageLetsTheModelPickAndReportsHowSureItWas()
    {
        var model = new FakeModel(_ => Run("Guten Tag.") with { DetectedLanguage = "de", LanguageLogProbability = MathF.Log(0.75f) });
        using var engine = Engine(model);

        var transcript = await engine.TranscribeAsync(Take());

        Assert.Null(model.Sessions[0].Language);
        Assert.Equal("de", transcript.DetectedLanguage);
        Assert.Equal("auto", transcript.RecognitionLanguage);
        Assert.Equal(0.75, transcript.DetectedLanguageConfidence!.Value, 3);
    }

    [Fact]
    public async Task AQuietTakeClaimsNoConfidence()
    {
        var model = new FakeModel(_ => Run("Thank you.") with { DetectedLanguage = "en", LanguageLogProbability = -0.1f });
        using var engine = Engine(model);

        var transcript = await engine.TranscribeAsync(Take(level: 0.00001f));

        Assert.Equal("en", transcript.DetectedLanguage);
        Assert.Null(transcript.DetectedLanguageConfidence);
    }

    [Fact]
    public async Task ASetLanguageIsPassedOnAndClaimsNoConfidence()
    {
        var model = new FakeModel(_ => Run("Guten Tag."));
        using var engine = Engine(model);

        var transcript = await engine.TranscribeAsync(Take(), " DE ");

        Assert.Equal("de", model.Sessions[0].Language);
        Assert.Equal("de", transcript.DetectedLanguage);
        Assert.Null(transcript.DetectedLanguageConfidence);
    }

    [Theory]
    [InlineData(WhisperModelPack.PreviewSmall, "zh")]
    [InlineData(WhisperModelPack.Quantized, "yue")]
    public async Task OnlyTheSmallModelIsAskedForChineseWhenCantoneseIsSet(WhisperModelPack pack, string asked)
    {
        var model = new FakeModel(_ => Run("Hello."));
        using var engine = Engine(model, pack: pack);

        var transcript = await engine.TranscribeAsync(Take(), "yue");

        Assert.Equal(asked, model.Sessions[0].Language);
        Assert.Equal("yue", transcript.RecognitionLanguage);
        Assert.Equal("yue", transcript.DetectedLanguage);
    }

    [Fact]
    public async Task ProgressReachesTheCaller()
    {
        var model = new FakeModel(_ => Run("Hello."));
        using var engine = Engine(model);
        var stages = new List<(string Stage, double? Fraction)>();

        await engine.TranscribeAsync(Take(), "en", (stage, fraction) => stages.Add((stage, fraction)));

        Assert.Equal([("EncoderStarted", null), ("DecodeProgress", 0.5), ("DecodeProgress", 1.0)], stages);
    }

    [Fact]
    public async Task WithoutACallerTheSessionIsGivenNothingToReportTo()
    {
        var model = new FakeModel(_ => Run("Hello."));
        using var engine = Engine(model);

        await engine.TranscribeAsync(Take());

        Assert.False(model.Sessions[0].WasGivenProgress);
    }

    [Fact]
    public async Task WordTimesAreAskedForOnlyWhenWantedAndKeptWordByWord()
    {
        var model = new FakeModel(_ => new WhisperRun(
            Ok,
            [Segment(" one two", 0, 1), Segment(" three", 1, 2)],
            [
                new(" one", TimeSpan.FromSeconds(0.1), TimeSpan.FromSeconds(0.4), 0),
                new(" two", TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(0.9), 0),
            ],
            [new(0f, 2)]));
        using var engine = Engine(model);

        var dictation = await engine.TranscribeAsync(Take());
        Assert.False(model.Sessions[0].WordTimes);
        Assert.Empty(dictation.TokenTimings!);

        var file = await engine.TranscribeAsync(Take() with { WantsWordTimes = true });

        Assert.True(model.Sessions[0].WordTimes);
        // The second segment's words were not placed, so it keeps one entry with an estimated end.
        Assert.Equal(
            [
                new TranscriptTokenTiming(" one", TimeSpan.FromSeconds(0.1), TimeSpan.FromSeconds(0.4), EndMeasured: true),
                new TranscriptTokenTiming(" two", TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(0.9), EndMeasured: true),
                new TranscriptTokenTiming("three", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)),
            ],
            file.TokenTimings);
    }

    [Fact]
    public async Task TheSmallModelNeverAsksForWordTimes()
    {
        var model = new FakeModel(_ => Run("Hello."));
        using var engine = Engine(model, pack: WhisperModelPack.PreviewSmall);

        var transcript = await engine.TranscribeAsync(Take() with { WantsWordTimes = true });

        Assert.False(model.Sessions[0].WordTimes);
        Assert.False(Assert.Single(transcript.TokenTimings!).EndMeasured);
    }

    [Fact]
    public async Task ClosingStopsARunningTakeAndThenFreesTheSessionAndModel()
    {
        using var started = new ManualResetEventSlim();
        var model = new FakeModel(token =>
        {
            started.Set();
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            return new WhisperRun(token.IsCancellationRequested ? Aborted : Ok, [], [], []);
        });
        var engine = Engine(model);
        var take = engine.TranscribeAsync(Take());
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        engine.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => take);
        Assert.True(model.Sessions[0].Disposed);
        Assert.True(model.Disposed);
    }

    // Ref: #640. The first reading marks the first two seconds of an eight second take.
    [Theory]
    [InlineData("Hello.", null, "Hello there, how are you today?", "Hello there, how are you today?")]
    [InlineData("Hello.", null, "Hullo.", "Hello.")]
    [InlineData("Hello.", null, "Hello and so it goes and so it goes and so it goes", "Hello.")]
    [InlineData("Go go go go.", null, "Go go go go go.", "Go go go go.")] // a loop grown longer
    [InlineData("Go go go go go.", null, "Hello hello hello hello goodbye goodbye goodbye goodbye.", "Go go go go go.")] // a further loop
    [InlineData("Hello.", "[INAUDIBLE]", "Hello there, how are you today?", "Hello there, how are you today?")] // a note covers nothing
    [InlineData("Hello.", null, "Hello, and I'm like, I'm like, not sure.", "Hello, and I'm like, I'm like, not sure.")] // ordinary speech
    public async Task ClearSoundWithNoWordOnItIsReadAgainAndOnlyAFullerReadingThatDoesNotLoopIsKept(
        string first,
        string? note,
        string second,
        string kept)
    {
        WhisperSegmentRow[] marked = note is null
            ? [Segment(first, 0, 2)]
            : [Segment(first, 0, 2), Segment(note, 2, 8)];
        var model = new FakeModel(
            _ => new WhisperRun(Ok, marked, [], [new(0f, marked.Length)], "de"),
            _ => Run(second));
        using var engine = Engine(model);

        var transcript = await engine.TranscribeAsync(LongTake());

        Assert.Equal(kept, transcript.Text);
        Assert.Equal("de", model.Sessions[0].AgainLanguage);
        Assert.Equal("de", transcript.DetectedLanguage);
        Assert.False(model.Sessions[0].Disposed);
    }

    [Theory]
    [InlineData(false, WhisperModelPack.Quantized, 8.0, 0)] // the time marks cover the sound
    [InlineData(true, WhisperModelPack.Quantized, 2.0, 0)] // word times wanted
    [InlineData(false, WhisperModelPack.PreviewSmall, 2.0, 0)] // the live preview
    [InlineData(false, WhisperModelPack.Quantized, 2.0, 16)] // the first reading was slow
    public async Task SomeTakesAreReadOnce(bool wordTimes, WhisperModelPack pack, double markedTo, int seconds)
    {
        var clock = new Deterministic.ManualClock();
        var model = new FakeModel(
            _ =>
            {
                clock.Advance(TimeSpan.FromSeconds(seconds));
                return new WhisperRun(Ok, [Segment("Hello.", 0, markedTo)], [], [new(0f, 1)]);
            },
            _ => Run("Hello there, how are you today?"));
        using var engine = Engine(model, pack: pack, clock: clock);

        var transcript = await engine.TranscribeAsync(LongTake() with { WantsWordTimes = wordTimes });

        Assert.Equal("Hello.", transcript.Text);
        Assert.Null(model.Sessions[0].AgainLanguage);
    }

    [Theory]
    [InlineData(true)] // it runs too long and is stopped
    [InlineData(false)] // the library fails
    public async Task ASecondReadingThatDoesNotFinishKeepsTheFirstWordsAndDropsTheSession(bool tooLong)
    {
        var clock = new Deterministic.ManualClock();
        var model = new FakeModel(
            _ => Run("Hello."),
            token =>
            {
                if (!tooLong)
                {
                    throw new TranscribeLibraryException("gone");
                }

                // Told to stop at its limit, and finished all the same: the words come too late.
                clock.Advance(TimeSpan.FromSeconds(16));
                Assert.True(token.IsCancellationRequested);
                return Run("Hello there, how are you today?");
            });
        using var engine = Engine(model, clock: clock);

        var transcript = await engine.TranscribeAsync(LongTake(), "en");

        Assert.Equal("Hello.", transcript.Text);
        Assert.True(model.Sessions[0].Disposed);
    }

    [Fact]
    public async Task ACancelDuringTheSecondReadingEndsTheTake()
    {
        using var cancel = new CancellationTokenSource();
        var model = new FakeModel(
            _ => Run("Hello."),
            token =>
            {
                cancel.Cancel();
                return new WhisperRun(token.IsCancellationRequested ? Aborted : Ok, [], [], []);
            });
        using var engine = Engine(model);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.TranscribeAsync(LongTake(), cancel.Token));

        Assert.True(model.Sessions[0].Disposed);
    }

    [Fact]
    public async Task ClosingStopsTheSecondReadingAndTheFirstWordsStillArrive()
    {
        using var started = new ManualResetEventSlim();
        var model = new FakeModel(
            _ => Run("Hello."),
            token =>
            {
                started.Set();
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                return Run("Hello there, how are you today?") with { Status = token.IsCancellationRequested ? Aborted : Ok };
            });
        var engine = Engine(model);
        var take = engine.TranscribeAsync(LongTake());
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        engine.Dispose();

        Assert.Equal("Hello.", (await take).Text);
        Assert.True(model.Disposed);
    }

    private WhisperTranscribeEngine Engine(
        FakeModel model,
        RuntimeProviderKind provider = RuntimeProviderKind.Cpu,
        WhisperModelPack pack = WhisperModelPack.Quantized,
        TimeProvider? clock = null) =>
        new(new WhisperEngineOptions(_model, provider, pack, ThreadCount: 2), _ => model, clock);

    // Eight seconds of sound between two quiet ends, so there is a level to call it clear against.
    private static CapturedAudio LongTake()
    {
        var samples = new float[128_000];
        for (var index = 0; index < samples.Length; index++)
        {
            var level = index is < 8_000 or >= 120_000 ? 0.001f : 0.2f;
            samples[index] = index % 80 < 40 ? level : -level;
        }

        return new CapturedAudio(DictationSessionId.Create(), samples, 16_000, Channels: 1);
    }

    private static CapturedAudio Take(float level = 0.2f)
    {
        var samples = new float[32_000];
        for (var index = 0; index < samples.Length; index++)
        {
            samples[index] = index % 80 < 40 ? level : -level;
        }

        return new CapturedAudio(DictationSessionId.Create(), samples, 16_000, Channels: 1);
    }

    private static WhisperSegmentRow Segment(string text, double start, double end) =>
        new(text, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end));

    private static WhisperRun Run(string text) => new(Ok, [Segment(text, 0, 2)], [], [new(0f, 1)]);

    private sealed class FakeModel(
        Func<CancellationToken, WhisperRun> run,
        Func<CancellationToken, WhisperRun>? again = null) : IWhisperModel
    {
        public string Backend { get; init; } = "CPU";

        public List<FakeSession> Sessions { get; } = [];

        public bool Disposed { get; private set; }

        public IWhisperSession OpenSession()
        {
            var session = new FakeSession(run, again);
            Sessions.Add(session);
            return session;
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeSession(
        Func<CancellationToken, WhisperRun> run,
        Func<CancellationToken, WhisperRun>? again) : IWhisperSession
    {
        public string? AgainLanguage { get; private set; }

        public string? Language { get; private set; }

        public bool WordTimes { get; private set; }

        public bool WasGivenProgress { get; private set; }

        public bool Disposed { get; private set; }

        public WhisperRun Run(
            float[] samples,
            string? language,
            bool wordTimes,
            Action<double>? onProgress,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Language = language;
            WordTimes = wordTimes;
            WasGivenProgress = onProgress is not null;
            onProgress?.Invoke(0.5);
            onProgress?.Invoke(1.0);
            return run(cancellationToken);
        }

        public WhisperRun RunWithoutTimeMarks(float[] samples, string? language, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            AgainLanguage = language;
            return Assert.IsType<Func<CancellationToken, WhisperRun>>(again)(cancellationToken);
        }

        public void Dispose() => Disposed = true;
    }
}
