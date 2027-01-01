using System.Text.Json.Nodes;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Summaries the app writes by itself when a meeting ends: what is owed, and what may be sent (#904).</summary>
public sealed class MeetingAutoSummaryTests
{
    private static readonly MeetingPreferences Local =
        new(PolishProvider.Ollama, "qwen3:4b", WriteSummaryWhenMeetingEnds: true);

    [Fact]
    public async Task EveryOwedSummaryIsWrittenOnceOldestFirstAndAFailedOneSaysWhyOnItsMeeting()
    {
        await WithWorldAsync(async world =>
        {
            var newer = await world.AddAsync("second meeting", minutesAgo: 1);
            var older = await world.AddAsync("first meeting", minutesAgo: 9);
            world.Provider.Answers = message => message.Contains("second meeting", StringComparison.Ordinal)
                ? new PromptCompletionResult(PromptCompletionStatus.TimedOut)
                : new PromptCompletionResult(PromptCompletionStatus.Succeeded, "- done");

            await world.Writer.WakeAsync().WaitAsync(Limit);
            // The next start of the app finds nothing owed, so a failed one is not tried again by itself.
            await world.NewWriter().WakeAsync().WaitAsync(Limit);

            Assert.Equal(2, world.Provider.Sent.Count);
            Assert.Contains("first meeting", world.Provider.Sent[0], StringComparison.Ordinal);
            Assert.Equal("- done", await world.Store.LoadSummaryAsync(older));
            Assert.Equal((false, null, null), await world.MarkAsync(older));
            Assert.Equal((false, null, MeetingSummaryFailureReason.TimedOut), await world.MarkAsync(newer));
        });
    }

    // Any error at all: one that got through would reach the window's queue, close the app, and leave the meeting
    // owed to do the same at the next start.
    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task AnUnexpectedErrorIsAFailedTryOnItsMeetingAndTheNextOneIsStillWritten(Type error)
    {
        await WithWorldAsync(async world =>
        {
            var newer = await world.AddAsync("second meeting", minutesAgo: 1);
            var older = await world.AddAsync("first meeting", minutesAgo: 9);
            world.Provider.Answers = message => message.Contains("first meeting", StringComparison.Ordinal)
                ? throw (Exception)Activator.CreateInstance(error)!
                : new PromptCompletionResult(PromptCompletionStatus.Succeeded, "- done");

            await world.Writer.WakeAsync().WaitAsync(Limit);

            Assert.Equal((false, null, MeetingSummaryFailureReason.Failed), await world.MarkAsync(older));
            Assert.Equal("- done", await world.Store.LoadSummaryAsync(newer));
            Assert.Equal(error, Assert.Single(world.Faults).GetType());
        });
    }

    [Fact]
    public async Task OnlyASummaryNobodyPressedForIsAskedOfTheAutomaticProvider()
    {
        await WithWorldAsync(async world =>
        {
            var meeting = await world.AddAsync("we talked");

            world.Provider.Answers = _ => new PromptCompletionResult(
                PromptCompletionStatus.Succeeded, "Subtitle: We talked it over.\n- done");

            await world.Writer.WakeAsync().WaitAsync(Limit);
            Assert.Equal((0, 1), (world.Pressed, world.ByItself));
            Assert.Equal(["We talked it over."], world.Lines);

            await world.PressAsync(meeting).WaitAsync(Limit);
            Assert.Equal((1, 1), (world.Pressed, world.ByItself));
        });
    }

    [Fact]
    public async Task ATryWhoseEndCouldNotBeSavedIsNotMadeAgainBeforeTheNextStart()
    {
        await WithWorldAsync(async world =>
        {
            await world.AddAsync("we talked");
            var tries = 0;
            var writer = world.NewWriter(_ => ++tries > 0
                ? throw new IOException("the disk is full")
                : Task.FromResult(MeetingAutoSummaryResult.Ran));

            await writer.WakeAsync().WaitAsync(Limit);
            await writer.WakeAsync().WaitAsync(Limit);

            Assert.Equal(1, tries);
        });
    }

    [Fact]
    public async Task ASummaryStoppedByQuittingIsStillOwedAndTheNextStartWritesIt()
    {
        await WithWorldAsync(async world =>
        {
            var meeting = await world.AddAsync("we talked");
            world.HoldFirstRequest();
            var writing = world.Writer.WakeAsync();
            await world.Provider.FirstRequest.Task.WaitAsync(Limit);

            await world.Quit.CancelAsync();
            await writing.WaitAsync(Limit);
            Assert.Equal((true, World.Key, null), await world.MarkAsync(meeting));

            world.Quit = new CancellationTokenSource();
            await world.NewWriter().WakeAsync().WaitAsync(Limit);
            Assert.Equal((false, null, null), await world.MarkAsync(meeting));
        });
    }

    [Theory]
    // The switch turned off, or the summaries moved to a cloud service, while one waits for a dictation to end.
    [InlineData(false, PolishProvider.Ollama)]
    [InlineData(true, PolishProvider.OpenAI)]
    public async Task AWaitingSummaryThatIsNoLongerWantedSendsNothing(bool switchOn, PolishProvider chosen)
    {
        await WithWorldAsync(async world =>
        {
            var meeting = await world.AddAsync("we talked");
            world.Dictating = true;
            var writing = world.Writer.WakeAsync();
            await world.Waiting.Task.WaitAsync(Limit);

            world.Preferences = Local with { SummaryProvider = chosen, SummaryModelId = chosen == PolishProvider.Ollama ? "qwen3:4b" : null, WriteSummaryWhenMeetingEnds = switchOn };
            if (!switchOn)
            {
                await world.Writer.SwitchedOffAsync();
            }

            world.Dictating = false;
            await writing.WaitAsync(Limit);

            Assert.Empty(world.Provider.Sent);
            Assert.Equal((false, null, null), await world.MarkAsync(meeting));
        });
    }

    [Fact]
    public async Task ADictationStopsALocalSummaryWhichCountsAsStartedAndIsAskedForAgainAfterTheSwitchGoesOff()
    {
        await WithWorldAsync(async world =>
        {
            var meeting = await world.AddAsync("we talked");
            var stopped = world.HoldFirstRequest();
            var writing = world.Writer.WakeAsync();
            await world.Provider.FirstRequest.Task.WaitAsync(Limit);

            world.Dictating = true;
            await stopped.Task.WaitAsync(Limit);
            world.Preferences = Local with { WriteSummaryWhenMeetingEnds = false };
            await world.Writer.SwitchedOffAsync();
            Assert.Single(world.Provider.Sent);
            world.Dictating = false;
            await writing.WaitAsync(Limit);

            Assert.Equal(2, world.Provider.Sent.Count);
            Assert.Equal("- done", await world.Store.LoadSummaryAsync(meeting));
        });
    }

    [Fact]
    public async Task AMeetingThatAlreadyHasASummaryKeepsItAndIsNotAskedFor()
    {
        await WithWorldAsync(async world =>
        {
            var meeting = await world.AddAsync("we talked");
            await world.Store.SaveSummaryAsync(meeting, "mine");

            await world.Writer.WakeAsync().WaitAsync(Limit);

            Assert.Empty(world.Provider.Sent);
            Assert.Equal("mine", await world.Store.LoadSummaryAsync(meeting));
            Assert.Null(await world.Store.LoadSummaryCandidateAsync(meeting));
        });
    }

    // A meeting recorded before summaries wrote themselves has words and no mark (#919).
    [Fact]
    public async Task AMeetingThatWasNeverMarkedIsNotSummarizedAndNothingIsWithNoServiceChosen()
    {
        await WithWorldAsync(async world =>
        {
            var earlier = await world.AddAsync("an earlier talk");
            await world.Store.UpdateAsync(earlier, record => record with { SummaryPending = false, SummaryPendingFor = null });
            await world.Writer.WakeAsync().WaitAsync(Limit);

            world.Preferences = new MeetingPreferences();
            var owed = await world.AddAsync("we talked");
            await world.NewWriter().WakeAsync().WaitAsync(Limit);

            Assert.Empty(world.Provider.Sent);
            Assert.Null(MeetingSummaryProviderFactory.Destination(world.Preferences, AppSettings.Default.Preferences.Polish));
            Assert.Equal((false, null, null), await world.MarkAsync(owed));
        });
    }

    [Theory]
    [InlineData(PolishProvider.Ollama, "qwen3:4b", null, true)]
    [InlineData(PolishProvider.Ollama, "qwen3:4b", "http://127.0.0.1:11434", true)]
    [InlineData(PolishProvider.Ollama, "qwen3:4b", "http://someone:hidden@192.168.1.5:11434/x?token=hidden", false)]
    [InlineData(PolishProvider.Ollama, "gpt-oss:120b-cloud", null, false)]
    [InlineData(PolishProvider.OpenAI, null, null, false)]
    public void WhereASummaryGoesHoldsNoNameOrPasswordAndOnlyAModelOnThisPcCountsAsLocal(
        PolishProvider provider, string? model, string? address, bool onThisPc)
    {
        var destination = MeetingSummaryProviderFactory.Destination(
            new MeetingPreferences(provider, model, SummaryOllamaEndpoint: address), AppSettings.Default.Preferences.Polish);

        Assert.Equal(onThisPc, destination!.OnThisPc);
        Assert.DoesNotContain("someone", destination.Key, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden", destination.Key, StringComparison.Ordinal);
    }

    [Fact]
    public void AnApiKeyAndAChatGptSubscriptionAreTwoPlaces()
    {
        var chosen = new MeetingPreferences(PolishProvider.OpenAI, "gpt-5.1");
        string Key(OpenAiAuthMode mode) => MeetingSummaryProviderFactory.Destination(
            chosen, AppSettings.Default.Preferences.Polish with { OpenAiAuthMode = mode })!.Key;

        Assert.NotEqual(Key(OpenAiAuthMode.ApiKey), Key(OpenAiAuthMode.ChatGptPlan));
    }

    [Fact]
    public async Task AWaitThatTheSwitchEndsLetsGoWhileTheDictationStillRuns()
    {
        await WithWorldAsync(async world =>
        {
            await world.AddAsync("we talked");
            var stopped = world.HoldFirstRequest();
            var writing = world.Writer.WakeAsync();
            await world.Provider.FirstRequest.Task.WaitAsync(Limit);
            world.Dictating = true;
            await stopped.Task.WaitAsync(Limit);

            // The service chosen changes while the stopped one waits: it ends without the dictation ending.
            world.Preferences = Local with { SummaryModelId = "qwen3:14b" };
            await writing.WaitAsync(Limit);

            Assert.Single(world.Provider.Sent);
        });
    }

    [Fact]
    public async Task TheSwitchIsOnUntilSomebodyTurnsItOff()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            Assert.True(AppSettings.FreshInstall.Preferences.EffectiveMeetings.WriteSummaryWhenMeetingEnds);
            var off = AppSettings.Default with
            {
                Preferences = AppSettings.Default.Preferences with { Meetings = Local with { WriteSummaryWhenMeetingEnds = false } },
            };
            await new JsonSettingsStore(path).SaveAsync(off);
            var reread = await new JsonSettingsStore(path).LoadAsync();
            Assert.False(reread.Settings.Preferences.EffectiveMeetings.WriteSummaryWhenMeetingEnds);

            var file = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            file["schemaVersion"] = 50;
            Assert.True(file["preferences"]!["meetings"]!.AsObject().Remove("writeSummaryWhenMeetingEnds"));
            await File.WriteAllTextAsync(path, file.ToJsonString());

            var older = await new JsonSettingsStore(path).LoadAsync();
            Assert.True(older.Settings.Preferences.EffectiveMeetings.WriteSummaryWhenMeetingEnds);
            Assert.Equal("qwen3:4b", older.Settings.Preferences.EffectiveMeetings.SummaryModelId);
        });
    }

    private static TimeSpan Limit => TimeSpan.FromSeconds(30);

    private static Task WithWorldAsync(Func<World, Task> test) =>
        JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            await test(new World(store));
        });

    private sealed class World
    {
        private readonly MeetingSummaryService _service;

        public World(MeetingStore store)
        {
            Store = store;
            _service = new MeetingSummaryService(
                store,
                () => Preferences,
                _ => { Pressed++; return Provider; },
                (_, _, line, _, _) =>
                {
                    Lines.Add(line);
                    return Task.CompletedTask;
                },
                createAutomaticProvider: _ => { ByItself++; return Provider; },
                onFault: Faults.Add);
            Writer = NewWriter();
        }

        public MeetingStore Store { get; }

        public FakeProvider Provider { get; } = new();

        public MeetingAutoSummaryWriter Writer { get; }

        public volatile bool Dictating;

        /// <summary>How often a provider was made for a press of the button, and for a summary nobody pressed for.</summary>
        public int Pressed { get; private set; }

        public int ByItself { get; private set; }

        public List<Exception> Faults { get; } = [];

        public List<string?> Lines { get; } = [];

        public Task<MeetingSummaryOutcome> PressAsync(Guid meetingId) => _service.GenerateSummaryAsync(meetingId);

        /// <summary>Completes when a summary has found a dictation running and is waiting for its end.</summary>
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MeetingPreferences Preferences { get; set; } = Local;

        public CancellationTokenSource Quit { get; set; } = new();

        public static string Key => Destination(Local)!.Key;

        public MeetingAutoSummaryWriter NewWriter(
            Func<MeetingAutoSummaryRun, Task<MeetingAutoSummaryResult>>? write = null) => new(
            new MeetingAutoSummaryEnvironment(
                Store,
                () => Preferences,
                Destination,
                () =>
                {
                    if (Dictating)
                    {
                        Waiting.TrySetResult();
                    }

                    return Dictating;
                },
                () => false,
                () => CancellationToken.None,
                TimeSpan.FromMilliseconds(5)),
            write ?? (async run =>
            {
                try
                {
                    await _service.GenerateSummaryAsync(run.MeetingId, null, run, Quit.Token);
                    return MeetingAutoSummaryResult.Ran;
                }
                catch (OperationCanceledException)
                {
                    return MeetingAutoSummaryResult.CannotWrite;
                }
            }));

        public async Task<Guid> AddAsync(string said, int minutesAgo = 0)
        {
            var record = MeetingRecord.CreateNew(
                    Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-minutesAgo), FinalAsrEngine.Parakeet)
                with
                {
                    State = MeetingLifecycleState.Ready,
                    TranscriptText = said,
                    SummaryPending = true,
                    SummaryPendingFor = Key,
                };
            await Store.SaveRecordAsync(record);
            return record.Id;
        }

        public async Task<(bool, string?, MeetingSummaryFailureReason?)> MarkAsync(Guid meetingId)
        {
            var record = (await Store.TryGetAsync(meetingId))!;
            return (record.SummaryPending, record.SummaryPendingFor, record.SummaryFailure);
        }

        /// <summary>The first request is answered only by being cancelled; the result completes when it is.</summary>
        public TaskCompletionSource HoldFirstRequest()
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Provider.Held = cancelled;
            return cancelled;
        }

        private static MeetingSummaryDestination? Destination(MeetingPreferences meetings) =>
            MeetingSummaryProviderFactory.Destination(meetings, AppSettings.Default.Preferences.Polish);
    }

    private sealed class FakeProvider : IPromptCompletionProvider
    {
        public List<string> Sent { get; } = [];

        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource? Held { get; set; }

        public Func<string, PromptCompletionResult> Answers { get; set; } =
            _ => new PromptCompletionResult(PromptCompletionStatus.Succeeded, "- done");

        public string ProviderId => "fake";

        public async Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt, string userMessage, CancellationToken cancellationToken = default)
        {
            Sent.Add(userMessage);
            FirstRequest.TrySetResult();
            if (Held is { } held && Sent.Count == 1)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    held.TrySetResult();
                    throw;
                }
            }

            return Answers(userMessage);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
