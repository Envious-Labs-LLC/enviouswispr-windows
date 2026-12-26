using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.PostProcessing;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

public sealed class MeetingTranscriptOrderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ew-661-").FullName;
    private readonly Captures _captures = new();
    private readonly RuntimeResourceArbiter _arbiter = new();
    private readonly MeetingStore _store;
    private readonly SqliteHistoryStore _history;
    private readonly MeetingCoordinator _coordinator;
    private ITranscriptionEngine _engine = new TurnEngine();
    private FinalAsrEngine _kind = FinalAsrEngine.Parakeet;

    public MeetingTranscriptOrderTests()
    {
        _store = new(Path.Combine(_root, "Meetings"));
        _history = new(Path.Combine(_root, "history.db"));
        _coordinator = new(new MeetingCoordinatorEnvironment(
            new WasapiMeetingRecorder(_captures, TimeProvider.System), _store, _history, _arbiter,
            () => _engine, () => _kind, _ => Task.FromResult<AudioDeviceId?>(null),
            () => [], MeetingWaveMixer.ReadMono16KhzWav, () => false, () => _arbiter.CurrentBackgroundToken, () => 30));
    }

    [Fact]
    public async Task ACohereCallIsSentOneStretchOfSpeechAtATimeSoItReadsInTheOrderSpoken()
    {
        var engine = new StretchEngine();
        (_engine, _kind) = (engine, FinalAsrEngine.CohereSmall);
        var start = await _coordinator.StartMeetingAsync("Call");
        // Four seconds each, taking turns: the call, then the microphone, and again.
        foreach (var (mic, system) in new[] { (0f, 0.1f), (0.4f, 0f), (0f, 0.15f), (0.45f, 0f) })
        {
            _captures.Mic!.Emit(4, mic);
            _captures.System!.Emit(4, system);
        }

        await _coordinator.StopMeetingAsync();
        await _coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            string.Join(Environment.NewLine, "[00:00] Call audio: First question?", "[00:04] You: First answer.",
                "[00:08] Call audio: Second question?", "[00:12] You: Second answer."),
            (await _store.TryGetAsync(start.Record!.Id))!.TranscriptText);
        // The quiet around each stretch is not sent: four seconds of speech and 200 ms either side of it.
        Assert.Equal(4, engine.Seconds.Count);
        Assert.All(engine.Seconds, seconds => Assert.InRange(seconds, 4.0, 4.5));
    }

    [Fact]
    public async Task EachAnswerComesAfterItsQuestionAndAPauseAloneMakesNoSecondBlock()
    {
        var start = await _coordinator.StartMeetingAsync("Call");
        _captures.Mic!.Emit(40, 0.4f);
        _captures.System!.Emit(40, 0.2f);
        await _coordinator.StopMeetingAsync();
        await _coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            string.Join(Environment.NewLine, "[00:05] Call audio: First question?", "[00:10] You: First answer.",
                "[00:20] Call audio: Second question?", "[00:30] You: Second answer."),
            (await _store.TryGetAsync(start.Record!.Id))!.TranscriptText);
    }

    [Theory]
    // An engine can time the "?" after the pause, which must not hide it.
    [InlineData("Really? Yes.", "Really?|Yes.", " Really", "?", " Yes.")]
    [InlineData("こんにちは。元気ですか。", "こんにちは。|元気ですか。", "こんにちは", "。", "元気ですか。")]
    [InlineData("終わった。3人が帰った。", "終わった。|3人が帰った。", "終わった", "。", "3人が帰った。")]
    public void APauseSplitsASideIntoStretchesOfSpeech(string said, string stretches, string first, string mark, string last)
    {
        var turns = MeetingTextUtilities.SplitAtPauses(MeetingTrackKind.System, said,
            [Token(first, 0), Token(mark, 3), Token(last, 3.4)], 60_000, 70_000);

        Assert.Equal(stretches.Split('|'), turns.Select(turn => turn.Text));
        Assert.Equal([60_000L, 63_400L], turns.Select(turn => turn.StartMs));
        // Read as one block again, the text is as the engine wrote it.
        Assert.Equal($"[01:00] Call audio: {said}", MeetingTextUtilities.ComposePlainTranscript(turns));
    }

    [Fact]
    public void AQuoteMarkTimedApartDoesNotMoveAStretchToTheStartOfItsMinute() =>
        Assert.Equal(80_000, Assert.Single(MeetingTextUtilities.SplitAtPauses(MeetingTrackKind.System, "« Oui.",
            [Token("«", 20), Token(" Oui.", 20)], 60_000, 120_000)).StartMs);

    [Fact]
    public void SubtitlesShowBothPeopleOnTheirWordsAndLongEnoughToRead()
    {
        var long_ = string.Join(' ', Enumerable.Repeat("my answer goes on", 10));
        MeetingTranscriptTurn[] turns =
        [
            .. Turns(MeetingTrackKind.Microphone, long_, [.. long_.Split(' ').Select((word, i) => Token(" " + word, i * 0.5))])
                .Concat(Turns(MeetingTrackKind.System, "Yes. Right.", [Token("Yes.", 4), Token("Right.", 9)]))
                .OrderBy(turn => turn.StartMs),
        ];
        var (body, speakers, sidecar) = MeetingTextUtilities.BuildSubtitleInputs(turns, 30_000);

        foreach (var format in new[] { SubtitleFormat.Srt, SubtitleFormat.Vtt })
        {
            var cues = SubtitleExporter.Export(body, body, sidecar, SubtitleTextMode.Cleaned, format,
                includeSpeakerNames: true, mediaEndMs: sidecar!.MediaEndMs, speakers: speakers).Value!.Cues;

            Assert.All(cues, cue => Assert.InRange(cue.EndMs - cue.StartMs, 1_000, 7_000));
            Assert.Equal(cues.Select(cue => cue.StartMs).Order(), cues.Select(cue => cue.StartMs));
            Assert.Equal([4_000, 9_000], cues.Where(cue => cue.Lines[0].StartsWith("Call audio", StringComparison.Ordinal)).Select(cue => cue.StartMs));
        }
    }

    [Theory]
    [InlineData(null, "Tuesday Launch Sync")]
    [InlineData("My own name", "My own name")]
    public async Task HistoryTakesTheSummaryTitleOnlyWhereThePersonTypedNone(string? typed, string listed)
    {
        var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
            with { State = MeetingLifecycleState.Ready, TranscriptText = "[00:00] You: Let us launch Tuesday." };
        await _store.SaveRecordAsync(record);
        await _coordinator.RenameMeetingAsync(record.Id, typed);
        var service = new MeetingSummaryService(_store, () => new MeetingPreferences(PolishProvider.OpenAI, "gpt-4o"),
            _ => new TitleProvider(), _coordinator.ApplySuggestedTitleAsync);

        Assert.True((await service.GenerateSummaryAsync(record.Id)).Succeeded);

        Assert.Equal(listed, (await _history.GetAsync(record.HistoryEntryId))!.TargetAppName);
    }

    public void Dispose()
    {
        _coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _history.Dispose();
        _store.Dispose();
        _arbiter.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static TranscriptTokenTiming Token(string text, double second) =>
        new(text, TimeSpan.FromSeconds(second), TimeSpan.FromSeconds(second + 0.3));

    private static IReadOnlyList<MeetingTranscriptTurn> Turns(MeetingTrackKind track, string said, TranscriptTokenTiming[] tokens) =>
        MeetingTextUtilities.SplitAtPauses(track, said, tokens, 0, 30_000);

    // Loud audio is the microphone, quiet audio the call. Word times only when asked, as Whisper does.
    private sealed class TurnEngine : ITranscriptionEngine
    {
        public string EngineId => $"{ParakeetModelIds.Final}:cpu:in-process";

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            var mine = audio.Samples.Span.ToArray().Max() > 0.3f;
            var (text, seconds) = mine
                ? ("First answer. Second answer.", new[] { 10.0, 10.4, 30.0, 33.0 })
                : ("First question? Second question?", new[] { 5.0, 5.4, 20.0, 20.4 });
            var words = text.Split(' ').Select((word, i) => Token(" " + word, seconds[i])).ToArray();
            return Task.FromResult(new Transcript(audio.SessionId, text, EngineId, audio.WantsWordTimes ? words : []));
        }
    }

    // As Cohere does, gives no word times. What it heard is told by how loud the audio is.
    private sealed class StretchEngine : ITranscriptionEngine
    {
        public List<double> Seconds { get; } = [];

        public string EngineId => $"{CohereModelIds.Small}:cpu:in-process";

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Seconds.Add(audio.Samples.Length / 16_000.0);
            var text = (int)Math.Round(audio.Samples.Span.ToArray().Max() * 20) switch
            {
                2 => "First question?",
                3 => "Second question?",
                8 => "First answer.",
                _ => "Second answer.",
            };
            return Task.FromResult(new Transcript(audio.SessionId, text, EngineId, []));
        }
    }

    private sealed class TitleProvider : IPromptCompletionProvider
    {
        public string ProviderId => "fake";

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<PromptCompletionResult> CompletePromptAsync(string systemPrompt, string userMessage, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PromptCompletionResult(PromptCompletionStatus.Succeeded, "Title: Tuesday Launch Sync\n\n## Overview\nLaunch Tuesday."));
    }

    private sealed class Captures : IMeetingTrackCaptureFactory
    {
        public Capture? Mic { get; private set; }

        public Capture? System { get; private set; }

        public Task<IMeetingTrackCapture> CreateMicrophoneAsync(AudioDeviceId? preferredDeviceId, CancellationToken cancellationToken) =>
            Task.FromResult<IMeetingTrackCapture>(Mic = new Capture());

        public Task<IMeetingTrackCapture> CreateLoopbackAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IMeetingTrackCapture>(System = new Capture());
    }

    private sealed class Capture : IMeetingTrackCapture
    {
        public event EventHandler<ReadOnlyMemory<float>>? SamplesAvailable;

        public event EventHandler<Exception?>? Stopped;

        public void Start()
        {
        }

        public void Stop() => Stopped?.Invoke(this, null);

        public void Emit(int seconds, float amplitude) => SamplesAvailable?.Invoke(
            this, Enumerable.Range(0, seconds * 16_000).Select(i => MathF.Sin(i * 0.08f) * amplitude).ToArray());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
