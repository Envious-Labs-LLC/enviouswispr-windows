using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What a file run counts, keeps on Stop and measures, and cleaning its transcript again. Ref: #924.</summary>
public sealed class FileRunProgressTests
{
    private const string Said = "one two three four five six seven eight";

    private static readonly string[] TwoTurns = ["one two three four", "five six seven eight"];

    [Fact]
    public async Task EveryStepCarriesTheWordsReadAndTheVoicesHeard()
    {
        var seen = new Seen();
        var progress = new FileRunProgress(seen);

        var result = await Run(
            progress,
            TwoVoices,
            polishTurns: (turns, _, _) =>
            {
                progress.ReportSections(new FilePolishSections(1, 0, 2));
                return Task.FromResult(Cleaned(turns));
            });

        Assert.Equal(8, result.WordsRead);
        Assert.All(seen.Reports, report => Assert.Equal(8, report.WordsSoFar));
        Assert.Null(seen.Reports.First(report => report.IsFindingSpeakers).SpeakersFound);
        Assert.Equal(2, seen.Reports.Last(report => report.IsFindingSpeakers).SpeakersFound);
        var polishing = seen.Reports[^1];
        Assert.True(polishing.IsPolishing);
        Assert.Equal((1, 0, 2), (polishing.SectionActive, polishing.SectionsDone, polishing.SectionsTotal));
        Assert.Equal(2, polishing.SpeakersFound);
    }

    [Fact]
    public async Task OneVoiceIsCountedAndAStepThatFailedCountsNone()
    {
        var one = new Seen();
        var none = new Seen();

        await Run(one, Heard(new SpeakerSegment(1, 0, 8_000)));
        await Run(none, (_, _) => Task.FromResult(new SpeakerDetectionResult(SpeakerDetectionOutcome.Failed, [])));

        Assert.Equal(1, one.Reports[^1].SpeakersFound);
        Assert.Null(none.Reports[^1].SpeakersFound);
    }

    [Fact]
    public async Task AWordCountThatFailsLeavesTheRunWhole()
    {
        var seen = new Seen();

        var result = await Run(seen, speakers: null, countWords: _ => throw new InvalidOperationException("no counter"));

        Assert.Equal(FileTranscriptionOutcome.Completed, result.Outcome);
        Assert.Equal(Said.ToUpperInvariant(), result.Text);
        Assert.Null(seen.Reports[^1].WordsSoFar);
    }

    [Fact]
    public async Task ASectionThatFailsIsNotCountedDone()
    {
        string[] sections = [Section("alpha"), Section("beta"), Section("gamma")];
        var calls = 0;
        var provider = new Scripted(request => ++calls == 2
            ? new PolishResult(
                request.Input,
                PolishAttemptStatus.Failed,
                new AppError(AppErrorCode.PolishFailed, AppErrorStage.LocalPolish, CanRetry: true))
            : new PolishResult(request.Input with { Text = request.Input.Text + " [polished]" }, PolishAttemptStatus.Polished));
        var seen = new List<(FilePolishSections Sections, int Calls)>();

        await Processor().PolishAsync(
            string.Join("\n\n", sections),
            "en",
            new PolishSetup(provider, UsesLocalRuntime: true, RuntimeResourceKind.Cpu, EgOneModelCatalog.MicroId),
            onSections: sections => seen.Add((sections, calls)));

        Assert.Equal(
            [
                (new FilePolishSections(1, 0, 3), 0),
                (new FilePolishSections(1, 1, 3), 1),
                (new FilePolishSections(2, 1, 3), 1),
                (new FilePolishSections(2, 1, 3), 2),
                (new FilePolishSections(3, 1, 3), 2),
                (new FilePolishSections(3, 2, 3), 3),
            ],
            seen);
    }

    [Fact]
    public async Task StopInTheCleanUpKeepsTheSpeakerTurns()
    {
        using var stop = new CancellationTokenSource();

        var result = await Run(
            new Seen(),
            TwoVoices,
            finish: (_, token) =>
            {
                stop.Cancel();
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("unreachable");
            },
            token: stop.Token);

        Assert.Equal(FileTranscriptionOutcome.Completed, result.Outcome);
        Assert.Equal(AppErrorCode.Cancelled, result.Error?.Code);
        Assert.Equal(TwoTurns, result.Speakers!.Turns.Select(turn => turn.Text));
        Assert.Equal("one two three four\n\nfive six seven eight", result.Text);
        Assert.Equal(TwoTurns, result.Speakers.Turns.Select(turn => result.UnpolishedText![turn.Start..turn.End]));
        Assert.Null(result.Times);
    }

    [Fact]
    public async Task ACompletedRunMeasuresItsPartsAndASkippedPolishHasNoTime()
    {
        var clock = new Clock();
        Func<IProgress<TimeSpan>, CancellationToken, Task<SpeakerDetectionResult>> voices = (progress, token) =>
        {
            clock.Pass(5);
            return TwoVoices(progress, token);
        };

        var cleaned = await Run(new Seen(), voices, clock: clock, polishTurns: (turns, _, _) =>
        {
            clock.Pass(7);
            return Task.FromResult(Cleaned(turns));
        });
        var refused = await Run(new Seen(), voices, clock: clock, polishTurns: (turns, _, _) =>
            Task.FromResult(Cleaned(turns) with { WasPolished = false, FallbackReason = "changed" }));

        Assert.Equal(new FileRunTimes(Seconds(3), Seconds(5), Seconds(7)), cleaned.Times);
        Assert.Equal(new FileRunTimes(Seconds(3), Seconds(5), null), refused.Times);
    }

    [Fact]
    public void ALanguageAlwaysRunsWithAModelInAnEngineOfItsOwn()
    {
        var asked = FileRunSpeech.For(null, " de ", FinalAsrEngine.Whisper);
        var plain = FileRunSpeech.For(null, null, FinalAsrEngine.Whisper);

        Assert.Equal(new FileRunSpeech(FinalAsrEngine.Whisper, "de"), asked);
        Assert.Null(asked.Borrowable(FinalAsrEngine.Whisper));
        Assert.Equal(new FileRunSpeech(FinalAsrEngine.CohereLarge, "de"), FileRunSpeech.For(FinalAsrEngine.CohereLarge, "de", FinalAsrEngine.Whisper));
        Assert.Null(plain.Model);
        Assert.Equal(FinalAsrEngine.Whisper, plain.Borrowable(FinalAsrEngine.Whisper));
    }

    [Fact]
    public async Task CleaningAgainStartsFromTheWordsBeforeAiPolishAndKeepsTurnsAndNames()
    {
        var given = await Transcript();
        IReadOnlyList<string>? sent = null;

        var again = await FileCleanAgain.RunAsync(
            given,
            (_, _, _) => throw new InvalidOperationException("a transcript with speakers is cleaned by turn"),
            (turns, _, _) =>
            {
                sent = turns;
                return Task.FromResult(Cleaned(turns, "!"));
            },
            progress: null,
            CancellationToken.None);

        Assert.Equal(FileCleanAgainStatus.Cleaned, again.Status);
        Assert.Equal(["ONE TWO THREE FOUR", "FIVE SIX SEVEN EIGHT"], sent);
        Assert.Equal("ONE TWO THREE FOUR!\n\nFIVE SIX SEVEN EIGHT!", again.Result.Text);
        Assert.Equal(given.UnpolishedText, again.Result.UnpolishedText);
        Assert.Equal(given.Speakers!.Names, again.Result.Speakers!.Names);
        Assert.Equal(given.Speakers.TextSha256, again.Result.Speakers.TextSha256);
    }

    [Theory]
    [InlineData("stop", FileCleanAgainStatus.Stopped)]
    [InlineData("stop as it answers", FileCleanAgainStatus.Stopped)]
    [InlineData("throws", FileCleanAgainStatus.NotCleaned)]
    [InlineData("the AI changed", FileCleanAgainStatus.NotCleaned)]
    [InlineData("only a part came back", FileCleanAgainStatus.NotCleaned)]
    public async Task CleaningAgainWithNoNewVersionLeavesTheOldResult(string how, FileCleanAgainStatus status)
    {
        using var stop = new CancellationTokenSource();
        var given = await Transcript();

        var again = await FileCleanAgain.RunAsync(
            given,
            (_, _, _) => throw new InvalidOperationException("a transcript with speakers is cleaned by turn"),
            (turns, _, token) =>
            {
                switch (how)
                {
                    case "stop":
                        stop.Cancel();
                        token.ThrowIfCancellationRequested();
                        break;
                    case "stop as it answers":
                        stop.Cancel();
                        break;
                    case "throws":
                        throw new InvalidOperationException("the service failed");
                    case "only a part came back":
                        return Task.FromResult(Cleaned(turns) with { FallbackReason = "some sections" });
                    default:
                        return Task.FromResult(Cleaned(turns) with { WasPolished = false, FallbackReason = "changed" });
                }

                return Task.FromResult(Cleaned(turns));
            },
            progress: null,
            stop.Token);

        Assert.Equal(status, again.Status);
        Assert.Same(given, again.Result);
    }

    // Polished once, with a name typed for the first voice.
    private static async Task<FileTranscriptionResult> Transcript()
    {
        var result = await Run(new Seen(), TwoVoices, polishTurns: (turns, _, _) => Task.FromResult(Cleaned(turns)));
        return result with
        {
            Speakers = result.Speakers! with { Names = new Dictionary<int, string> { [1] = "Quillhaven" } },
        };
    }

    // Eight words, a second each, read in three seconds of the clock.
    private static Task<FileTranscriptionResult> Run(
        IProgress<FileTranscriptionProgress> progress,
        Func<IProgress<TimeSpan>, CancellationToken, Task<SpeakerDetectionResult>>? speakers,
        Func<IReadOnlyList<string>, string?, CancellationToken, Task<FileTranscriptionPolishOutcome>>? polishTurns = null,
        Func<Transcript, CancellationToken, Task<string>>? finish = null,
        Func<string, int>? countWords = null,
        Clock? clock = null,
        CancellationToken token = default)
    {
        var timings = Said.Split(' ')
            .Select((word, index) => new TranscriptTokenTiming(word, Seconds(index), Seconds(index + 0.9)))
            .ToArray();
        return FileTranscriptionJob.RunAsync(
            new EightSeconds(),
            new FileTranscriptionEnvironment(
                (audio, _) =>
                {
                    clock?.Pass(3);
                    return Task.FromResult(new Transcript(audio.SessionId, Said, "engine", TokenTimings: timings));
                },
                finish ?? ((transcript, _) => Task.FromResult(transcript.Text.ToUpperInvariant())),
                Speakers: speakers,
                PolishTurns: polishTurns,
                CountWords: countWords),
            progress,
            token,
            clock);
    }

    private static Task<SpeakerDetectionResult> TwoVoices(IProgress<TimeSpan> progress, CancellationToken token) =>
        Heard(new SpeakerSegment(1, 0, 4_000), new SpeakerSegment(2, 4_000, 8_000))(progress, token);

    private static Func<IProgress<TimeSpan>, CancellationToken, Task<SpeakerDetectionResult>> Heard(params SpeakerSegment[] segments) =>
        (_, _) => Task.FromResult(new SpeakerDetectionResult(SpeakerDetectionOutcome.Completed, segments));

    private static FileTranscriptionPolishOutcome Cleaned(IReadOnlyList<string> turns, string end = ".")
    {
        string[] cleaned = [.. turns.Select(turn => turn + end)];
        return new(string.Join(SpeakerLabels.TurnSeparator, cleaned), string.Join(SpeakerLabels.TurnSeparator, turns), WasPolished: true, Turns: cleaned);
    }

    private static string Section(string word) => string.Join(' ', Enumerable.Range(1, 110).Select(index => $"{word}{index}"));

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    private static FileTranscriptionPolishPostProcessor Processor() =>
        new(new PolishExecutor(new Admits(), new Silent(), () => []));

    private sealed class Seen : IProgress<FileTranscriptionProgress>
    {
        public List<FileTranscriptionProgress> Reports { get; } = [];

        public void Report(FileTranscriptionProgress value) => Reports.Add(value);
    }

    private sealed class Clock : TimeProvider
    {
        private long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now;

        public void Pass(int seconds) => _now += seconds * TimeSpan.TicksPerSecond;
    }

    private sealed class Scripted(Func<PolishRequest, PolishResult> reply) : IPolishProvider
    {
        public string ProviderId => "eg-one";

        public Task<PolishResult> TryPolishAsync(PolishRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(reply(request));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Admits : IRuntimeResourceAdmission
    {
        public Task<RuntimeResourceAcquireResult> AcquireAsync(
            RuntimeResourceKind resource,
            RuntimeWorkloadKind workload,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeResourceAcquireResult(Succeeded: true, new Lease()));

        private sealed class Lease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class Silent : IPolishAttemptEffects
    {
        public void RecordPolishStarted(string providerId) { }

        public void RecordPolishFinished(string providerId, PolishResult result, bool usedLocalRuntime, long elapsedMilliseconds) { }
    }

    private sealed class EightSeconds : IAudioSampleSource
    {
        private int _left = 8 * AudioPieceCutter.SampleRate;

        public TimeSpan? Duration => TimeSpan.FromSeconds(8);

        public int Read(Span<float> buffer)
        {
            var count = Math.Min(buffer.Length, _left);
            buffer[..count].Fill(0.2f);
            _left -= count;
            return count;
        }
    }
}
