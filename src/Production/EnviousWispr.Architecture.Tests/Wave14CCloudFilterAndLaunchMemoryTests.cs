using System.Net;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave14CCloudFilterAndLaunchMemoryTests
{
    private static readonly string[] ExpectedSurvivingOpenAiModels = ["gpt-4o-mini", "gpt-6-luna"];
    private static readonly string[] ExpectedSurvivingGeminiModels = ["gemini-2.5-flash", "gemini-3.7-flash", "gemini-3.7-pro"];
    private static readonly string[] ExpectedLiveGeminiModels = ["gemini-2.5-flash", "gemini-3.7-flash"];
    private static readonly string[] ExpectedLivePlanModels = ["gpt-6-luna", "gpt-5.4-mini"];
    private static readonly string[] ExpectedSurvivingAnthropicModels = ["claude-haiku-4-5"];
    private static readonly string[] ExpectedOrderedOllamaModels = ["qwen2.5:3b", "gemma2:2b", "qwen3.5:2b", "gemma4:e2b", "tinyllama"];
    private static readonly string[] SampleOrderInputModels = ["tinyllama", "qwen3.5:2b", "gemma2:2b", "gemma4:e2b", "qwen2.5:3b"];

    [Theory]
    [InlineData("gemini-omni-flash-preview")]
    [InlineData("gemini-omni-1.1-flash")]
    [InlineData("gemini-omni-1.2-flash")]
    [InlineData("antigravity-preview-05-2026")]
    [InlineData("antigravity-preview-09-2026")]
    [InlineData("gemini-antigravity-preview")]
    [InlineData("gpt-live-1")]
    [InlineData("gpt-live-1.1")]
    [InlineData("GEMINI-OMNI-FLASH-PREVIEW")]
    [InlineData("GPT-LIVE-1.1")]
    public void CloudCatalogExcludesNonPolishOmniAntigravityAndGptLiveModelsEverywhere(string excludedId)
    {
        Assert.True(CloudPolishModelCatalog.IsExcludedModelId(excludedId));
        Assert.False(ChatGptPlanModels.IsAllowedPlanSlug(excludedId));

        string[] openAiCandidates = [excludedId, .. ExpectedSurvivingOpenAiModels];
        Assert.Equal(
            ExpectedSurvivingOpenAiModels,
            CloudPolishModelCatalog.Filter(PolishProvider.OpenAI, openAiCandidates));

        string[] geminiCandidates = [excludedId, .. ExpectedSurvivingGeminiModels];
        Assert.Equal(
            ExpectedSurvivingGeminiModels,
            CloudPolishModelCatalog.Filter(PolishProvider.Gemini, geminiCandidates));

        string[] anthropicCandidates = [excludedId, .. ExpectedSurvivingAnthropicModels];
        Assert.Equal(
            ExpectedSurvivingAnthropicModels,
            CloudPolishModelCatalog.Filter(PolishProvider.Anthropic, anthropicCandidates));
    }

    [Fact]
    public async Task LiveCloudDiscoveryExcludesNonPolishModelsAcrossOpenAiGeminiAndChatGptPlan()
    {
        var openAiHandler = new ScriptedHandler(_ => JsonResponse(
            """{"data":[{"id":"gpt-live-1"},{"id":"gpt-live-1.1"},{"id":"gpt-6-luna"},{"id":"gpt-4o-mini"},{"id":"antigravity-preview-05-2026"}]}"""));
        using (var openAiCatalog = new CloudPolishModelCatalog(new FakeKeyStore("test-key"), openAiHandler))
        {
            var openAiResult = await openAiCatalog.DiscoverAsync(PolishProvider.OpenAI);
            Assert.Equal(CloudModelCatalogStatus.Ready, openAiResult.Status);
            Assert.Equal(ExpectedSurvivingOpenAiModels, openAiResult.ModelIds);
        }

        var geminiHandler = new ScriptedHandler(_ => JsonResponse(
            """{"models":[{"name":"models/gemini-omni-flash-preview","supportedGenerationMethods":["generateContent"]},{"name":"models/gemini-omni-1.1-flash","supportedGenerationMethods":["generateContent"]},{"name":"models/antigravity-preview-09-2026","supportedGenerationMethods":["generateContent"]},{"name":"models/gemini-antigravity-preview","supportedGenerationMethods":["generateContent"]},{"name":"models/gemini-3.7-flash","supportedGenerationMethods":["generateContent"]},{"name":"models/gemini-2.5-flash","supportedGenerationMethods":["generateContent"]}]}"""));
        using (var geminiCatalog = new CloudPolishModelCatalog(new FakeKeyStore("test-key"), geminiHandler))
        {
            var geminiResult = await geminiCatalog.DiscoverAsync(PolishProvider.Gemini);
            Assert.Equal(CloudModelCatalogStatus.Ready, geminiResult.Status);
            Assert.Equal(ExpectedLiveGeminiModels, geminiResult.ModelIds);
        }

        var planHandler = new ScriptedHandler(_ => JsonResponse(
            """{"models":[{"slug":"gpt-live-1","visibility":"list"},{"slug":"gpt-live-1.1","visibility":"list"},{"slug":"antigravity-preview-05-2026","visibility":"list"},{"slug":"gemini-omni-1.2-flash","visibility":"list"},{"slug":"gpt-5.4-mini","visibility":"list"},{"slug":"gpt-6-luna","visibility":"list"}]}"""));
        using var planCatalog = new CloudPolishModelCatalog(
            new FakeKeyStore(value: null),
            new FakeChatGptSessionSource("chatgpt-plan-token"),
            planHandler);
        var planResult = await planCatalog.DiscoverAsync(PolishProvider.OpenAI, OpenAiAuthMode.ChatGptPlan);
        Assert.Equal(CloudModelCatalogStatus.Ready, planResult.Status);
        Assert.Equal(ExpectedLivePlanModels, planResult.ModelIds);
    }

    [Theory]
    [InlineData("gpt-live-1.1", PolishProvider.OpenAI, "GPT Live 1.1")]
    [InlineData("gpt-4o-mini", PolishProvider.OpenAI, "GPT-4o mini")]
    [InlineData("gemini-3.7-flash", PolishProvider.Gemini, "Gemini 3.7 Flash")]
    [InlineData("claude-haiku-4-5", PolishProvider.Anthropic, "Claude Haiku 4.5")]
    public void CloudModelDisplayNamesRemainUnchangedForSavedIds(
        string modelId,
        PolishProvider provider,
        string expectedDisplayName)
    {
        Assert.Equal(expectedDisplayName, CloudModelDisplayNames.Format(modelId, provider));
    }

    [Fact]
    public async Task CuratedOllamaCatalogIncludesGemma4E2bAndQwen352bAsDownloadableRows()
    {
        var gemma4 = OllamaModelCatalog.Offered("gemma4:e2b");
        Assert.NotNull(gemma4);
        Assert.Equal("Gemma 4 (E2B)", gemma4.DisplayName);
        Assert.Equal("E2B", gemma4.Parameters);
        Assert.Equal("~4.6 GB", gemma4.DownloadSize);
        Assert.Equal(OllamaModelVerdict.NotTested, gemma4.Verdict);
        Assert.NotNull(OllamaModelCatalog.Offered("gemma4:e2b:latest"));
        Assert.Contains(OllamaModelCatalog.FilterEntries("gemma4"), entry => entry.Id == "gemma4:e2b");

        var qwen35 = OllamaModelCatalog.Offered("qwen3.5:2b");
        Assert.NotNull(qwen35);
        Assert.Equal("Qwen 3.5 (2B)", qwen35.DisplayName);
        Assert.Equal("2B", qwen35.Parameters);
        Assert.Equal("~2.7 GB", qwen35.DownloadSize);
        Assert.Equal(OllamaModelVerdict.NotTested, qwen35.Verdict);
        Assert.NotNull(OllamaModelCatalog.Offered("qwen3.5:2b:latest"));
        Assert.Contains(OllamaModelCatalog.FilterEntries("qwen3.5"), entry => entry.Id == "qwen3.5:2b");

        string[] ordered = OllamaModelCatalog.OrderedByVerdict(
            SampleOrderInputModels,
            static id => id).ToArray();
        Assert.Equal(ExpectedOrderedOllamaModels, ordered);

        var presenter = new OllamaModelsPresenter(new FakeOllamaHost());
        var view = (await presenter.RefreshAsync(null))!;

        var gemmaRow = Assert.Single(view.Rows, row => row.Id == "gemma4:e2b");
        Assert.Equal(OllamaRowAction.Download, gemmaRow.Action);
        Assert.Equal("Not tested by us", gemmaRow.VerdictLabel);
        Assert.Equal(OllamaCheck.Proceed, presenter.CheckDownload("gemma4:e2b"));

        var qwenRow = Assert.Single(view.Rows, row => row.Id == "qwen3.5:2b");
        Assert.Equal(OllamaRowAction.Download, qwenRow.Action);
        Assert.Equal("Not tested by us", qwenRow.VerdictLabel);
        Assert.Equal(OllamaCheck.Proceed, presenter.CheckDownload("qwen3.5:2b"));
    }

    [Theory]
    [InlineData(8_589_934_592UL, 8)]
    [InlineData(25_769_803_776UL, 24)]
    [InlineData(34_359_738_368UL, 32)]
    [InlineData(16_960_000_000UL, 16)]
    public void AppLaunchedPropertiesEmitWholePositiveIntegerSystemMemoryGb(
        ulong physicalMemoryBytes,
        int expectedSystemMemoryGb)
    {
        var identity = WindowsObservabilityIdentity.CreateDefault(ReleaseIdentity.Stable, installOrigin: InstallOrigin.MicrosoftStore, appVersion: "0.19.0");
        var hardware = CreateHardwareSnapshot(physicalMemoryBytes);

        var properties = WindowsObservabilityService.BuildAppLaunchedProperties(
            identity,
            hardware,
            isFreshInstall: true,
            aiCapable: true,
            aiEnabled: true,
            speechModelsInstalled: "both");

        Assert.True(properties.TryGetValue("system_memory_gb", out var rawValue));
        var wholeGb = Assert.IsType<int>(rawValue);
        Assert.Equal(expectedSystemMemoryGb, wholeGb);
        Assert.True(wholeGb > 0);

        var processed = PostHogTelemetryClient.ProcessBeforeSend("app.launched", properties, Guid.NewGuid(), identity);
        Assert.NotNull(processed);
        Assert.Equal(expectedSystemMemoryGb, Assert.IsType<int>(processed["system_memory_gb"]));
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(100_000_000UL)]
    [InlineData(ulong.MaxValue)]
    public void AppLaunchedPropertiesOmitSystemMemoryGbForZeroInvalidOrMissingHardware(ulong physicalMemoryBytes)
    {
        var identity = WindowsObservabilityIdentity.CreateDefault(ReleaseIdentity.Stable, installOrigin: InstallOrigin.MicrosoftStore, appVersion: "0.19.0");

        var zeroOrInvalidProps = WindowsObservabilityService.BuildAppLaunchedProperties(
            identity,
            CreateHardwareSnapshot(physicalMemoryBytes),
            isFreshInstall: false,
            aiCapable: true,
            aiEnabled: false);
        Assert.False(zeroOrInvalidProps.ContainsKey("system_memory_gb"));

        var nullHardwareProps = WindowsObservabilityService.BuildAppLaunchedProperties(
            identity,
            hardware: null,
            isFreshInstall: false,
            aiCapable: true,
            aiEnabled: false);
        Assert.False(nullHardwareProps.ContainsKey("system_memory_gb"));
        Assert.Equal("unknown", nullHardwareProps["ram_gb_bucket"]);
    }

    [Fact]
    public async Task AppLaunchedBatchSerializesSystemMemoryGbAsIntegerJsonAndOmitsZeroRead()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            Assert.True(SentryDsnDescriptor.TryParse("https://publickey123@o99.ingest.sentry.io/456789", out var dsn));
            var postHogHandler = new RecordingPostHogHandler();
            var sentryHandler = new RecordingPostHogHandler();
            var identity = WindowsObservabilityIdentity.CreateDefault(ReleaseIdentity.Stable, installOrigin: InstallOrigin.MicrosoftStore, appVersion: "0.19.0");

            var postHog = new PostHogTelemetryClient(
                apiKey: "phc_test_key_for_windows_unit_test",
                host: new Uri("https://us.i.posthog.com"),
                dataDirectory: directory,
                identity: identity,
                usageMetricsEnabled: true,
                messageHandler: postHogHandler,
                startBackgroundFlushLoop: false);
            var sentry = new SentryCrashClient(
                dsn: dsn,
                identity: identity,
                sendCrashReportsAtLaunch: true,
                usageMetricsEnabled: true,
                postHogDistinctId: postHog.DistinctId,
                messageHandler: sentryHandler);
            await using var service = new WindowsObservabilityService(postHog, sentry, identity);

            Assert.True(service.RecordAppLaunched(
                CreateHardwareSnapshot(25_769_803_776UL),
                isFreshInstall: false,
                aiCapable: true,
                aiEnabled: true));
            Assert.True(service.RecordAppLaunched(
                CreateHardwareSnapshot(0UL),
                isFreshInstall: false,
                aiCapable: true,
                aiEnabled: true));

            Assert.Equal(2, await postHog.FlushAsync());
            var body = Assert.Single(postHogHandler.Bodies);
            using var doc = JsonDocument.Parse(body);
            var batch = doc.RootElement.GetProperty("batch");
            var firstProps = batch[0].GetProperty("properties");
            Assert.True(firstProps.TryGetProperty("system_memory_gb", out var memoryElement));
            Assert.Equal(JsonValueKind.Number, memoryElement.ValueKind);
            Assert.Equal(24, memoryElement.GetInt32());

            var secondProps = batch[1].GetProperty("properties");
            Assert.False(secondProps.TryGetProperty("system_memory_gb", out _));
        });
    }

    private static HardwareSnapshot CreateHardwareSnapshot(ulong totalPhysicalMemoryBytes) =>
        new(
            HardwareProbeStatus.Complete,
            ProcessorArchitectureKind.X64,
            ProcessorVendor.Amd,
            PhysicalCoreCount: 8,
            LogicalProcessorCount: 16,
            TotalPhysicalMemoryBytes: totalPhysicalMemoryBytes,
            GraphicsAdapters: [new GraphicsAdapterCapability(GraphicsVendor.Nvidia, IsActive: true, IsDirectMlCandidate: true)],
            IsDirectMlRuntimeAvailable: true,
            new CudaDriverCapability(IsDriverAvailable: true, DeviceCount: 1, DriverVersion: 12_040),
            IsOnnxRuntimeCudaDependencySetAvailable: true,
            IsWhisperCudaDependencySetAvailable: true);

    private static HttpResponseMessage JsonResponse(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class FakeKeyStore(string? value) : IApiKeyStore
    {
        public ApiKeyReadResult Read(PolishProvider provider) => value is null
            ? ApiKeyReadResult.Missing
            : ApiKeyReadResult.Found(value);

        public void Store(PolishProvider provider, string newValue) => throw new NotSupportedException();

        public void Delete(PolishProvider provider) => throw new NotSupportedException();
    }

    private sealed class FakeChatGptSessionSource(string accessToken) : IChatGptSessionTokenSource
    {
        public ChatGptSessionSnapshot CurrentSnapshot { get; } = new(ChatGptSessionStatus.Ready);

        public Task<ChatGptTokenAcquireResult> AcquireAccessTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatGptTokenAcquireResult(
                ChatGptTokenAcquireStatus.Ready,
                new ChatGptPlanToken(accessToken, "acct-test")));

        public Task<ChatGptTokenAcquireResult> RefreshAccessTokenAsync(
            string failedAccessToken,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.SignedOut));

        public Task RecordPlanBlockAsync(ChatGptPlanBlock block, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeOllamaHost : IOllamaModelHost
    {
        public string? ActiveModelId => null;

        public OllamaLaunchSafety CheckLaunchSafety() => OllamaLaunchSafety.SafeLocalOnly;

        public bool TryOpenOllama() => true;

        public Task<OllamaInventory> InspectAsync(string? endpoint, CancellationToken cancellationToken) =>
            Task.FromResult(new OllamaInventory(OllamaServerState.NoModels, [], OllamaFound: true));

        public Task<OllamaPullOutcome> PullAsync(
            string? endpoint,
            string modelId,
            IProgress<OllamaPullUpdate> progress,
            CancellationToken cancellationToken) =>
            Task.FromResult(OllamaPullOutcome.Succeeded);

        public Task<OllamaHostedAddResult> ResolveAndAddHostedModelAsync(
            string? endpoint,
            string advertisedId,
            IProgress<OllamaPullUpdate> progress,
            CancellationToken cancellationToken) =>
            Task.FromResult(new OllamaHostedAddResult(OllamaHostedAddOutcome.Succeeded, $"{advertisedId}-cloud"));

        public Task<OllamaWarmupOutcome> WarmUpAsync(
            string? endpoint,
            string modelId,
            CancellationToken cancellationToken) =>
            Task.FromResult(OllamaWarmupOutcome.Warmed);

        public Task<OllamaDeleteOutcome> DeleteAsync(
            string? endpoint,
            string modelId,
            CancellationToken cancellationToken) =>
            Task.FromResult(OllamaDeleteOutcome.Deleted);
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }

    private sealed class RecordingPostHogHandler : HttpMessageHandler
    {
        private readonly Lock _lock = new();

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                Bodies.Add(body);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":1}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
