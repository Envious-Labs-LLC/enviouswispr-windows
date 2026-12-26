using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Pipeline;
using Xunit;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The quiet last piece of a dictation, which Whisper writes a line over (#609).</summary>
public sealed class QuietEndingTests
{
    private const int Rate = 16_000;

    [Theory]
    [InlineData(80, true)]
    [InlineData(120, false)]
    public void AStretchIsQuietUntilAnEighthOfASecondOfItIsAsLoudAsTheWords(int loudMilliseconds, bool quiet)
    {
        var stretch = Join(Level(400, 0.001f), Level(loudMilliseconds, 0.1f), Level(400, 0.001f));

        Assert.Equal(quiet, AudioQuietCut.IsQuietAgainst(stretch, Join(Level(2_000, 0.1f), stretch)));
    }

    [Fact]
    public void TheLineIsDrawnFromTheWholeDictation()
    {
        var murmur = Level(1_000, 0.008f);

        Assert.True(AudioQuietCut.IsQuietAgainst(murmur, Join(Level(500, 0.0005f), Level(3_000, 0.1f), murmur)));
        Assert.False(AudioQuietCut.IsQuietAgainst(murmur, Join(Level(500, 0.0005f), Level(3_000, 0.01f), murmur)));
    }

    // #609: the release marks only the end of a dictation that already has words, and only when it is quiet.
    [Theory]
    [InlineData(0.001f, true)]
    [InlineData(0.2f, false)]
    public async Task OnlyAQuietEndAfterTypedWordsIsReadForAClearVoice(float ending, bool marked)
    {
        var take = await Dictate(Join(Level(3_200, 0.2f), Level(1_200, 0.001f), Level(2_000, ending)));

        Assert.Equal([false, marked], take.Requests.Select(request => request.ClearVoiceOnly));
    }

    [Fact]
    public async Task ALastPieceNoEngineReadKeepsTheWordsAndTheirLanguage()
    {
        var take = await Dictate(Join(Level(3_200, 0.2f), Level(2_200, 0.001f)));

        Assert.Equal("one", take.Result.Text);
        Assert.False(take.Result.NobodySpoke);
        Assert.Equal(("de", "auto"), (take.Result.DetectedLanguage, take.Result.RecognitionLanguage));
        Assert.Equal(0.6, take.Result.DetectedLanguageConfidence);
    }

    [Fact]
    public async Task ATakeReadInOnePieceIsNeverMarked()
    {
        var engine = new ClearVoiceEngine();
        var controller = new StreamingTranscriptionController(new Effects(engine, []), new Silent(), new Deterministic.ManualClock());

        await controller.TranscribeUsingAnyHeadStartAsync(
            engine,
            new CapturedAudio(DictationSessionId.Create(), Level(3_000, 0.002f), Rate, 1),
            CancellationToken.None);

        Assert.False(Assert.Single(engine.Requests).ClearVoiceOnly);
    }

    [Fact]
    public async Task OnlyTheLastPieceOfALongEndingIsMarked()
    {
        // Over 60 seconds, so the ending is read in pieces; loud enough that none is skipped as silent.
        var take = await Dictate(Join(Level(3_200, 0.2f), Level(70_000, 0.002f)));

        Assert.True(take.Requests.Count > 2, "the ending was split");
        Assert.Equal(take.Requests.Count - 1, take.Requests.ToList().FindIndex(request => request.ClearVoiceOnly));
    }

    // One piece committed while the key is held, then the release over the whole take.
    private static async Task<(IReadOnlyList<CapturedAudio> Requests, Transcript Result)> Dictate(float[] whole)
    {
        var session = DictationSessionId.Create();
        var engine = new ClearVoiceEngine();
        var audio = Join(Level(3_200, 0.2f), Level(1_200, 0.001f), Level(500, 0.2f));
        var clock = new Deterministic.ManualClock();
        var controller = new StreamingTranscriptionController(
            new Effects(engine, audio, session), new Silent(), clock);
        controller.Start(session);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await clock.WhenRegistered(2).WaitAsync(TimeSpan.FromSeconds(10));
        await controller.StopAsync();

        var result = await controller.TranscribeUsingAnyHeadStartAsync(
            engine, new CapturedAudio(session, whole, Rate, 1), CancellationToken.None);
        return (engine.Requests, result);
    }

    // A square wave, so the level of every 40 ms frame is exactly the number given.
    private static float[] Level(int milliseconds, float level)
    {
        var samples = new float[milliseconds * Rate / 1_000];
        for (var index = 0; index < samples.Length; index++)
        {
            samples[index] = index % 2 == 0 ? level : -level;
        }

        return samples;
    }

    private static float[] Join(params float[][] parts) => [.. parts.SelectMany(part => part)];

    // Answers as the speech process does: words and a language, or nothing at all for a marked piece.
    private sealed class ClearVoiceEngine : ITranscriptionEngine
    {
        public List<CapturedAudio> Requests { get; } = [];

        public string EngineId => "whisper";

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Requests.Add(audio);
            return Task.FromResult(audio.ClearVoiceOnly
                ? new Transcript(audio.SessionId, string.Empty, EngineId, NobodySpoke: true)
                : new Transcript(
                    audio.SessionId, Requests.Count == 1 ? "one" : "two", EngineId,
                    DetectedLanguage: "de", RecognitionLanguage: "auto", DetectedLanguageConfidence: 0.6));
        }
    }

    private sealed class Effects(ITranscriptionEngine engine, float[] held, DictationSessionId session = default)
        : IStreamingTranscriptionEffects, IAudioSnapshotSource
    {
        public bool LivePreviewEnabled => false;

        public ITranscriptionEngine? Engine => engine;

        public IAudioSnapshotSource? Audio => this;

        public AudioSnapshot? GetSnapshot(TimeSpan maximumDuration) => new(session, held, Rate, 1);
    }

    private sealed class Silent : IAppLogger
    {
        public void Write(AppLogEntry entry)
        {
        }
    }
}
