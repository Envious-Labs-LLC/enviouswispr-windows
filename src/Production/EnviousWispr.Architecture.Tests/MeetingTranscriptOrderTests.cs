using System.Reflection;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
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
    private readonly ChangingHistory _seen;
    private readonly MeetingCoordinator _coordinator;
    private ITranscriptionEngine _engine = new TurnEngine();
    private FinalAsrEngine _kind = FinalAsrEngine.Parakeet;

    public MeetingTranscriptOrderTests()
    {
        _store = new(Path.Combine(_root, "Meetings"));
        _history = new(Path.Combine(_root, "history.db"));
        var seen = DispatchProxy.Create<IHistoryStore, ChangingHistory>();
        _seen = (ChangingHistory)(object)seen;
        _seen.Inner = _history;
        _coordinator = new(new MeetingCoordinatorEnvironment(
            new WasapiMeetingRecorder(_captures, TimeProvider.System), _store, seen, _arbiter,
            () => _engine, () => _kind, _ => Task.FromResult<AudioDeviceId?>(null),
            () => [], MeetingWaveMixer.ReadMono16KhzWav, () => false, () => _arbiter.CurrentBackgroundToken, () => 30));
    }

    [Theory]
    // Small gets each side cut in the middle of its pauses, every second of it. Large, worse when cut, gets it whole.
    [InlineData(FinalAsrEngine.CohereSmall, "10,6,6,6",
        "[00:00] Call audio: First question?|[00:04] You: First answer.|[00:08] Call audio: Second question?|[00:12] You: Second answer.")]
    [InlineData(FinalAsrEngine.CohereLarge, "16,12", null)]
    public async Task ACohereCallLosesNoSoundToItsCuts(FinalAsrEngine kind, string sent, string? transcript)
    {
        var engine = new StretchEngine { Model = kind == FinalAsrEngine.CohereSmall ? CohereModelIds.Small : CohereModelIds.Large };
        (_engine, _kind) = (engine, kind);
        var start = await _coordinator.StartMeetingAsync("Call");
        // Four seconds each, taking turns: the call, then the microphone, and again.
        foreach (var (mic, system) in new[] { (0f, 0.1f), (0.4f, 0f), (0f, 0.15f), (0.45f, 0f) })
        {
            _captures.Mic!.Emit(4, mic);
            _captures.System!.Emit(4, system);
        }

        await _coordinator.StopMeetingAsync();
        await _coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(sent, string.Join(',', engine.Seconds));
        if (transcript is not null)
        {
            Assert.Equal(
                transcript.Replace("|", Environment.NewLine, StringComparison.Ordinal),
                (await _store.TryGetAsync(start.Record!.Id))!.TranscriptText);
        }
    }

    [Fact]
    public async Task ManyWordsOnAShortSoundStayInTheirOwnPartWithoutOverlap()
    {
        // A second of sound, four quiet, and the same again. Forty words need eight seconds, more than a part has.
        (_engine, _kind) = (new StretchEngine { Always = string.Join(' ', Enumerable.Repeat("word", 40)) }, FinalAsrEngine.CohereSmall);
        var start = await _coordinator.StartMeetingAsync("Call");
        foreach (var level in new[] { 0.4f, 0f, 0.4f, 0f })
        {
            _captures.Mic!.Emit(level > 0 ? 1 : 4, level);
        }

        await _coordinator.StopMeetingAsync();
        await _coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var turns = (await _store.TryGetAsync(start.Record!.Id))!.Turns;
        Assert.Equal(2, turns.Count);
        // Each is widened to its part's edges, the cut in the middle of the pause between them, and no further.
        // Times are counted from the first sound, which the recorder stamps a few milliseconds in.
        Assert.Equal(10_000L, turns[1].EndMs - turns[0].StartMs);
        Assert.InRange(turns[0].EndMs - turns[0].StartMs, 2_900, 3_100);
        Assert.Equal(turns[0].EndMs, turns[1].StartMs);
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

    // When this fails, another program's sound after the call stands in the transcript as somebody's words.
    [Fact]
    public async Task ABlipAfterTheCallLetGoOfTheMicrophoneIsLeftOutAlsoWhenTranscribedAgain()
    {
        var start = await _coordinator.StartMeetingAsync("Call");
        var released = _coordinator.ActiveStartedAtUtc!.Value.AddSeconds(10);
        _captures.Mic!.Emit(40, 0.4f);
        _captures.System!.Emit(40, 0.2f);
        await _coordinator.StopMeetingAsync(released);
        await _coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // The call's second line starts ten seconds after the release; the microphone's own stays.
        var kept = string.Join(Environment.NewLine,
            "[00:05] Call audio: First question?", "[00:10] You: First answer. Second answer.");
        var record = (await _store.TryGetAsync(start.Record!.Id))!;
        Assert.InRange(record.MicReleasedMs!.Value, 9_900, 10_100);
        Assert.Equal(kept, record.TranscriptText);
        Assert.Single(record.SystemSegments);

        Assert.True(await _coordinator.TranscribeAgainAsync(record.Id));
        await _coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(kept, (await _store.TryGetAsync(record.Id))!.TranscriptText);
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
    [InlineData(null, null, "Tuesday Launch Sync")]
    [InlineData(null, "My own name", "My own name")]
    [InlineData("Zoom call", null, "Tuesday Launch Sync")] // the app's own name for a detected call
    [InlineData(null, "Zoom call", "Zoom call")] // the same words, typed by the person
    [InlineData("Call with Sam", null, "Call with Sam")]
    public async Task HistoryTakesTheSummaryTitleOnlyWhereThePersonTypedNone(string? detected, string? typed, string listed)
    {
        var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
            with { State = MeetingLifecycleState.Ready, TranscriptText = "[00:00] You: Let us launch Tuesday.", Title = detected };
        await _store.SaveRecordAsync(record);
        await _history.AddAsync(MeetingCoordinator.BuildHistoryEntry(record), 30, DateTimeOffset.UtcNow);
        if (typed is not null)
        {
            await _coordinator.RenameMeetingAsync(record.Id, typed);
        }
        var service = new MeetingSummaryService(_store, () => new MeetingPreferences(PolishProvider.OpenAI, "gpt-4o"),
            _ => new TitleProvider(), _coordinator.ApplySummaryHeaderAsync);

        Assert.True((await service.GenerateSummaryAsync(record.Id)).Succeeded);

        Assert.Equal(listed, (await _history.GetAsync(record.HistoryEntryId))!.TargetAppName);
    }

    // "Write again" shows the new summary beside the old one: the name and the line stay until "Keep new" (#907).
    [Theory]
    [InlineData(true, "Title: Pricing call\nSubtitle: The price changes.", "Pricing call", "The price changes.")]
    [InlineData(false, "Title: Pricing call\nSubtitle: The price changes.", "Zoom call", "The price stays.")]
    [InlineData(true, "", "Zoom call", null)] // a new summary without a line leaves none behind
    public async Task TheSummarysNameAndLineFollowTheSummaryThatIsKept(bool keepNew, string second, string name, string? line)
    {
        var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
            with { State = MeetingLifecycleState.Ready, TranscriptText = "[00:00] You: The price.", Title = "Zoom call" };
        await _store.SaveRecordAsync(record);
        await _history.AddAsync(MeetingCoordinator.BuildHistoryEntry(record), 30, DateTimeOffset.UtcNow);
        var answers = new Queue<string>(["Subtitle: The price stays.\n\n## Overview\nOld.", $"{second}\n\n## Overview\nNew."]);
        var service = new MeetingSummaryService(_store, () => new MeetingPreferences(PolishProvider.OpenAI, "gpt-4o"),
            _ => new AnswerProvider(answers.Dequeue()), _coordinator.ApplySummaryHeaderAsync);

        Assert.True((await service.GenerateSummaryAsync(record.Id)).Succeeded);
        Assert.Equal("The price stays.", await _store.LoadSummaryLineAsync(record.Id));
        Assert.Equal("## Overview\nOld.", await _store.LoadSummaryAsync(record.Id));
        Assert.Equal("The price stays.", (await _history.GetAsync(record.HistoryEntryId))!.SearchKeywords);

        Assert.True((await service.GenerateSummaryAsync(record.Id)).Succeeded);
        // Only offered so far: nothing on the meeting has changed.
        Assert.Equal("The price stays.", await _store.LoadSummaryLineAsync(record.Id));
        Assert.Equal("Zoom call", (await _history.GetAsync(record.HistoryEntryId))!.TargetAppName);

        if (keepNew)
        {
            Assert.True(await service.AcceptCandidateAsync(record.Id));
        }
        else
        {
            await service.KeepCurrentAsync(record.Id);
        }

        var listed = (await _history.GetAsync(record.HistoryEntryId))!;
        Assert.Equal(name, listed.TargetAppName);
        Assert.Equal(line, await _store.LoadSummaryLineAsync(record.Id));
        Assert.Equal(line, listed.SearchKeywords);
        // A History file that has to be rebuilt finds the meeting by the same words.
        var rebuilt = MeetingCoordinator.BuildSavedHistoryEntries(
            await _store.LoadAllAsync(), id => _store.LoadSummaryLineAsync(id).GetAwaiter().GetResult());
        Assert.Equal(line, Assert.Single(rebuilt).SearchKeywords);
    }

    // When this fails, the words a person had AI polish write again and kept in History are gone without a word.
    [Theory]
    [InlineData(null, "Pricing call", "The price stays.")]
    [InlineData("My own name", "My own name", null)]
    public async Task ASummaryOrANewNameKeepsTheTextKeptInHistory(string? renamed, string name, string? line)
    {
        var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
            with { State = MeetingLifecycleState.Ready, TranscriptText = "[00:00] You: um the price.", Title = "Zoom call" };
        await _store.SaveRecordAsync(record);
        await _history.AddAsync(MeetingCoordinator.BuildHistoryEntry(record), 30, DateTimeOffset.UtcNow);
        Assert.True((await _history.UpdateRepolishedAsync(
            record.HistoryEntryId, record.TranscriptText!, "[00:00] You: The price.", true, "openai", "gpt-4o")).Succeeded);

        if (renamed is not null)
        {
            Assert.True(await _coordinator.RenameMeetingAsync(record.Id, renamed));
        }
        else
        {
            var service = new MeetingSummaryService(_store, () => new MeetingPreferences(PolishProvider.OpenAI, "gpt-4o"),
                _ => new AnswerProvider("Title: Pricing call\nSubtitle: The price stays.\n## Overview\nOld."),
                _coordinator.ApplySummaryHeaderAsync);
            Assert.True((await service.GenerateSummaryAsync(record.Id)).Succeeded);
        }

        var listed = (await _history.GetAsync(record.HistoryEntryId))!;
        Assert.Equal(
            ("[00:00] You: The price.", true, "openai", name, line),
            (listed.Text, listed.WasPolished, listed.PolishProviderId, listed.TargetAppName, listed.SearchKeywords));
    }

    // The row changes while its new name is being saved: newer words stay, and a row deleted meanwhile stays away.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewNameNeverWritesOverARowThatChangedMeanwhile(bool thenDeleted)
    {
        var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
            with { State = MeetingLifecycleState.Ready, TranscriptText = "as heard" };
        await _store.SaveRecordAsync(record);
        await _history.AddAsync(MeetingCoordinator.BuildHistoryEntry(record), 30, DateTimeOffset.UtcNow);
        var id = record.HistoryEntryId;
        await _history.UpdateRepolishedAsync(id, "as heard", "kept first", true, "openai", "gpt-4o");
        _seen.DuringFirstReplace = async replace =>
        {
            await _history.UpdateRepolishedAsync(id, "kept first", "kept second", true, "openai", "gpt-4o");
            var answer = await replace();
            Assert.Equal(HistoryRepolishUpdateStatus.Stale, answer.Status);
            if (thenDeleted)
            {
                await _history.DeleteAsync(id);
            }

            return answer;
        };

        Assert.True(await _coordinator.RenameMeetingAsync(record.Id, "My own name"));

        var listed = await _history.GetAsync(id);
        Assert.Null(_seen.DuringFirstReplace);
        Assert.Equal(thenDeleted ? null : ("kept second", "My own name"),
            listed is null ? null : ((string, string?)?)(listed.Text, listed.TargetAppName));
    }

    [Fact]
    public async Task ALineAloneDoesNotBringBackARowRemovedFromHistory()
    {
        var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
            with { State = MeetingLifecycleState.Ready, TranscriptText = "[00:00] You: The price.", Title = "My name" };
        await _store.SaveRecordAsync(record);
        var service = new MeetingSummaryService(_store, () => new MeetingPreferences(PolishProvider.OpenAI, "gpt-4o"),
            _ => new AnswerProvider("Title: Pricing call\nSubtitle: The price stays.\n## Overview\nOld."),
            _coordinator.ApplySummaryHeaderAsync);

        Assert.True((await service.GenerateSummaryAsync(record.Id)).Succeeded);

        Assert.Equal("The price stays.", await _store.LoadSummaryLineAsync(record.Id));
        Assert.Equal("My name", (await _store.TryGetAsync(record.Id))!.Title);
        Assert.Null(await _history.GetAsync(record.HistoryEntryId));
    }

    [Fact]
    public void AMeetingStillBeingTranscribedDoesNotRepeatItsNameInItsWords()
    {
        var entry = MeetingCoordinator.BuildHistoryEntry(
            MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet, "Weekly sync")
                with { State = MeetingLifecycleState.Queued });

        Assert.Equal(("Weekly sync", "Transcribing meeting..."), (entry.TargetAppName, entry.Text));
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

    /// <summary>The real History, with one chance to change a row while the coordinator is writing to it.</summary>
    public class ChangingHistory : DispatchProxy
    {
        public IHistoryStore Inner { get; set; } = null!;

        public Func<Func<Task<HistoryRepolishUpdateResult>>, Task<HistoryRepolishUpdateResult>>? DuringFirstReplace { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IHistoryStore.ReplaceAsync) && DuringFirstReplace is { } during)
            {
                DuringFirstReplace = null;
                return during(() => (Task<HistoryRepolishUpdateResult>)targetMethod.Invoke(Inner, args)!);
            }

            return targetMethod.Invoke(Inner, args);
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

        public string Model { get; init; } = CohereModelIds.Small;

        public string? Always { get; init; }

        public string EngineId => $"{Model}:cpu:in-process";

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Seconds.Add(audio.Samples.Length / 16_000.0);
            var text = Always ?? (int)Math.Round(audio.Samples.Span.ToArray().Max() * 20) switch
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

    private sealed class AnswerProvider(string answer) : IPromptCompletionProvider
    {
        public string ProviderId => "fake";

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<PromptCompletionResult> CompletePromptAsync(string systemPrompt, string userMessage, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PromptCompletionResult(PromptCompletionStatus.Succeeded, answer));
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
