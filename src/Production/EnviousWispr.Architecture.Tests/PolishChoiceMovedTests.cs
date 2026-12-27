using System.Net;
using System.Text;
using EnviousWispr.App.Composition;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A choice the person has changed sends nothing more to the old place. Ref: #652.</summary>
public sealed class PolishChoiceMovedTests
{
    [Theory]
    [InlineData(PolishProvider.OpenAI)]
    [InlineData(PolishProvider.Anthropic)]
    [InlineData(PolishProvider.Gemini)]
    public async Task ARetryIsNotSentOnceTheChoiceHasMoved(PolishProvider provider)
    {
        var chosen = true;
        var sent = 0;
        var handler = new Handler(_ =>
        {
            sent++;
            chosen = false;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var options = new CloudPolishOptions(provider, CloudPolishOptions.DefaultModel(provider), StillChosen: () => chosen);
        Func<TimeSpan, CancellationToken, Task> noWait = (_, _) => Task.CompletedTask;
        await using CloudPolishProviderBase polish = provider switch
        {
            PolishProvider.OpenAI => new OpenAiPolishProvider(new Key(), options, handler, noWait),
            PolishProvider.Anthropic => new AnthropicPolishProvider(new Key(), options, handler, noWait),
            _ => new GeminiPolishProvider(new Key(), options, handler, noWait),
        };

        var result = await polish.TryPolishAsync(Request());

        Assert.Equal(1, sent);
        Assert.Equal(AppErrorCode.Cancelled, result.Error?.Code);
        Assert.Equal(PromptCompletionStatus.Cancelled, (await polish.CompletePromptAsync("Summarize.", "notes")).Status);
        Assert.Equal(1, sent);
    }

    [Fact]
    public async Task AHostedOllamaModelIsSentNothingOnceTheChoiceHasMoved()
    {
        var paths = new List<string>();
        var handler = new Handler(request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"models":[{"name":"gpt-oss:20b-cloud","remote_host":"https://ollama.com","capabilities":["completion"]}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });
        await using var polish = new OllamaPolishProvider(
            new OllamaPolishOptions(null, "gpt-oss:20b-cloud", StillChosen: () => false), handler);

        var result = await polish.TryPolishAsync(Request());

        Assert.Equal(AppErrorCode.Cancelled, result.Error?.Code);
        Assert.DoesNotContain("/api/chat", paths);
    }

    [Theory]
    [InlineData(PolishProvider.None, "", null)]
    [InlineData(PolishProvider.EgOne, "eg-1", null)]
    [InlineData(PolishProvider.OpenAI, "gpt-4o-mini", "OpenAI|gpt-4o-mini|ApiKey")]
    [InlineData(PolishProvider.Anthropic, "claude-haiku-4-5", "Anthropic|claude-haiku-4-5")]
    [InlineData(PolishProvider.Ollama, "llama3.2", "Ollama|llama3.2|http://localhost:11434")]
    public void OnlyAChoiceThatCanLeaveThePcHasADestination(PolishProvider provider, string model, string? expected) =>
        Assert.Equal(
            expected,
            PolishDestination.Of(provider, model, OpenAiAuthMode.ApiKey, "http://localhost:11434"));

    [Fact]
    public void TheAppGivesEveryProviderThatCanSendTheQuestion()
    {
        var polish = AppSource("App.Polish.cs");
        Assert.Contains("_polishStillChosen?.Invoke() == false", polish, StringComparison.Ordinal);
        Assert.Contains("StillChosen: _polishStillChosen", polish, StringComparison.Ordinal);
        Assert.Equal(3, polish.Split("StillChosen: stillChosen").Length - 1);
        Assert.Contains("SummaryStillChosen(prefs, polish)", AppSource("App.Meetings.cs"), StringComparison.Ordinal);
    }

    internal static string AppSource(string file)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, "src", "Production", "EnviousWispr.App", file));
    }

    private static PolishRequest Request() =>
        new(new ProcessedText(DictationSessionId.Create(), "so um move the meeting to thursday"), "en");

    private sealed class Key : IApiKeyStore
    {
        public ApiKeyReadResult Read(PolishProvider provider) => ApiKeyReadResult.Found("test-key");

        public void Store(PolishProvider provider, string value) => throw new NotSupportedException();

        public void Delete(PolishProvider provider) => throw new NotSupportedException();
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }
}
