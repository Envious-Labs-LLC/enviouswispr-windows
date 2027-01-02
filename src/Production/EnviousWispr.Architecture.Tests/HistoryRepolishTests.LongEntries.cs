using System.Net;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Re-polish of a long entry. Ref: #703.</summary>
public sealed partial class HistoryRepolishTests
{
    private const string Sentence = "We will move the meeting to the next thursday morning.";
    private static readonly string LongText = string.Join(' ', Enumerable.Repeat(Sentence, 200));

    [Theory]
    [InlineData(Sentence + " ")]
    [InlineData("明日の会議の予定を確認してから、みなさんに返事をします。明日の会議の予定を確認します。")]
    public async Task ALongPaidRunSendsNothingUntilAskedAndThenTheNumberItNamed(string repeated)
    {
        var sent = 0;
        var world = CreateWorld(polishProvider: Cloud((body, _) => { sent++; return Task.FromResult(Answer(body)); }));
        world.Store.Entries.Add(CreateEntry(string.Concat(Enumerable.Repeat(repeated, 250)).Trim()));
        var id = world.Store.Entries[0].Id;

        var asked = await world.Service.PrepareAsync(id);
        Assert.Equal(HistoryRepolishStatus.AsksFirst, asked.Status);
        Assert.Equal(0, sent);

        var written = await world.Service.PrepareAsync(id, new HistoryRepolishRun(asked.Question));
        Assert.Equal(HistoryRepolishStatus.Written, written.Status);
        Assert.Equal(asked.Question!.Requests, sent);
    }

    [Theory]
    [InlineData(true, 1, HistoryRepolishStatus.Written)]
    [InlineData(false, 0, HistoryRepolishStatus.AiChanged)]
    public async Task NothingIsSentToAnAiThatWasNotTheOneShown(bool isSame, int requests, HistoryRepolishStatus expected)
    {
        var sent = 0;
        (string?, bool)? asked = null;
        var world = CreateWorld(polishProvider: Cloud((body, _) => { sent++; return Task.FromResult(Answer(body)); }));
        world.Store.Entries.Add(CreateEntry(Sentence));

        var result = await world.Service.PrepareAsync(
            world.Store.Entries[0].Id,
            new HistoryRepolishRun(IsSameAi: (model, local) => { asked = (model, local); return isSame; }));

        Assert.Equal((expected, requests), (result.Status, sent));
        Assert.Equal(("test-model", false), asked);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 5, "keep their original wording.")]
    [InlineData(HttpStatusCode.TooManyRequests, 2, "your OpenAI account is out of credits. Check your provider billing.")]
    public async Task AFailedPartKeepsItsWordsAndTheBreaksStayAsWritten(HttpStatusCode refusal, int requests, string said)
    {
        var sent = 0;
        var world = CreateWorld(polishProvider: Cloud((body, _) => Task.FromResult(
            ++sent == 2 ? Refusal(refusal) : Answer(body))));
        var text = string.Join("\r\n\r\n\r\n", Enumerable.Repeat(string.Join('\n', Enumerable.Repeat(Sentence, 20)), 10));
        world.Store.Entries.Add(CreateEntry(text));

        var written = await world.Service.PrepareAsync(world.Store.Entries[0].Id, Approve(100));

        Assert.EndsWith(said, written.Proposal!.Note, StringComparison.Ordinal);
        Assert.Equal(requests, sent);
        Assert.Equal(text, written.Proposal.NewText.Replace("Thursday", "thursday", StringComparison.Ordinal));
        Assert.Contains("Thursday", written.Proposal.NewText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, HistoryRepolishStatus.EntryNotFound)]
    [InlineData(false, HistoryRepolishStatus.StaleEntry)]
    public async Task NothingMoreIsSentForAnEntryThatIsGoneOrChanged(bool delete, HistoryRepolishStatus expected)
    {
        var sent = 0;
        TestWorld? world = null;
        world = CreateWorld(polishProvider: Cloud((body, _) =>
        {
            sent++;
            if (delete) world!.Store.Entries.Clear();
            else world!.Store.Entries[0] = world.Store.Entries[0] with { Text = "transcribed again" };
            return Task.FromResult(Answer(body));
        }));
        world.Store.Entries.Add(CreateEntry(LongText));

        var result = await world.Service.PrepareAsync(world.Store.Entries[0].Id, Approve(100));

        Assert.Equal(expected, result.Status);
        Assert.Equal(1, sent);
    }

    [Fact]
    public async Task CancelStopsTheRequestThatIsUnderWay()
    {
        using var cancel = new CancellationTokenSource();
        var underWay = CancellationToken.None;
        var world = CreateWorld(polishProvider: Cloud(async (_, token) =>
        {
            underWay = token;
            await cancel.CancelAsync();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        }));
        world.Store.Entries.Add(CreateEntry(LongText));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            world.Service.PrepareAsync(world.Store.Entries[0].Id, Approve(100), cancel.Token));

        Assert.True(underWay.IsCancellationRequested);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task ADictationNeitherWaitsBehindARePolishNorInheritsItsRefusal(HttpStatusCode? refusal)
    {
        var held = new TaskCompletionSource<HttpResponseMessage>();
        var cloud = Cloud((body, _) => !body.Contains("next thursday", StringComparison.Ordinal)
            ? Task.FromResult(Answer(body))
            : refusal is { } code ? Task.FromResult(Refusal(code)) : held.Task);
        var world = CreateWorld(polishProvider: cloud);
        world.Store.Entries.Add(CreateEntry(LongText));
        var rePolish = world.Service.PrepareAsync(world.Store.Entries[0].Id, Approve(100));

        var dictation = await cloud.TryPolishAsync(new PolishRequest(
            new ProcessedText(DictationSessionId.Create(), "see you on thursday")));

        Assert.Equal(PolishAttemptStatus.Polished, dictation.Status);
        Assert.Equal(refusal is not null, rePolish.IsCompleted);
        held.SetResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        await rePolish;
    }

    [Fact]
    public void ANewDictationDoesNotStopACloudRun() =>
        Assert.Matches(
            @"_polishProvider is CloudPolishProviderBase\s+\? CancellationToken\.None\s+: _resourceArbiter\.CurrentBackgroundToken",
            PolishChoiceMovedTests.AppSource("App.Polish.cs"));

    // The local services limit the time of one request, so a long entry goes to them a request at a time.
    [Theory]
    [InlineData(Sentence + " ")]
    [InlineData("明日の会議の予定を確認してから、みなさんに返事をします。明日の会議の予定を確認します。")]
    public async Task ARunOnThisPcIsOneRequestPerPartAndAsksNothing(string repeated)
    {
        var sizes = new List<(int Words, int Bytes)>();
        var provider = new TestPolishProvider("ollama", text => text)
        {
            OnTryPolish = request => sizes.Add((request.Input.Text.Split(' ').Length, Encoding.UTF8.GetByteCount(request.Input.Text))),
        };
        var world = CreateWorld(polishProvider: provider, usesLocalRuntime: true);
        world.Store.Entries.Add(CreateEntry(string.Concat(Enumerable.Repeat(repeated, 200)).Trim()));

        Assert.Equal(HistoryRepolishStatus.Written, (await world.Service.PrepareAsync(world.Store.Entries[0].Id)).Status);
        Assert.True(sizes.Count > 3);
        Assert.All(sizes, size => Assert.True(
            size.Words <= 200 && size.Bytes <= PolishChunker.MaximumBytesForWords(200), $"{size} is cut again by the service"));
    }

    private static HistoryRepolishRun Approve(int requests) => new(new HistoryRepolishQuestion("openai", requests));

    private static OpenAiPolishProvider Cloud(Func<string, CancellationToken, Task<HttpResponseMessage>> answer) => new(
        new SavedKey(),
        new CloudPolishOptions(PolishProvider.OpenAI, CloudPolishOptions.DefaultModel(PolishProvider.OpenAI)),
        new Handler(async (request, token) => await answer(await request.Content!.ReadAsStringAsync(token), token)),
        (_, _) => Task.CompletedTask);

    private static HttpResponseMessage Answer(string body) => Json(JsonSerializer.Serialize(new
    {
        choices = new[] { new { message = new { content = Sent(body, CloudPolishPrompt.BuildUserMessage("§", null).Split('§')) }, finish_reason = "stop" } },
    }));

    // OpenAI says "out of credits" as a 429 that names the quota.
    private static HttpResponseMessage Refusal(HttpStatusCode code) => new(code)
    {
        Content = new StringContent(code == HttpStatusCode.TooManyRequests ? "insufficient_quota" : string.Empty),
    };

    // The words a request carried, without what the prompt wraps them in, with one of them put right.
    private static string Sent(string body, string[] wrapper)
    {
        using var document = JsonDocument.Parse(body);
        var message = document.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        return message[wrapper[0].Length..^wrapper[1].Length]
            .Replace("thursday", "Thursday", StringComparison.Ordinal)
            .Replace("予定", "日程", StringComparison.Ordinal);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class SavedKey : IApiKeyStore
    {
        public ApiKeyReadResult Read(PolishProvider provider) => ApiKeyReadResult.Found("test-key");
        public void Store(PolishProvider provider, string value) => throw new NotSupportedException();
        public void Delete(PolishProvider provider) => throw new NotSupportedException();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
