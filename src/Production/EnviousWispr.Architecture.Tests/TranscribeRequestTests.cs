using System.IO.MemoryMappedFiles;
using EnviousWispr.ASR;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.RuntimeWorker;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The speech program's own request step, with a stand-in engine behind it and the shipped speech check. Ref: #759.</summary>
public sealed class TranscribeRequestTests
{
    [Fact]
    public async Task ATakeThatHoldsNobodyComesBackEmptyAndNeverReachesTheEngine()
    {
        var engine = new StandInEngine();

        var response = await HearAsync(engine, new float[16_000], language: null);

        Assert.Equal("complete", response.Status);
        Assert.Equal(string.Empty, response.Transcript!.Text);
        Assert.NotNull(response.Transcript.NoSpeechScore);
        Assert.Equal(0, engine.Takes);
    }

    [Fact]
    public async Task TheTakesLanguageReachesTheEngineAsItsCode()
    {
        var engine = new StandInEngine();

        // Too short for the speech check to judge, so it goes on to the engine.
        var response = await HearAsync(engine, new float[512], language: "FR");

        Assert.Equal("complete", response.Status);
        Assert.Equal("fr", engine.Language);
    }

    /// <summary>When this fails, a press with nothing said types a stray "." or "-" into the person's app.</summary>
    [Theory]
    [InlineData(".", "")]
    [InlineData(" - ", "")]
    [InlineData("Yes.", "Yes.")]
    public async Task MarksHeardWithoutAClearVoiceAreNothingSaidButWordsAreKept(string heard, string kept)
    {
        var engine = new StandInEngine { Text = heard };

        // Passes the check for a take, and is not a clear voice.
        var response = await HearAsync(engine, SpeechPresenceCheckTests.VowelLike(48_000), language: null);

        Assert.Equal(1, engine.Takes);
        Assert.Equal(kept, response.Transcript!.Text);
        Assert.Equal(kept.Length == 0, response.Transcript.NoSpeechScore is not null);
    }

    [Fact]
    public async Task AMarkSaidInAClearVoiceIsKept()
    {
        var engine = new StandInEngine { Text = "?" };

        var response = await HearAsync(engine, KnownSpeech.Load().Audio.Samples.ToArray(), language: null);

        Assert.Equal("?", response.Transcript!.Text);
    }

    private static async Task<RuntimeWorkerResponse> HearAsync(StandInEngine engine, float[] samples, string? language)
    {
        using var check = SpeechPresenceCheck.TryLoad(Path.Combine(AppContext.BaseDirectory, SpeechPresenceCheck.RelativeModelPath));
        Assert.NotNull(check);
        var mapName = $"EnviousWispr.Test.{Guid.NewGuid():N}";
        using var map = MemoryMappedFile.CreateNew(mapName, samples.Length * sizeof(float));
        using (var view = map.CreateViewAccessor())
        {
            view.WriteArray(0, samples, 0, samples.Length);
        }

        var request = new RuntimeWorkerRequest(
            1,
            Guid.NewGuid(),
            "transcribe",
            new RuntimeWorkerTranscriptionRequest(Guid.NewGuid(), mapName, samples.Length, language));
        return await TranscribeRequest.TranscribeAsync(
            1,
            request,
            new TranscriptionEngineCreation(engine, UsedFallback: false, DegradedError: null),
            check,
            checksSpeech: true,
            phaseJournal: null);
    }

    /// <summary>What every shipped engine is to the request step: it takes the language and reports progress.</summary>
    private sealed class StandInEngine : IProgressReportingTranscriptionEngine
    {
        public int Takes { get; private set; }

        public string? Language { get; private set; }

        public string Text { get; init; } = "words";

        public string EngineId => "stand-in";

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            TranscribeAsync(audio, null, null, cancellationToken);

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, string? language, CancellationToken cancellationToken = default) =>
            TranscribeAsync(audio, language, null, cancellationToken);

        public Task<Transcript> TranscribeAsync(
            CapturedAudio audio,
            string? language,
            Action<string, double?>? onProgress,
            CancellationToken cancellationToken = default)
        {
            Takes++;
            Language = language;
            return Task.FromResult(new Transcript(audio.SessionId, Text, EngineId));
        }
    }
}
