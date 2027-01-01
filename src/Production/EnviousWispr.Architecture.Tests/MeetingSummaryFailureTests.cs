using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Settings;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What a meeting summary asks a local model for, and what it saves of the person's settings (#700).</summary>
public sealed class MeetingSummaryFailureTests
{
    [Fact]
    public async Task AnOllamaSummaryAsksForAWindowItWillNotCutInSilence()
    {
        var handler = new OllamaFake(HttpStatusCode.OK, """{"message":{"content":"- done"},"done_reason":"stop"}""");
        await using var provider = new OllamaPolishProvider(new OllamaPolishOptions(null, "qwen3:4b"), handler);

        Assert.True((await provider.CompletePromptAsync("Summarize.", "a long meeting")).Succeeded);

        using var sent = JsonDocument.Parse(handler.ChatBody);
        Assert.Equal(8_192, sent.RootElement.GetProperty("options").GetProperty("num_ctx").GetInt32());
        Assert.False(sent.RootElement.GetProperty("truncate").GetBoolean());
        Assert.False(sent.RootElement.GetProperty("shift").GetBoolean());
    }

    // Ollama goes by the last request it was sent, so an automatic summary on the model dictation polish uses
    // must not shorten the time polish counts on (#904).
    [Theory]
    [InlineData(null, null, "2m")]
    [InlineData("llama3.2", null, "2m")]
    [InlineData("qwen3:4b", "http://127.0.0.1:11435", "2m")]
    [InlineData("qwen3:4b", null, "60m")]
    [InlineData("qwen3:4b", "http://127.0.0.1:11434", "60m")]
    public async Task AnAutomaticSummaryLetsTheModelGoSoonUnlessDictationPolishUsesIt(
        string? polishModel, string? polishAddress, string held)
    {
        var keepAlive = MeetingSummaryProviderFactory.AutomaticSummaryKeepAlive(
            new MeetingPreferences(PolishProvider.Ollama, "qwen3:4b"),
            defaultOllamaEndpoint: null,
            polishModel is null ? default((string?, string)?) : (polishAddress, polishModel));
        var handler = new OllamaFake(HttpStatusCode.OK, """{"message":{"content":"- done"},"done_reason":"stop"}""");
        await using var provider = new OllamaPolishProvider(
            new OllamaPolishOptions(null, "qwen3:4b", KeepAlive: () => keepAlive), handler);

        Assert.True((await provider.CompletePromptAsync("Summarize.", "a long meeting")).Succeeded);

        using var sent = JsonDocument.Parse(handler.ChatBody);
        Assert.Equal(held, sent.RootElement.GetProperty("keep_alive").GetString());
    }

    [Fact]
    public async Task TheTimeOllamaHoldsTheModelIsReadForEachPartOfASummary()
    {
        var held = "2m";
        var handler = new OllamaFake(HttpStatusCode.OK, """{"message":{"content":"- done"},"done_reason":"stop"}""");
        await using var provider = new OllamaPolishProvider(
            new OllamaPolishOptions(null, "qwen3:4b", KeepAlive: () => held), handler);
        async Task<string?> SentAsync()
        {
            await provider.CompletePromptAsync("Summarize.", "a long meeting");
            using var sent = JsonDocument.Parse(handler.ChatBody);
            return sent.RootElement.GetProperty("keep_alive").GetString();
        }

        Assert.Equal("2m", await SentAsync());
        held = "60m";
        Assert.Equal("60m", await SentAsync());
    }

    [Theory]
    [InlineData("the prompt is longer than the context length currently available to the model; shorten the prompt")]
    [InlineData("the input length exceeds the context length")]
    public async Task APartOllamaRefusesAsTooLongLeadsToSmallerParts(string refusal)
    {
        var handler = new OllamaFake(HttpStatusCode.BadRequest, $$"""{"error":"{{refusal}}"}""");
        await using var provider = new OllamaPolishProvider(new OllamaPolishOptions(null, "qwen3:4b"), handler);

        var result = await provider.CompletePromptAsync("Summarize.", "a long meeting");

        Assert.Equal(PromptCompletionStatus.InputTooLarge, result.Status);
    }

    // A server that answers a list threw on the button's path, which nothing caught, and the app closed (#907).
    [Fact]
    public async Task APressedSummaryThatMeetsAnUnexpectedErrorFailsAndIsSaidOnTheMeeting()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var record = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
                with { TranscriptText = "we talked" };
            await store.SaveRecordAsync(record);
            var service = new MeetingSummaryService(
                store,
                () => new MeetingPreferences(PolishProvider.Ollama, "qwen3:4b"),
                _ => new OllamaPolishProvider(
                    new OllamaPolishOptions(null, "qwen3:4b"), new OllamaFake(HttpStatusCode.OK, "[]")),
                (_, _, _, _, _) => Task.CompletedTask);

            var outcome = await service.GenerateSummaryAsync(record.Id);

            Assert.Equal(MeetingSummaryFailureReason.Failed, outcome.FailureReason);
            Assert.Equal(MeetingSummaryFailureReason.Failed, (await store.TryGetAsync(record.Id))!.SummaryFailure);
        });
    }

    [Theory]
    [InlineData("""{"version":"0.12.5"}""")]
    [InlineData("""{}""")]
    public async Task AnOllamaThatMayCutALongMeetingIsSentNothing(string version)
    {
        var handler = new OllamaFake(HttpStatusCode.OK, "{}", version);
        await using var provider = new OllamaPolishProvider(new OllamaPolishOptions(null, "qwen3:4b"), handler);

        var result = await provider.CompletePromptAsync("Summarize.", "a long meeting");

        Assert.Equal(AppErrorCode.PolishServerOutdated, result.Error?.Code);
        Assert.Empty(handler.ChatBody);
    }

    [Fact]
    public async Task AMeetingThatNeverFitsFailsAfterSmallerPartsAndKeepsItsSummaryWhileOllamaTakesOneAtATime()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var records = new[] { Guid.NewGuid(), Guid.NewGuid() }.Select(history =>
                MeetingRecord.CreateNew(Guid.NewGuid(), history, DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
                    with { TranscriptText = string.Concat(Enumerable.Repeat("we talked. ", 1_000)) }).ToArray();
            foreach (var record in records)
            {
                await store.SaveRecordAsync(record);
                await store.SaveSummaryAsync(record.Id, "the summary already there");
            }

            var provider = new NeverFits();
            var chosen = new MeetingPreferences(PolishProvider.Ollama, "qwen3:4b");
            var sentTo = new List<PolishProvider>();
            var service = new MeetingSummaryService(store, () => chosen,
                preferences => { sentTo.Add(preferences.SummaryProvider); return provider; },
                (_, _, _, _, _) => Task.CompletedTask);

            var writing = records.Select(record => service.GenerateSummaryAsync(record.Id)).ToArray();
            chosen = new MeetingPreferences(PolishProvider.OpenAI);
            var outcomes = await Task.WhenAll(writing);

            // The one that waited was asked for under Ollama, and nothing of it goes to the cloud.
            Assert.Equal([PolishProvider.Ollama, PolishProvider.Ollama], sentTo);

            Assert.All(outcomes, o => Assert.Equal(MeetingSummaryFailureReason.InputTooLarge, o.FailureReason));
            Assert.Equal((4, 1), (provider.Calls, provider.MostAtOnce));
            Assert.Equal("the summary already there", await store.LoadSummaryAsync(records[0].Id));
        });
    }

    [Fact]
    public async Task ASummaryBehindAnotherOneSaysItWaits()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var records = new[] { Guid.NewGuid(), Guid.NewGuid() }.Select(history =>
                MeetingRecord.CreateNew(Guid.NewGuid(), history, DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
                    with { TranscriptText = "we talked." }).ToArray();
            foreach (var record in records)
            {
                await store.SaveRecordAsync(record);
            }

            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var chosen = new MeetingPreferences(PolishProvider.Ollama, "qwen3:4b");
            var service = new MeetingSummaryService(
                store, () => chosen, _ => new NeverFits(held.Task), (_, _, _, _, _) => Task.CompletedTask);
            var (first, second) = (new Reports(), new Reports());

            var writing = service.GenerateSummaryAsync(records[0].Id, first);
            var waiting = service.GenerateSummaryAsync(records[1].Id, second);
            try
            {
                Assert.Equal([true], second.Said);
            }
            finally
            {
                // The turn is shared by every test in the process.
                held.SetResult();
            }

            await Task.WhenAll(writing, waiting).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal([true, false], second.Said);
        });
    }

    [Fact]
    public void AWaitIsForgottenWithTheWriteItBelongsTo()
    {
        var summaries = new MeetingSummaryActivity();
        var meeting = Guid.NewGuid();
        var writing = summaries.Begin(meeting)!.Value;
        Assert.True(summaries.SetWaiting(meeting, true, writing));

        summaries.Finish(meeting, null, writing);

        Assert.False(summaries.IsWaiting(meeting));
        // A report that arrives after its write is over changes nothing.
        Assert.False(summaries.SetWaiting(meeting, true, writing));
    }

    private sealed class Reports : IProgress<bool>
    {
        public List<bool> Said { get; } = [];

        public void Report(bool value) => Said.Add(value);
    }

    [Fact]
    public void AFailureStaysOnItsOwnMeetingAndADeletedOneSaysNothing()
    {
        var summaries = new MeetingSummaryActivity();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var writing = summaries.Begin(first)!.Value;

        Assert.Null(summaries.Begin(first));
        var other = summaries.Begin(second)!.Value;
        Assert.True(summaries.IsWritingAny);
        Assert.True(summaries.Finish(first, "it failed", writing));
        summaries.Forget(second);

        Assert.Equal(("it failed", false), (summaries.FailureFor(first), summaries.IsWriting(first)));
        Assert.True(other.IsCancellationRequested);
        Assert.False(summaries.Finish(second, "it failed", other));
        Assert.Null(summaries.FailureFor(second));
        Assert.False(summaries.IsWritingAny);
    }

    [Fact]
    public void CancelProviderCancelsOnlyMatchingProviderWrites()
    {
        var summaries = new MeetingSummaryActivity();
        var (ollamaMeeting, egmMeeting) = (Guid.NewGuid(), Guid.NewGuid());
        var ollamaToken = summaries.Begin(ollamaMeeting, PolishProvider.Ollama)!.Value;
        var egmToken = summaries.Begin(egmMeeting, PolishProvider.EgM)!.Value;

        summaries.CancelProvider(PolishProvider.EgM);

        Assert.True(egmToken.IsCancellationRequested);
        Assert.False(summaries.IsWriting(egmMeeting));
        Assert.False(ollamaToken.IsCancellationRequested);
        Assert.True(summaries.IsWriting(ollamaMeeting));
    }

    [Fact]
    public async Task EachSummaryServiceKeepsTheModelNamedForIt()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var writer = new SerialSettingsWriter(
                new JsonSettingsStore(Path.Combine(directory, "settings.json")), AppSettings.Default);
            Task Choose(PolishProvider provider, string? model) => writer.UpdateAsync(current => current with
            {
                Preferences = current.Preferences with
                {
                    Meetings = current.Preferences.EffectiveMeetings with { SummaryProvider = provider, SummaryModelId = model },
                },
            });

            await Choose(PolishProvider.OpenAI, "gpt-5.1");
            await Choose(PolishProvider.Ollama, "qwen3:4b");
            await Choose(PolishProvider.Ollama, null);

            var saved = writer.Current.Preferences.EffectiveMeetings;
            Assert.Equal("gpt-5.1", saved.RememberedSummaryModel(PolishProvider.OpenAI));
            Assert.Null(saved.RememberedSummaryModel(PolishProvider.Ollama));
            var imported = new MeetingPreferences(PolishProvider.Ollama, "qwen3:4b", SummaryOpenAiModelId: "gpt-theirs");
            var here = new MeetingPreferences(PolishProvider.OpenAI, "gpt-here");
            Assert.Equal("gpt-theirs", imported.Remembering(here).SummaryOpenAiModelId);
        });
    }

    [Theory]
    [InlineData("MeetingSummaryModelBox")]
    [InlineData("MeetingSummaryOllamaEndpointBox")]
    [InlineData("MeetingSummaryUserNameBox")]
    [InlineData("MeetingSummaryUserContextBox")]
    public void ASettingsBoxTakesNoMoreThanIsSaved(string boxName)
    {
        var page = XDocument.Load(Path.Combine(
            RepositoryRoot(), "src", "Production", "EnviousWispr.App", "Pages", "MeetingsPageView.xaml"));
        var box = page.Descendants().Single(element =>
            element.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == boxName));
        var limit = (int?)box.Attribute("MaxLength");

        Assert.NotNull(limit);
        Assert.True(Saves(boxName, new string('a', limit.Value)));
        Assert.False(Saves(boxName, new string('a', limit.Value + 1)));
    }

    private static bool Saves(string boxName, string value)
    {
        var meetings = boxName switch
        {
            "MeetingSummaryModelBox" => new MeetingPreferences(SummaryModelId: value),
            "MeetingSummaryOllamaEndpointBox" => new MeetingPreferences(SummaryOllamaEndpoint: value),
            "MeetingSummaryUserNameBox" => new MeetingPreferences(SummaryUserName: value),
            _ => new MeetingPreferences(SummaryUserContext: value),
        };
        var settings = AppSettings.Default with
        {
            Preferences = AppSettings.Default.Preferences with { Meetings = meetings },
        };
        return AppSettingsValidator.Validate(settings, AppErrorStage.SettingsLoad) is null;
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "EnviousWispr.Windows.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }

    /// <param name="answers">When given, no answer leaves before it completes.</param>
    private sealed class NeverFits(Task? answers = null) : IPromptCompletionProvider
    {
        private int _now;

        public int Calls { get; private set; }

        public int MostAtOnce { get; private set; }

        public string ProviderId => "fake";

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt, string userMessage, CancellationToken cancellationToken = default)
        {
            Calls++;
            MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _now));
            await Task.Yield();
            await (answers ?? Task.CompletedTask);
            Interlocked.Decrement(ref _now);
            return new PromptCompletionResult(PromptCompletionStatus.InputTooLarge);
        }
    }

    private sealed class OllamaFake(
        HttpStatusCode status, string chatReply, string versionReply = """{"version":"0.40.19"}""") : HttpMessageHandler
    {
        public string ChatBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var tags = request.RequestUri!.AbsolutePath == "/api/tags";
            var version = request.RequestUri.AbsolutePath == "/api/version";
            if (!tags && !version)
            {
                ChatBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            }

            var body = tags
                ? """{"models":[{"name":"qwen3:4b","capabilities":["completion"]}]}"""
                : version ? versionReply : chatReply;
            return new HttpResponseMessage(tags || version ? HttpStatusCode.OK : status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
