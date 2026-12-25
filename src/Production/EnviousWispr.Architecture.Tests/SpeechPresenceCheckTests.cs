using EnviousWispr.ASR;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Runtime;
using Xunit;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The check that stops an engine inventing words over silence and noise (#552).</summary>
public sealed class SpeechPresenceCheckTests
{
    private const int Rate = 16_000;

    private static readonly KnownSpeech Speech = KnownSpeech.Load();

    private static string ShippedModel => Path.Combine(AppContext.BaseDirectory, SpeechPresenceCheck.RelativeModelPath);

    private static SpeechPresenceCheck Load() =>
        SpeechPresenceCheck.TryLoad(ShippedModel) ?? throw new InvalidOperationException("The shipped model did not load.");

    [Theory]
    [InlineData("parakeet")]
    [InlineData("CohereLarge")]
    [InlineData("CohereSmall")]
    [InlineData(null)]
    public void AParakeetOrCohereProcessHasNoCheckForATakeToReach(string? engine) =>
        Assert.Null(SpeechPresenceCheck.TryLoadFor(engine, ShippedModel));

    [Fact]
    public void AWhisperProcessJudgesItsTakes()
    {
        using var check = SpeechPresenceCheck.TryLoadFor("whisper", ShippedModel);

        Assert.NotNull(check);
        Assert.False(check.Judge(new float[Rate]).HasSpeech);
    }

    [Theory]
    [InlineData("silence", 0f)]
    [InlineData("hum", 0.1f)]
    [InlineData("tone", 0.1f)]
    [InlineData("clicks", 0.02f)]
    public void SilenceHumAndClicksHoldNobody(string kind, float level)
    {
        using var check = Load();

        var verdict = check.Judge(Generated(kind, level, 3 * Rate));

        Assert.False(verdict.HasSpeech);
        Assert.InRange(verdict.HighestScore, 0f, 1f);
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(0.1f)]
    [InlineData(0.01f)]
    public void KnownWordsAreHeardAsTheyAreAndTurnedFarDown(float gain)
    {
        using var check = Load();

        Assert.True(check.Judge(Scaled(Speech.Audio.Samples.Span, gain)).HasSpeech);
    }

    [Theory]
    [InlineData(1f, 0f)]
    [InlineData(0.03f, 0f)]
    [InlineData(0.03f, 0.0005f)]
    public void ASecondOfQuietWordsInAMinuteOfQuietIsStillHeard(float gain, float floor)
    {
        using var check = Load();
        var minute = Generated("hiss", floor, 60 * Rate);
        var word = Scaled(Speech.Audio.Samples.Span[..(2 * Rate)], gain);
        for (var index = 0; index < word.Length; index++)
        {
            minute[30 * Rate + index] += word[index];
        }

        Assert.True(check.Judge(minute).HasSpeech);
    }

    [Fact]
    public void AudioTooShortToJudgeGoesToTheEngine()
    {
        using var check = Load();

        Assert.True(check.Judge(new float[1023]).HasSpeech);
        Assert.False(check.Judge(new float[1024]).HasSpeech);
    }

    [Fact]
    public void TheCheckNeverChangesTheAudio()
    {
        using var check = Load();
        var audio = Generated("hiss", 0.02f, Rate);
        var before = audio.ToArray();

        check.Judge(audio);

        Assert.Equal(before, audio);
    }

    [Fact]
    public void AMissingOrDamagedModelLeavesTheCheckOff()
    {
        var folder = Directory.CreateTempSubdirectory("speech-check-");
        try
        {
            var damaged = File.ReadAllBytes(ShippedModel);
            damaged[damaged.Length / 2] ^= 1;
            var damagedPath = Path.Combine(folder.FullName, "damaged.onnx");
            File.WriteAllBytes(damagedPath, damaged);
            var emptyPath = Path.Combine(folder.FullName, "empty.onnx");
            File.WriteAllBytes(emptyPath, []);

            Assert.Null(SpeechPresenceCheck.TryLoad(Path.Combine(folder.FullName, "missing.onnx")));
            Assert.Null(SpeechPresenceCheck.TryLoad(damagedPath));
            Assert.Null(SpeechPresenceCheck.TryLoad(emptyPath));
        }
        finally
        {
            File.Delete(Path.Combine(folder.FullName, "damaged.onnx"));
            File.Delete(Path.Combine(folder.FullName, "empty.onnx"));
            folder.Delete();
        }
    }

    [Fact]
    public async Task ATakeThatHeldNobodyIsLoggedByLengthAndScoreAndTimesNoGraphicsCard()
    {
        var worker = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
        await using var supervisor = new RuntimeWorkerSupervisor(
            worker, ["--test-transcribe-stub", "--test-heard-nothing"], maximumRestarts: 0);
        var log = new List<AppLogEntry>();
        await using var engine = new RuntimeWorkerTranscriptionEngine(
            supervisor,
            "test:card",
            provider: RuntimeProviderKind.Vulkan,
            logger: new Collected(log));
        var timed = 0;
        engine.GraphicsTakeCompleted += _ => timed++;

        var transcript = await engine.TranscribeAsync(
            new CapturedAudio(DictationSessionId.Create(), new float[Rate], Rate, 1));

        Assert.Empty(transcript.Text);
        Assert.Equal(0, timed);
        var line = Assert.Single(log, entry => entry.Event == AppEventCode.SpeechCheckHeardNothing);
        Assert.Equal(new SpeechCheckDiagnostic(1_000, 4), line.SpeechCheck);
        Assert.DoesNotContain(log, entry => entry.Event == AppEventCode.SpeechCheckUnavailable);
    }

    [Fact]
    public async Task TheSpeechCheckLinesStayOnThisPcEvenWithUsageMetricsOn()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "app.jsonl");
            var transport = new Sent();
            var observed = new List<AppEventCode>();
            var now = DateTimeOffset.UtcNow;
            await using (var logger = new PrivacySafeObservabilityLogger(new JsonLineFileLogger(path, enabled: true), transport))
            {
                logger.AttachObserver(record => observed.Add(record.Event));
                logger.Configure(new ObservabilityPreferences(true, 14, true), now);
                logger.Write(new AppLogEntry(
                    now, AppEventCode.SpeechCheckHeardNothing, SpeechCheck: new SpeechCheckDiagnostic(1_200, 4)));
                logger.Write(new AppLogEntry(now, AppEventCode.SpeechCheckUnavailable));
            }

            Assert.Empty(transport.Events);
            Assert.Empty(observed);
            var lines = await File.ReadAllLinesAsync(path);
            Assert.Equal(2, lines.Length);
            Assert.True(JsonLineFileLogger.TryParseRecord(lines[0], out var record));
            Assert.Equal(new SpeechCheckDiagnostic(1_200, 4), record!.SpeechCheck);
        });
    }

    private static float[] Generated(string kind, float level, int count)
    {
        var random = new Random(552);
        var samples = new float[count];
        for (var index = 0; index < count; index++)
        {
            samples[index] = kind switch
            {
                "hiss" => level * (float)(random.NextDouble() * 2 - 1),
                // Forty samples of alternating knock, a little over twice a second.
                "clicks" => (index + 4_000) % 7_000 < 40 ? level * 4 * (index % 2 == 0 ? -1 : 1) : 0f,
                "hum" => level * MathF.Sin(2 * MathF.PI * 50 * index / Rate),
                "tone" => level * MathF.Sin(2 * MathF.PI * 1_000 * index / Rate),
                _ => 0f,
            };
        }

        return samples;
    }

    private static float[] Scaled(ReadOnlySpan<float> samples, float gain)
    {
        var scaled = samples.ToArray();
        for (var index = 0; index < scaled.Length; index++)
        {
            scaled[index] *= gain;
        }

        return scaled;
    }

    private sealed class Sent : IPrivacySafeTelemetryTransport
    {
        public List<AppEventCode> Events { get; } = [];

        public Task SendAsync(PrivacySafeDiagnosticRecord record, CancellationToken cancellationToken = default)
        {
            Events.Add(record.Event);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Collected(List<AppLogEntry> entries) : IAppLogger
    {
        public void Write(AppLogEntry entry) => entries.Add(entry);
    }
}
