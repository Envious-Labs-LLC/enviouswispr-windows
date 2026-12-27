using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Transcribe a File: where a long file is cut, and how a job shares the engine with dictation. Ref: #211.</summary>
public sealed class FileTranscriptionTests
{
    private const int Rate = AudioPieceCutter.SampleRate;

    [Fact]
    public void AShortFileIsOnePiece()
    {
        var audio = Tone(seconds: 20);

        Assert.Equal(audio.Length, AudioPieceCutter.NextPieceLength(audio, atEnd: true));
        Assert.Equal(0, AudioPieceCutter.NextPieceLength(audio, atEnd: false));
    }

    /// <summary>A pause inside the last ten seconds of the minute is where the cut lands, not at the minute.</summary>
    [Fact]
    public void ALongFileIsCutInsideThePauseNearTheMinute()
    {
        // Speech to 55.0 s, half a second of silence, speech again.
        var audio = Concat(Tone(55.0), Silence(0.5), Tone(20));

        var cut = AudioPieceCutter.NextPieceLength(audio, atEnd: true);

        Assert.InRange(cut, (int)(55.0 * Rate), (int)(55.5 * Rate));
    }

    /// <summary>With no pause at all, the piece is still bounded: one minute, no more.</summary>
    [Fact]
    public void AFileWithNoPauseIsStillCutByTheMinute()
    {
        var audio = Tone(90);

        var cut = AudioPieceCutter.NextPieceLength(audio, atEnd: true);

        Assert.InRange(cut, (int)(50 * Rate), AudioPieceCutter.MaximumPieceSamples);
    }

    [Fact]
    public void SilenceIsNeverSentToTheEngine()
    {
        Assert.True(AudioPieceCutter.IsSilent(Silence(5)));
        Assert.False(AudioPieceCutter.IsSilent(Tone(1)));
    }

    [Fact]
    public async Task AFileIsTranscribedPieceByPieceAndJoinedThroughThePipeline()
    {
        var engine = new FakeEngine();
        var audio = new ArraySource(Concat(Tone(55), Silence(0.5), Tone(40)));
        var seen = new List<FileTranscriptionProgress>();

        var result = await FileTranscriptionJob.RunAsync(
            audio,
            new FileTranscriptionEnvironment(engine.TranscribeAsync, (transcript, _) => Task.FromResult(transcript.Text.ToUpperInvariant())),
            new SynchronousProgress(seen.Add),
            CancellationToken.None);

        Assert.Equal(FileTranscriptionOutcome.Completed, result.Outcome);
        Assert.Equal(2, engine.Pieces.Count);
        Assert.Equal("PIECE 1 PIECE 2", result.Text);
        Assert.Equal(2, seen.Count);
        Assert.Equal(TimeSpan.FromSeconds(95.5), result.AudioDone);
    }

    [Theory]
    [InlineData("en", "I think we should", "Ship this week.", "I think we should ship this week.")]
    // No word list for Polish, so a file keeps the capital: it may open a name.
    [InlineData("pl", "Wczoraj wieczorem odwiedziliśmy", "Warszawę i wróciliśmy.", "Wczoraj wieczorem odwiedziliśmy Warszawę i wróciliśmy.")]
    public async Task ThePiecesOfAFileJoinAsThePiecesOfADictationDo(
        string language, string first, string second, string joined)
    {
        var pieces = 0;
        var result = await FileTranscriptionJob.RunAsync(
            new ArraySource(Concat(Tone(55), Silence(0.5), Tone(40))),
            new FileTranscriptionEnvironment(
                (audio, _) => Task.FromResult(new Transcript(
                    audio.SessionId, ++pieces == 1 ? first : second, "engine", DetectedLanguage: language)),
                (transcript, _) => Task.FromResult(transcript.Text)),
            progress: null,
            CancellationToken.None);

        Assert.Equal(joined, result.Text);
        Assert.Equal(result.Text, result.RawText);
    }

    [Fact]
    public async Task APieceReadInTheWrongLanguageIsReadAgainWithItsWordTimes()
    {
        var asked = new List<(string? Language, bool WordTimes)>();
        var result = await FileTranscriptionJob.RunAsync(
            new ArraySource(Concat(Tone(55), Silence(0.5), Tone(40))),
            new FileTranscriptionEnvironment(
                (audio, _) =>
                {
                    asked.Add((audio.Language, audio.WantsWordTimes));
                    var (text, heard, certainty) = asked.Count switch
                    {
                        1 => ("eins", "de", (double?)0.99),
                        2 => ("two", "en", 0.6),
                        _ => ("zwei", "de", null),
                    };
                    return Task.FromResult(new Transcript(
                        audio.SessionId, text, "whisper", DetectedLanguage: heard, DetectedLanguageConfidence: certainty));
                },
                (transcript, _) => Task.FromResult(transcript.Text)),
            progress: null,
            CancellationToken.None);

        Assert.Equal([(null, true), (null, true), ("de", true)], asked);
        Assert.Equal("eins zwei", result.Text);
        Assert.Equal("de", result.DetectedLanguage);
    }

    [Fact]
    public async Task AFailedPieceKeepsTheWordsSoFar()
    {
        var engine = new FakeEngine { FailOnPiece = 2 };

        var result = await FileTranscriptionJob.RunAsync(
            new ArraySource(Concat(Tone(55), Silence(0.5), Tone(40))),
            new FileTranscriptionEnvironment(engine.TranscribeAsync, (transcript, _) => Task.FromResult(transcript.Text)),
            progress: null,
            CancellationToken.None);

        Assert.Equal(FileTranscriptionOutcome.Failed, result.Outcome);
        Assert.Equal("piece 1", result.Text);
        Assert.Equal(AppErrorCode.TranscriptionFailed, result.Error?.Code);
    }

    /// <summary>A file asks every piece for word times, and a measured end survives the move to file time. Ref: #547.</summary>
    [Fact]
    public async Task EveryPieceAsksForWordTimesAndAMeasuredEndSurvives()
    {
        var asked = new List<bool>();

        var result = await FileTranscriptionJob.RunAsync(
            new ArraySource(Concat(Tone(55), Silence(0.5), Tone(40))),
            new FileTranscriptionEnvironment(
                (audio, _) =>
                {
                    asked.Add(audio.WantsWordTimes);
                    return Task.FromResult(new Transcript(audio.SessionId, "long word", "engine",
                    [
                        new TranscriptTokenTiming("long", TimeSpan.Zero, TimeSpan.FromSeconds(2), EndMeasured: true),
                        new TranscriptTokenTiming("word", TimeSpan.FromSeconds(2.05), TimeSpan.FromSeconds(2.4), EndMeasured: true),
                    ]));
                },
                (transcript, _) => Task.FromResult(transcript.Text)),
            progress: null,
            CancellationToken.None);

        Assert.Equal([true, true], asked);
        var spans = result.TimingSidecar!.Spans;
        Assert.Equal(4, spans.Count);
        Assert.All(spans, span =>
        {
            Assert.Equal(TranscriptTimingProvenance.Word, span.Provenance);
            Assert.Null(span.EndEstimatedFromNextOnset);
        });
        Assert.True(spans[2].StartMs >= 50_000);
        Assert.Equal(spans[2].StartMs + 2000, spans[2].EndMs);
    }

    [Fact]
    public async Task ACancelKeepsTheWordsSoFar()
    {
        using var cancel = new CancellationTokenSource();
        var engine = new FakeEngine { AfterPiece = count => { if (count == 1) { cancel.Cancel(); } } };

        var result = await FileTranscriptionJob.RunAsync(
            new ArraySource(Concat(Tone(55), Silence(0.5), Tone(40))),
            new FileTranscriptionEnvironment(engine.TranscribeAsync, (transcript, _) => Task.FromResult(transcript.Text)),
            progress: null,
            cancel.Token);

        Assert.Equal(FileTranscriptionOutcome.Cancelled, result.Outcome);
        Assert.Equal("piece 1", result.Text);
    }

    /// <summary>A recording that stops reading part way - damaged, or its drive unplugged - keeps what was read.</summary>
    [Fact]
    public async Task AFileThatFailsToReadPartWayKeepsTheWordsSoFar()
    {
        var engine = new FakeEngine();
        var audio = new FailingAfter(new ArraySource(Concat(Tone(55), Silence(0.5), Tone(40))), samples: 70 * Rate);

        var result = await FileTranscriptionJob.RunAsync(
            audio,
            new FileTranscriptionEnvironment(engine.TranscribeAsync, (transcript, _) => Task.FromResult(transcript.Text)),
            progress: null,
            CancellationToken.None);

        Assert.Equal(FileTranscriptionOutcome.Failed, result.Outcome);
        Assert.Equal("piece 1", result.Text);
    }

    /// <summary>The page blames the file only when the file is what failed: the same engine words otherwise.</summary>
    [Fact]
    public async Task AFileThatCannotBeReadIsNotBlamedOnTheSpeechEngine()
    {
        var environment = new FileTranscriptionEnvironment(
            (_, _) => throw new InvalidOperationException("The engine failed."),
            (transcript, _) => Task.FromResult(transcript.Text));

        var unreadable = await FileTranscriptionJob.RunAsync(
            new FailingAfter(new ArraySource(Tone(20)), samples: 0), environment, progress: null, CancellationToken.None);
        var engineFailed = await FileTranscriptionJob.RunAsync(
            new ArraySource(Tone(20)), environment, progress: null, CancellationToken.None);

        Assert.True(unreadable.FileUnreadable);
        Assert.Equal(FileTranscriptionOutcome.Failed, engineFailed.Outcome);
        Assert.False(engineFailed.FileUnreadable);
    }

    /// <summary>A Stop that lands during the clean-up keeps every piece's words, uncleaned, in a finished run.</summary>
    [Fact]
    public async Task AStopDuringTheCleanUpKeepsTheWords()
    {
        using var cancel = new CancellationTokenSource();
        var engine = new FakeEngine();

        var result = await FileTranscriptionJob.RunAsync(
            new ArraySource(Concat(Tone(55), Silence(0.5), Tone(40))),
            new FileTranscriptionEnvironment(
                engine.TranscribeAsync,
                (_, token) =>
                {
                    cancel.Cancel();
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult("unreachable");
                }),
            progress: null,
            cancel.Token);

        Assert.Equal(FileTranscriptionOutcome.Completed, result.Outcome);
        Assert.Equal("piece 1 piece 2", result.Text);
        Assert.Equal("Stopped before the words were cleaned up, so your original transcript was kept.", result.PolishFallbackReason);
    }

    /// <summary>Every word was read before the Stop, so the run is finished; only the polish is missing.</summary>
    [Fact]
    public async Task AStopDuringAiPolishLeavesAFinishedFileThatSaysThePolishIsMissing()
    {
        using var cancel = new CancellationTokenSource();
        var engine = new FakeEngine();

        var result = await FileTranscriptionJob.RunAsync(
            new ArraySource(Concat(Tone(55), Silence(0.5), Tone(40))),
            new FileTranscriptionEnvironment(
                engine.TranscribeAsync,
                (transcript, _) => Task.FromResult(transcript.Text),
                (_, _, token) =>
                {
                    cancel.Cancel();
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult(new FileTranscriptionPolishOutcome("unreachable", "unreachable", false));
                }),
            progress: null,
            cancel.Token);

        // The app saves a run to History only when it completed.
        Assert.Equal(FileTranscriptionOutcome.Completed, result.Outcome);
        Assert.Equal("piece 1 piece 2", result.Text);
        Assert.False(result.WasPolished);
        Assert.Equal("AI Polish was stopped, so your original transcript was kept.", result.PolishFallbackReason);
        // What the log line carries to tell this run from a finished one.
        Assert.Equal(AppErrorCode.Cancelled, result.Error?.Code);
    }

    [Fact]
    public async Task ASilentFileIsEmptyAndNeverReachesTheEngine()
    {
        var engine = new FakeEngine();

        var result = await FileTranscriptionJob.RunAsync(
            new ArraySource(Silence(30)),
            new FileTranscriptionEnvironment(engine.TranscribeAsync, (transcript, _) => Task.FromResult(transcript.Text)),
            progress: null,
            CancellationToken.None);

        Assert.Equal(FileTranscriptionOutcome.Empty, result.Outcome);
        Assert.Empty(engine.Pieces);
    }

    private static float[] Tone(double seconds) =>
        Enumerable.Range(0, (int)(seconds * Rate)).Select(i => 0.3f * MathF.Sin(i * 0.05f)).ToArray();

    private static float[] Silence(double seconds) => new float[(int)(seconds * Rate)];

    private static float[] Concat(params float[][] parts) => parts.SelectMany(part => part).ToArray();

    private sealed class ArraySource(float[] samples) : IAudioSampleSource
    {
        private int _position;

        public TimeSpan? Duration { get; } = TimeSpan.FromSeconds(samples.Length / (double)Rate);

        public int Read(Span<float> buffer)
        {
            var count = Math.Min(buffer.Length, samples.Length - _position);
            samples.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }

    private sealed class FailingAfter(IAudioSampleSource inner, int samples) : IAudioSampleSource
    {
        private int _read;

        public TimeSpan? Duration => inner.Duration;

        public int Read(Span<float> buffer)
        {
            if (_read >= samples)
            {
                throw new IOException("The device is not ready.");
            }

            var count = inner.Read(buffer[..Math.Min(buffer.Length, samples - _read)]);
            _read += count;
            return count;
        }
    }

    private sealed class FakeEngine
    {
        public List<int> Pieces { get; } = [];

        public int FailOnPiece { get; init; }

        public Action<int>? AfterPiece { get; init; }

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Pieces.Add(audio.Samples.Length);
            if (Pieces.Count == FailOnPiece)
            {
                throw new TranscriptionEngineException(new AppError(AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: true));
            }

            AfterPiece?.Invoke(Pieces.Count);
            return Task.FromResult(new Transcript(audio.SessionId, $"piece {Pieces.Count}", "engine"));
        }
    }

    private sealed class SynchronousProgress(Action<FileTranscriptionProgress> report) : IProgress<FileTranscriptionProgress>
    {
        public void Report(FileTranscriptionProgress value) => report(value);
    }
}

/// <summary>The decoder, against a real file Windows' own decoders read.</summary>
public sealed class AudioFileSourceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"EnviousWisprAudioFile-{Guid.NewGuid():N}");

    /// <summary>A stereo 44.1 kHz WAV comes out 16 kHz mono, the length it was, the tone still there.</summary>
    [Fact]
    public void AStereoFileAtAnotherRateComesOutSixteenKilohertzMono()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "tone.wav");
        const int sourceRate = 44_100;
        using (var writer = new NAudio.Wave.WaveFileWriter(path, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(sourceRate, 2)))
        {
            for (var i = 0; i < sourceRate * 3; i++)
            {
                var sample = 0.5f * MathF.Sin(2 * MathF.PI * 440 * i / sourceRate);
                writer.WriteSample(sample);
                writer.WriteSample(sample);
            }
        }

        using var source = EnviousWispr.Audio.AudioFileSource.TryOpen(path, out var failure);

        Assert.Equal(EnviousWispr.Audio.AudioFileOpenFailure.None, failure);
        Assert.NotNull(source);
        var all = new List<float>();
        var buffer = new float[4096];
        int read;
        while ((read = source!.Read(buffer)) > 0)
        {
            all.AddRange(buffer.AsSpan(0, read).ToArray());
        }

        Assert.InRange(all.Count, (int)(2.95 * 16_000), (int)(3.05 * 16_000));
        Assert.InRange(all.Max(), 0.4f, 0.6f);
    }

    [Fact]
    public void AFileThatIsNotAudioIsRefusedByName()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "notes.wav");
        File.WriteAllText(path, "this is text, not audio");

        using var source = EnviousWispr.Audio.AudioFileSource.TryOpen(path, out var failure);

        Assert.Null(source);
        Assert.Equal(EnviousWispr.Audio.AudioFileOpenFailure.NotAudio, failure);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            foreach (var file in Directory.GetFiles(_directory))
            {
                File.Delete(file);
            }

            Directory.Delete(_directory);
        }
    }
}
