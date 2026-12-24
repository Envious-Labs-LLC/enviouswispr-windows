using EnviousWispr.ASR;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;
using EnviousWispr.ModelDelivery;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The Cohere engine without its native library or model. Ref: #519.</summary>
public sealed class CohereEngineTests : IDisposable
{
    private readonly string _model = Path.GetTempFileName();

    public CohereEngineTests() => File.WriteAllBytes(_model, [1]);

    public void Dispose() => File.Delete(_model);

    [Theory]
    [InlineData("fr", "fr")]
    [InlineData(" FR ", "fr")]
    [InlineData("zh", "zh")]
    [InlineData("auto", null)]
    [InlineData("hi", null)]
    [InlineData(null, null)]
    public void AHintIsSentOnlyForOneOfTheFourteenLanguages(string? language, string? hint)
    {
        Assert.Equal(14, CohereLanguages.Codes.Count);
        Assert.Equal(hint, CohereLanguages.HintFor(language));
    }

    [Theory]
    [InlineData(CohereModelIds.Large)]
    [InlineData(CohereModelIds.Small)]
    public void DigitalSilenceGivesTheModelNothing(string modelId)
    {
        Assert.Empty(CohereTranscriptionEngine.PrepareSamples(new float[32_000], modelId));
        Assert.Empty(CohereTranscriptionEngine.PrepareSamples([], modelId));
    }

    [Theory]
    [InlineData(1, 152)]
    [InlineData(5, 248)]
    [InlineData(30, 848)]
    public void TheOutputCapFollowsTheTakeLength(int seconds, int tokens)
    {
        Assert.Equal(tokens, TranscribeSession.OutputCap(seconds * 16_000));
    }

    [Fact]
    public void OnlySmallLosesTheExactZerosAtTheEnds()
    {
        var samples = new float[48_000];
        samples[16_000] = 0.5f;
        samples[39_999] = -0.5f;

        var small = CohereTranscriptionEngine.PrepareSamples(samples, CohereModelIds.Small);
        var large = CohereTranscriptionEngine.PrepareSamples(samples, CohereModelIds.Large);

        Assert.Equal(24_000, small.Length);
        Assert.Equal(0.5f, small[0]);
        Assert.Equal(-0.5f, small[^1]);
        Assert.Equal(samples, large);
    }

    [Fact]
    public void AShortTakeIsPaddedToOneSecond()
    {
        var prepared = CohereTranscriptionEngine.PrepareSamples([0.25f, 0.5f], CohereModelIds.Large);

        Assert.Equal(16_000, prepared.Length);
        Assert.Equal(0.5f, prepared[1]);
        Assert.Equal(0f, prepared[2]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(18)]
    [InlineData(19)]
    public async Task TextThatWasCutShortIsStillTheResult(int status)
    {
        using var engine = Engine(new TranscribeRun(status, " words "), out _);

        var transcript = await engine.TranscribeAsync(Audio(), "fr");

        Assert.Equal("words", transcript.Text);
        Assert.Equal("fr", transcript.RecognitionLanguage);
        Assert.Null(transcript.DetectedLanguage);
        Assert.Null(transcript.DegradedError);
    }

    [Fact]
    public async Task AFailedRunIsAnErrorAndAnAbortedOneACancellation()
    {
        using var failed = Engine(new TranscribeRun(7, string.Empty), out _);
        using var aborted = Engine(new TranscribeRun(13, string.Empty), out _);

        var error = await Assert.ThrowsAsync<TranscriptionEngineException>(() => failed.TranscribeAsync(Audio()));
        Assert.Equal(AppErrorCode.TranscriptionFailed, error.Error.Code);
        Assert.True(error.Error.CanRetry);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => aborted.TranscribeAsync(Audio()));
    }

    [Fact]
    public async Task SilenceNeverReachesTheLibrary()
    {
        using var engine = Engine(new TranscribeRun(0, "invented"), out var session);

        var transcript = await engine.TranscribeAsync(Audio(new float[16_000]));

        Assert.Equal(string.Empty, transcript.Text);
        Assert.Equal(0, session.Runs);
    }

    [Fact]
    public void ACardThatCannotLoadFallsBackToTheSameSizeOnTheProcessor()
    {
        var loaded = new List<CohereEngineOptions>();
        var factory = new CohereEngineFactory(options => new CohereTranscriptionEngine(
            options,
            attempt =>
            {
                loaded.Add(attempt);
                return attempt.Provider == RuntimeProviderKind.Vulkan
                    ? throw new TranscribeLibraryException("no card")
                    : new FakeSession(new TranscribeRun(0, "words"));
            }));
        var primary = Options(RuntimeProviderKind.Vulkan);

        var creation = factory.Create(primary, primary with { Provider = RuntimeProviderKind.Cpu });

        Assert.True(creation.UsedFallback);
        Assert.Equal(AppErrorCode.RuntimeProviderUnavailable, creation.DegradedError?.Code);
        Assert.Equal($"{CohereModelIds.Small}:cpu", creation.Engine.EngineId);
        Assert.All(loaded, options => Assert.Equal(_model, options.ModelPath));
        ((IDisposable)creation.Engine).Dispose();
    }

    [Theory]
    [InlineData("CohereLarge", CohereModelIds.Large)]
    [InlineData("coheresmall", CohereModelIds.Small)]
    [InlineData("Whisper", null)]
    [InlineData("parakeet", null)]
    public void TheWorkerReadsItsTwoNames(string engine, string? modelId) =>
        Assert.Equal(modelId, CohereWorkerEngine.ModelIdFor(engine));

    [Theory]
    [InlineData(CohereModelIds.Large)]
    [InlineData(CohereModelIds.Small)]
    public void TheManifestNamesTheFileTheEngineLoads(string modelId)
    {
        var loaded = BundledModelManifests.Load(modelId, new ModelManifestVerifier(new Dictionary<string, string>()));

        Assert.True(loaded.Succeeded, loaded.Status.ToString());
        Assert.Equal(CohereModelIds.FileName(modelId), Assert.Single(loaded.Manifest!.Payload.Files).RelativePath);
    }

    private CohereEngineOptions Options(RuntimeProviderKind provider) =>
        new(_model, CohereModelIds.Small, provider, ThreadCount: 4, LibraryDirectory: "unused");

    [Fact]
    public async Task ClosingDuringATakeStopsItAndFreesOnlyAfterItReturns()
    {
        var limit = TimeSpan.FromSeconds(10);
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var session = new FakeSession(new TranscribeRun(TranscribeStatus.Aborted, string.Empty));
        var engine = new CohereTranscriptionEngine(
            new CohereEngineOptions(_model, CohereModelIds.Large, RuntimeProviderKind.Cpu, 1, "unused"),
            _ => session);
        var stopAsked = false;
        session.OnRun = stop =>
        {
            entered.Set();
            stopAsked = stop.WaitHandle.WaitOne(limit);
            finish.Wait(limit, CancellationToken.None);
        };

        // Exact silence never reaches the model, so the take carries a sound.
        var take = engine.TranscribeAsync(Audio(Enumerable.Repeat(0.1f, 16_000).ToArray()));
        Assert.True(entered.Wait(limit));
        var closing = Task.Run(engine.Dispose);

        // The take is still inside the library: the model must still be there.
        await Assert.ThrowsAsync<TimeoutException>(() => closing.WaitAsync(TimeSpan.FromMilliseconds(200)));
        Assert.False(session.Freed);
        finish.Set();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => take.WaitAsync(limit));
        await closing.WaitAsync(limit);
        Assert.True(stopAsked);
        Assert.True(session.Freed);
    }

    private CohereTranscriptionEngine Engine(TranscribeRun run, out FakeSession session)
    {
        var fake = new FakeSession(run);
        session = fake;
        return new CohereTranscriptionEngine(Options(RuntimeProviderKind.Cpu), _ => fake);
    }

    private static CapturedAudio Audio(float[]? samples = null) => new(
        new DictationSessionId(Guid.NewGuid()),
        samples ?? Enumerable.Repeat(0.1f, 16_000).ToArray(),
        16_000,
        Channels: 1);

    private sealed class FakeSession(TranscribeRun run) : ITranscribeSession
    {
        public int Runs { get; private set; }

        public bool Freed { get; private set; }

        public Action<CancellationToken>? OnRun { get; set; }

        public TranscribeRun Run(float[] samples, string? language, Action<double>? onProgress, CancellationToken cancellationToken)
        {
            Runs++;
            OnRun?.Invoke(cancellationToken);
            return run;
        }

        public void Dispose() => Freed = true;
    }
}
