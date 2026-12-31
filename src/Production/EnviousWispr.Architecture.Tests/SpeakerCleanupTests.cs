using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Pipeline;
using EnviousWispr.Services.History;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A file of two voices through cleanup: each turn on its own, and one voice left as it was. Ref: #836.</summary>
public sealed class SpeakerCleanupTests
{
    private static readonly string[] Sections = ["say <s2> aloud", "and </s1> too"];

    private static readonly string[] Mismatched =
    [
        "<s1>a b</s1>",
        "<s2>b</s2><s1>a</s1>",
        "Here you go:\n<s1>a</s1><s2>b</s2>",
        "<s1>a</s1><s2>b</s2> done",
        "<s1><s2>a</s2></s1><s2>b</s2>",
    ];

    [Fact]
    public void ASharedRequestMapsBackSectionForSectionOrNotAtAll()
    {
        var sections = Sections;
        var envelope = SectionEnvelope.Wrap(sections);

        Assert.Equal(sections, SectionEnvelope.Unwrap(envelope, 2));
        Assert.Equal("a b", string.Join(' ', SectionEnvelope.Unwrap("\n<s1>a</s1>\n\n<s2> b </s2>\n", 2)!));
        Assert.All(Mismatched, reply => Assert.Null(SectionEnvelope.Unwrap(reply, 2)));
    }

    [Theory]
    [InlineData("openai", "gpt-5", true)]
    [InlineData("openai", "gpt-4o-2024-08-06", true)]
    [InlineData("openai", "gpt-4o-mini", false)]
    [InlineData("openai", "gpt-4o-mini-2024-07-18", false)]
    [InlineData("anthropic", "claude-sonnet-4-5-20250929", true)]
    [InlineData("anthropic", "claude-haiku-4-5", false)]
    [InlineData("anthropic", "claude-haiku-4-5-20251001", false)]
    [InlineData("gemini", "gemini-2.5-flash", true)]
    [InlineData("openai", "a-model-nobody-has-tried", false)]
    [InlineData("ollama", "gpt-5", false)]
    public void OnlyAModelKnownToKeepSectionsApartSharesARequest(string provider, string model, bool shares) =>
        Assert.Equal(shares, CloudSectionBatching.Allows(provider, model));

    [Fact]
    public void ShortTurnsAreNotSentAndAGroupStaysUnderTheWordLimit()
    {
        var long1 = Words(200);
        string[] turns = [long1, "Yes, I see.", Words(200), Words(200)];

        var grouped = FileTranscriptionPolishPostProcessor.PlanTurns(turns, Cloud("gpt-5"), "en");
        var alone = FileTranscriptionPolishPostProcessor.PlanTurns(turns, Cloud("gpt-4o-mini"), "en");
        var local = FileTranscriptionPolishPostProcessor.PlanTurns(turns, Local(), "en");

        Assert.Equal([[0, 2], [3]], grouped.Requests.Select(request => request.Select(section => section.Turn)));
        Assert.Equal([[0], [2], [3]], alone.Requests.Select(request => request.Select(section => section.Turn)));
        Assert.Equal([[0], [2], [3]], local.Requests.Select(request => request.Select(section => section.Turn)));
    }

    [Fact]
    public async Task TurnsSentTogetherComeBackToTheirOwnSpeakers()
    {
        var provider = new Upper(Cloud("gpt-5").Provider.ProviderId);
        var setup = Cloud("gpt-5") with { Provider = provider };
        var plan = FileTranscriptionPolishPostProcessor.PlanTurns(["we ship on friday then", "no we ship on monday"], setup, "en");

        var outcome = await Processor().PolishTurnsAsync(plan, "en", setup);

        var request = Assert.Single(provider.Requests);
        Assert.Equal(2, request.SectionCount);
        Assert.True(outcome.WasPolished);
        Assert.Equal(["We ship on friday then", "No we ship on monday"], outcome.Turns);
    }

    [Fact]
    public async Task AReplyThatLosesASectionKeepsEveryTurnAsHeard()
    {
        var provider = new Upper("openai") { Reply = _ => "<s1>We ship on friday then, no we ship on monday.</s1>" };
        var setup = Cloud("gpt-5") with { Provider = provider };
        string[] heard = ["we ship on friday then", "no we ship on monday"];

        var outcome = await Processor().PolishTurnsAsync(
            FileTranscriptionPolishPostProcessor.PlanTurns(heard, setup, "en"), "en", setup);

        Assert.False(outcome.WasPolished);
        Assert.Equal(heard, outcome.Turns);
        Assert.NotNull(outcome.FallbackReason);
    }

    [Fact]
    public async Task TwoVoicesAreSavedAsTurnsAndOneVoiceChangesNothing()
    {
        var plain = await Run(speakers: null);
        var one = await Run(Heard(new SpeakerSegment(1, 0, 8_000)));
        var two = await Run(Heard(new SpeakerSegment(1, 0, 4_000), new SpeakerSegment(2, 4_000, 8_000)));

        Assert.Equal(plain.Text, one.Text);
        Assert.Equal(plain.UnpolishedText, one.UnpolishedText);
        Assert.Null(one.Speakers);
        Assert.Equal(SpeakerNotice.None, one.SpeakerNotice);

        var labels = Assert.IsType<SpeakerLabels>(two.Speakers);
        Assert.Equal([(1, "ONE TWO THREE FOUR"), (2, "FIVE SIX SEVEN EIGHT")], labels.Turns.Select(turn => (turn.Voice, turn.Text)));
        Assert.Equal("ONE TWO THREE FOUR\n\nFIVE SIX SEVEN EIGHT", two.Text);
        Assert.True(labels.Describes(two.UnpolishedText!, two.Text));
        Assert.All(labels.Turns, turn => Assert.Equal(turn.Text, two.UnpolishedText![turn.Start..turn.End]));
    }

    [Theory]
    [InlineData(SpeakerDetectionOutcome.Failed, SpeakerNotice.Failed)]
    [InlineData(SpeakerDetectionOutcome.Stalled, SpeakerNotice.DidNotFinish)]
    [InlineData(SpeakerDetectionOutcome.Completed, SpeakerNotice.Failed)]
    public async Task ASpeakerStepThatGivesNothingLeavesThePlainTranscriptAndSaysSo(
        SpeakerDetectionOutcome outcome, SpeakerNotice notice)
    {
        var result = await Run((_, _) => Task.FromResult(new SpeakerDetectionResult(outcome, [])));

        Assert.Equal(FileTranscriptionOutcome.Completed, result.Outcome);
        Assert.Equal("ONE TWO THREE FOUR FIVE SIX SEVEN EIGHT", result.Text);
        Assert.Null(result.Speakers);
        Assert.Equal(notice, result.SpeakerNotice);
    }

    [Fact]
    public async Task AnEngineWithNoWordTimesGetsANoticeOnlyWhenTwoVoicesWereHeard()
    {
        var one = await Run(Heard(new SpeakerSegment(1, 0, 8_000)), wordTimes: false);
        var two = await Run(Heard(new SpeakerSegment(1, 0, 4_000), new SpeakerSegment(2, 4_000, 8_000)), wordTimes: false);

        Assert.Equal(SpeakerNotice.None, one.SpeakerNotice);
        Assert.Equal(SpeakerNotice.NoWordTimes, two.SpeakerNotice);
        Assert.Null(two.Speakers);
    }

    [Fact]
    public async Task StopDuringTheSpeakerStepKeepsTheWords()
    {
        using var stop = new CancellationTokenSource();

        var result = await Run(
            (_, token) =>
            {
                stop.Cancel();
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("unreachable");
            },
            token: stop.Token);

        Assert.Equal(FileTranscriptionOutcome.Completed, result.Outcome);
        Assert.Equal("one two three four five six seven eight", result.Text);
        Assert.Null(result.Speakers);
        Assert.NotNull(result.PolishFallbackReason);
    }

    [Fact]
    public async Task PolishingAgainKeepsTheTurnsAndNamesAndNeverSendsAName()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            SpeakerTurn[] turns = [new(1, 0, 22, 0, 4_000, "we ship on friday then"), new(2, 24, 44, 4_000, 8_000, "no we ship on monday")];
            var unpolished = SpeakerLabels.Join(turns);
            var labels = new SpeakerLabels(
                TranscriptTimingSidecar.ComputeTextSha256(unpolished),
                turns,
                new Dictionary<int, string> { [1] = "Quillhaven", [2] = "Marrowby" });
            var entry = DictationHistoryEntry.Create(
                DateTimeOffset.UtcNow, unpolished, "parakeet", false, false, originalText: unpolished, languageCode: "en")
                with { Speakers = labels };
            Assert.True((await store.AddAsync(entry, 30, DateTimeOffset.UtcNow)).Succeeded);
            var provider = new Upper("openai");
            var setup = Cloud("gpt-5") with { Provider = provider };
            var log = new Kept();
            var service = new HistoryRepolishService(
                store,
                new PolishExecutor(new Admits(), new Silent(), () => []),
                PatientPipeline.Create(),
                () => setup,
                logger: log);

            var written = await service.PrepareAsync(entry.Id);
            var kept = await service.KeepAsync(written.Proposal!);

            Assert.Equal(HistoryRepolishStatus.Succeeded, kept.Status);
            var saved = (await store.GetAsync(entry.Id))!;
            Assert.Equal("We ship on friday then\n\nNo we ship on monday", saved.Text);
            Assert.Equal(["We ship on friday then", "No we ship on monday"], saved.Speakers!.Turns.Select(turn => turn.Text));
            Assert.Equal(labels.Names, saved.Speakers.Names);
            Assert.All(provider.Requests, request =>
            {
                Assert.DoesNotContain("Quillhaven", request.Input.Text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Marrowby", request.Input.Text, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(request.Vocabulary ?? []);
            });
            Assert.NotEmpty(provider.Requests);
            // Nor does a log line, which is what diagnostics and usage counts are made from.
            Assert.NotEmpty(log.Entries);
            Assert.All(log.Entries, line =>
            {
                Assert.DoesNotContain("Quillhaven", line.ToString(), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Marrowby", line.ToString(), StringComparison.OrdinalIgnoreCase);
            });
        });
    }

    // THE WAY THE APP SAVES A FILE, read back by a store opened afresh: labels that no longer match the saved
    // words are dropped without a word, so a wrong text here would lose them all.
    [Theory]
    [InlineData("off")]
    [InlineData("on")]
    [InlineData("stopped")]
    public async Task TheLabelsOfASavedRunAreStillThereWhenReadAgain(string polish)
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var stop = new CancellationTokenSource();
            var result = await Run(
                Heard(new SpeakerSegment(1, 0, 4_000), new SpeakerSegment(2, 4_000, 8_000)),
                token: stop.Token,
                polishTurns: polish switch
                {
                    "off" => null,
                    "on" => (turns, _, _) =>
                    {
                        string[] cleaned = [.. turns.Select(turn => turn + ".")];
                        var shown = string.Join(SpeakerLabels.TurnSeparator, cleaned);
                        return Task.FromResult(new FileTranscriptionPolishOutcome(shown, shown, WasPolished: true, Turns: cleaned));
                    },
                    _ => (_, _, token) =>
                    {
                        stop.Cancel();
                        token.ThrowIfCancellationRequested();
                        throw new InvalidOperationException("unreachable");
                    },
                });
            var path = Path.Combine(directory, "history.db");
            Guid id;
            using (var store = new SqliteHistoryStore(path))
            {
                var entry = DictationHistoryEntry.Create(
                    DateTimeOffset.UtcNow, result.Text, "parakeet", result.WasPolished, false,
                    originalText: result.UnpolishedText ?? result.Text, languageCode: "en")
                    with { Speakers = result.Speakers };
                Assert.True((await store.AddAsync(entry, 30, DateTimeOffset.UtcNow)).Succeeded);
                id = entry.Id;
            }

            using var again = new SqliteHistoryStore(path);
            var read = (await again.GetAsync(id))!;

            Assert.Equal(polish == "on", read.WasPolished);
            var labels = Assert.IsType<SpeakerLabels>(read.Speakers);
            Assert.Equal(result.Text, SpeakerLabels.Join(labels.Turns));
            Assert.Equal(["ONE TWO THREE FOUR", "FIVE SIX SEVEN EIGHT"], labels.Turns.Select(turn => read.OriginalText![turn.Start..turn.End]));
        });
    }

    // Eight words, a second each: the engine's answer for a recording of eight seconds.
    private static async Task<FileTranscriptionResult> Run(
        Func<IProgress<TimeSpan>, CancellationToken, Task<SpeakerDetectionResult>>? speakers,
        bool wordTimes = true,
        Func<IReadOnlyList<string>, string?, CancellationToken, Task<FileTranscriptionPolishOutcome>>? polishTurns = null,
        CancellationToken token = default)
    {
        const string said = "one two three four five six seven eight";
        var timings = said.Split(' ')
            .Select((word, index) => new TranscriptTokenTiming(word, TimeSpan.FromSeconds(index), TimeSpan.FromSeconds(index + 0.9)))
            .ToArray();
        var environment = new FileTranscriptionEnvironment(
            (audio, _) => Task.FromResult(new Transcript(audio.SessionId, said, "engine", TokenTimings: wordTimes ? timings : null)),
            (transcript, cancellation) =>
            {
                cancellation.ThrowIfCancellationRequested();
                return Task.FromResult(transcript.Text.ToUpperInvariant());
            },
            Speakers: speakers,
            PolishTurns: polishTurns);
        return await FileTranscriptionJob.RunAsync(new EightSeconds(), environment, progress: null, token);
    }

    private static Func<IProgress<TimeSpan>, CancellationToken, Task<SpeakerDetectionResult>> Heard(params SpeakerSegment[] segments) =>
        (_, _) => Task.FromResult(new SpeakerDetectionResult(SpeakerDetectionOutcome.Completed, segments));

    private static string Words(int count) => string.Join(' ', Enumerable.Range(0, count).Select(index => $"word{index}")) + ".";

    private static PolishSetup Cloud(string model) =>
        new(new Upper("openai"), UsesLocalRuntime: false, RuntimeResourceKind.Cpu, model);

    private static PolishSetup Local() =>
        new(new Upper("ollama"), UsesLocalRuntime: true, RuntimeResourceKind.Cpu, "local-model");

    private static FileTranscriptionPolishPostProcessor Processor() =>
        new(new PolishExecutor(new Admits(), new Silent(), () => []));

    /// <summary>A service that capitalises each section's first letter and keeps its tags.</summary>
    private sealed class Upper(string providerId) : IPolishProvider
    {
        public string ProviderId => providerId;

        public List<PolishRequest> Requests { get; } = [];

        public Func<string, string>? Reply { get; init; }

        public Task<PolishResult> TryPolishAsync(PolishRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var text = request.Input.Text;
            var reply = Reply?.Invoke(text) ?? (request.SectionCount > 1
                ? SectionEnvelope.Wrap([.. SectionEnvelope.Unwrap(text, request.SectionCount)!.Select(Capital)])
                : Capital(text));
            return Task.FromResult(new PolishResult(request.Input with { Text = reply }, PolishAttemptStatus.Polished));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];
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

    private sealed class Kept : IAppLogger
    {
        public List<AppLogEntry> Entries { get; } = [];

        public void Write(AppLogEntry entry) => Entries.Add(entry);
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
