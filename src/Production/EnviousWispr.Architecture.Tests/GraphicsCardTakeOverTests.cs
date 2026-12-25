using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

// A card that will not serve, with the processor behind it. The worker named here does not exist, which is
// the cheapest way to have the card's engine fail. Ref: #521.
public sealed class GraphicsCardTakeOverTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheTakeIsMadeAgainOnTheProcessorTheSameWayItWasAsked(bool background)
    {
        var processor = new Processor();
        await using var card = CardEngine().WithCpuFallbackFactory(() => processor);
        var audio = new CapturedAudio(
            DictationSessionId.Create(), new float[16000], 16000, 1, AudioCaptureOutcome.Completed);

        var transcript = background
            ? await card.TranscribePreAdmittedBackgroundAsync(audio)
            : await card.TranscribeAsync(audio);

        Assert.True(transcript.UsedFallback);
        Assert.Equal(background ? 1 : 0, processor.Background);
        Assert.Equal(background ? 0 : 1, processor.Foreground);
    }

    [Fact]
    public async Task NoSecondWorkerIsStartedOnACardThatHasAProcessorBehindIt()
    {
        await using var card = CardEngine().WithCpuFallbackFactory(() => new Processor());

        var recovery = await card.TryRecoverWorkerAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(WorkerRecoveryOutcome.NotSupported, recovery.Outcome);
    }

    [Fact]
    public void TheModelListSaysHowLongWhisperTakesOnEachRoute()
    {
        Assert.Equal("0.4 s", EnginePolishPresentation.WaitTimeText(FinalAsrEngine.Whisper, onGraphics: true));
        Assert.Equal("4.5 s", EnginePolishPresentation.WaitTimeText(FinalAsrEngine.Whisper, onGraphics: false));
    }

    [Fact]
    public void TheModelListSaysHowLongCohereTakesOnACardAfterAPause()
    {
        Assert.Equal("0.6 s", EnginePolishPresentation.WaitTimeText(FinalAsrEngine.CohereLarge, onGraphics: true));
        Assert.Equal("0.6 s", EnginePolishPresentation.WaitTimeText(FinalAsrEngine.CohereSmall, onGraphics: true));
    }

    private static RuntimeWorkerTranscriptionEngine CardEngine() => new(new RuntimeWorkerTranscriptionOptions(
        Path.Combine(AppContext.BaseDirectory, "no-such-worker.exe"),
        AppContext.BaseDirectory,
        RuntimeProviderKind.Vulkan,
        ParakeetModelPack.Quantized,
        IntraOpThreads: 1,
        Engine: FinalAsrEngine.Whisper));

    private sealed class Processor : IBackgroundTranscriptionEngine
    {
        public int Foreground { get; private set; }

        public int Background { get; private set; }

        public string EngineId => "processor";

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Foreground++;
            return Task.FromResult(new Transcript(audio.SessionId, "words", EngineId, []));
        }

        public Task<Transcript> TranscribePreAdmittedBackgroundAsync(
            CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Background++;
            return Task.FromResult(new Transcript(audio.SessionId, "words", EngineId, []));
        }
    }
}
