using System.Net;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;

namespace EnviousWispr.Architecture.Tests;

public sealed class CloudPolishFailureTests
{
    [Theory]
    [InlineData("claude-opus-5-6")]
    [InlineData("claude-sonnet-5-6")]
    public async Task AModelThatRefusesThinkingOffIsNotAskedToTurnItOff(string model)
    {
        var handler = new Handler(_ => Answer(HttpStatusCode.OK,
            """{"stop_reason":"end_turn","content":[{"type":"text","text":"Clean output."}]}"""));
        await using var provider = new AnthropicPolishProvider(
            new Key(), new CloudPolishOptions(PolishProvider.Anthropic, model, FasterPolish: false), handler);

        _ = await provider.TryPolishAsync(Request());

        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.False(body.RootElement.TryGetProperty("thinking", out _));
    }

    [Fact]
    public void TheMessageIsReadOutWithOneFullStopBeforeTheReason()
    {
        var status = DictationStatus.WithoutPolish(new PolishShortfall(PolishShortfall.Unpolished, "Why."));
        Assert.Equal("Pasted without AI polish. Why.", OverlayPillCatalog.ComputeSpokenName(status.State, status, status.Text));
    }

    [Fact]
    public async Task AfterTwoFailedStartsTheServerIsTriedAgainLater()
    {
        var server = Path.GetTempFileName();
        var model = Path.GetTempFileName();
        var clock = new Clock();
        var starts = 0;
        try
        {
            await using var manager = new EgOneServerManager(
                new EgOneServerOptions(server, model, ResolveModelFile: _ =>
                {
                    starts++;
                    return Task.FromResult(model);
                }),
                healthHandler: null,
                clock);

            for (var attempt = 0; attempt < 3; attempt++)
            {
                Assert.Null(await manager.EnsureReadyAsync(CancellationToken.None));
            }

            Assert.Equal(2, starts);
            clock.Now += TimeSpan.FromMinutes(6);
            _ = await manager.EnsureReadyAsync(CancellationToken.None);

            Assert.Equal(3, starts);
        }
        finally
        {
            File.Delete(server);
            File.Delete(model);
        }
    }

    private static PolishRequest Request() =>
        new(new ProcessedText(DictationSessionId.Create(), "so um move the meeting to thursday"), "en");

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;
    }

    private sealed class Key : IApiKeyStore
    {
        public ApiKeyReadResult Read(PolishProvider provider) => ApiKeyReadResult.Found("test-key");

        public void Store(PolishProvider provider, string value) => throw new NotSupportedException();

        public void Delete(PolishProvider provider) => throw new NotSupportedException();
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            return send(request);
        }
    }
}
