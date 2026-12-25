using EnviousWispr.ASR;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Architecture.Tests;

public sealed class FallbackTranscriptionEngineTests
{
    [Fact]
    public async Task RuntimeFailureRetriesSameAudioOnCpuAndStaysOnFallback()
    {
        var audio = Audio();
        var primary = new StubEngine(
            "primary",
            (_, _) => throw Failure());
        var fallback = new StubEngine(
            "fallback",
            (captured, _) => Task.FromResult(new Transcript(captured.SessionId, "local result", "fallback")));
        using var engine = new FallbackTranscriptionEngine(primary, () => fallback);

        var first = await engine.TranscribeAsync(audio);
        var second = await engine.TranscribeAsync(audio);

        Assert.True(first.UsedFallback);
        Assert.Equal(AppErrorCode.TranscriptionFailed, first.DegradedError?.Code);
        Assert.True(second.UsedFallback);
        Assert.Equal(1, primary.Calls);
        Assert.Equal(2, fallback.Calls);
        Assert.Same(audio, fallback.LastAudio);
    }

    [Fact]
    public async Task CancellationNeverActivatesFallback()
    {
        var fallbackCreated = false;
        var primary = new StubEngine(
            "primary",
            (_, cancellationToken) => Task.FromCanceled<Transcript>(cancellationToken));
        using var engine = new FallbackTranscriptionEngine(
            primary,
            () =>
            {
                fallbackCreated = true;
                return new StubEngine(
                    "fallback",
                    (audio, _) => Task.FromResult(new Transcript(audio.SessionId, string.Empty, "fallback")));
            });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => engine.TranscribeAsync(Audio(), cancellation.Token));
        Assert.False(fallbackCreated);
    }

    [Fact]
    public async Task ShortInputDoesNotActivateCpuFallbackOrChangeTheNextRequestProvider()
    {
        var refused = false;
        var fallbackCreated = false;
        var primary = new StubEngine("primary", (audio, token) =>
        {
            if (!refused)
            {
                refused = true;
                ParakeetTranscriptionEngine.ValidateInputLength(audio.Samples.Length, token);
            }

            return Task.FromResult(new Transcript(audio.SessionId, "primary result", "primary"));
        });
        using var engine = new FallbackTranscriptionEngine(primary, () =>
        {
            fallbackCreated = true;
            return new StubEngine("fallback", (audio, _) =>
                Task.FromResult(new Transcript(audio.SessionId, "fallback result", "fallback")));
        });

        var failure = await Assert.ThrowsAsync<TranscriptionEngineException>(() => engine.TranscribeAsync(Audio()));
        var result = await engine.TranscribeAsync(new CapturedAudio(
            DictationSessionId.Create(), new float[512], 16_000, 1));

        Assert.Equal(AppErrorCode.TranscriptionInputTooShort, failure.Error.Code);
        Assert.False(fallbackCreated);
        Assert.False(result.UsedFallback);
        Assert.Equal("primary", result.EngineId);
        Assert.Equal(2, primary.Calls);
    }

    [Theory]
    [InlineData(RuntimeProviderKind.DirectMl)]
    [InlineData(RuntimeProviderKind.Vulkan)]
    public void ParakeetRefusesAGraphicsCardBeforeLoadingModels(RuntimeProviderKind provider)
    {
        var failure = Assert.Throws<TranscriptionEngineException>(
            () => new ParakeetTranscriptionEngine(Options(provider)));

        Assert.Equal(AppErrorCode.RuntimeProviderIncompatible, failure.Error.Code);
    }

    private static CapturedAudio Audio() => new(
        DictationSessionId.Create(),
        new float[16],
        SampleRate: 16_000,
        Channels: 1);

    private static ParakeetEngineOptions Options(RuntimeProviderKind provider) => new(
        ModelDirectory: "unused",
        provider,
        ParakeetModelPack.Quantized,
        IntraOpThreads: 8);

    private static TranscriptionEngineException Failure(
        AppErrorCode code = AppErrorCode.TranscriptionFailed) => new(
        new AppError(code, AppErrorStage.FinalAsr, CanRetry: true));

    private sealed class StubEngine(
        string engineId,
        Func<CapturedAudio, CancellationToken, Task<Transcript>> transcribe) :
        ITranscriptionEngine,
        IDisposable
    {
        public string EngineId => engineId;

        public int Calls { get; private set; }

        public CapturedAudio? LastAudio { get; private set; }

        public Task<Transcript> TranscribeAsync(
            CapturedAudio audio,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            LastAudio = audio;
            return transcribe(audio, cancellationToken);
        }

        public void Dispose()
        {
        }
    }
}
