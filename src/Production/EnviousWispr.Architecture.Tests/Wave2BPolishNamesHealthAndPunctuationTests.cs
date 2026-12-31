using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave2BPolishNamesHealthAndPunctuationTests
{
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly ProcessedText SampleInput = new(
        DictationSessionId.Create(),
        "so um move the meeting to thursday no wait friday");

    [Fact]
    public void FastPolishCatalogSupportsOnlyOpenAiAndAnthropicFastModels()
    {
        Assert.True(FastPolishCatalog.IsProviderSupported(PolishProvider.OpenAI));
        Assert.True(FastPolishCatalog.IsProviderSupported(PolishProvider.Anthropic));
        Assert.False(FastPolishCatalog.IsProviderSupported(PolishProvider.Gemini));
        Assert.False(FastPolishCatalog.IsProviderSupported(PolishProvider.Ollama));
        Assert.False(FastPolishCatalog.IsProviderSupported(PolishProvider.EgOne));
        Assert.False(FastPolishCatalog.IsProviderSupported(PolishProvider.None));

        Assert.True(FastPolishCatalog.IsFastModel(PolishProvider.OpenAI, "gpt-4o"));
        Assert.True(FastPolishCatalog.IsFastModel(PolishProvider.OpenAI, "gpt-4o-mini"));
        Assert.True(FastPolishCatalog.IsFastModel(PolishProvider.OpenAI, "gpt-4o-2024-08-06"));
        Assert.True(FastPolishCatalog.IsFastModel(PolishProvider.OpenAI, "gpt-5.4-mini"));
        Assert.False(FastPolishCatalog.IsFastModel(PolishProvider.OpenAI, "o3"));
        Assert.False(FastPolishCatalog.IsFastModel(PolishProvider.OpenAI, "o4-mini"));
        Assert.False(FastPolishCatalog.IsFastModel(PolishProvider.OpenAI, "gpt-5.4-pro"));
        Assert.False(FastPolishCatalog.IsFastModel(PolishProvider.OpenAI, "gpt-5.4-nano"));
        Assert.False(FastPolishCatalog.IsFastModel(PolishProvider.OpenAI, "gpt-6-luna-healthcare"));

        Assert.True(FastPolishCatalog.IsFastModel(PolishProvider.Anthropic, "claude-opus-5-5"));
        Assert.True(FastPolishCatalog.IsFastModel(PolishProvider.Anthropic, "claude-fable-5-2"));
        Assert.True(FastPolishCatalog.IsFastModel(PolishProvider.Anthropic, "claude-opus-5-5-20261201"));
        Assert.False(FastPolishCatalog.IsFastModel(PolishProvider.Anthropic, "claude-haiku-4-5"));
        Assert.False(FastPolishCatalog.IsFastModel(PolishProvider.Anthropic, "claude-sonnet-4-6"));

        Assert.False(FastPolishCatalog.IsFastModel(PolishProvider.Gemini, "gemini-3.7-flash"));
        Assert.False(FastPolishCatalog.IsFastModel(PolishProvider.Ollama, "gpt-oss:20b"));
    }

    [Fact]
    public async Task OpenAiFasterPolishSendsResponsesFastTierAndUsesFastAnswer()
    {
        const string modelId = "gpt-4o-test-fast-hit-w2b";
        FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        try
        {
            var handler = new ScriptedHandler(request =>
            {
                Assert.Equal(OpenAiPolishProvider.ResponsesEndpoint.AbsolutePath, request.RequestUri?.AbsolutePath);
                return JsonResponse(
                    """{"status":"completed","service_tier":"fast","output":[{"type":"message","content":[{"type":"output_text","text":"Move the meeting to Friday."}]}]}""");
            });
            await using var provider = new OpenAiPolishProvider(
                new FakeApiKeyStore(PolishProvider.OpenAI, "test-openai-key"),
                new CloudPolishOptions(PolishProvider.OpenAI, modelId, FasterPolish: true),
                handler);

            var result = await provider.TryPolishAsync(new PolishRequest(SampleInput, "en"));

            Assert.Equal(PolishAttemptStatus.Polished, result.Status);
            Assert.Equal("Move the meeting to Friday.", result.Output.Text);
            var exchange = Assert.Single(handler.Exchanges);
            using var body = JsonDocument.Parse(exchange.Body);
            Assert.Equal(modelId, body.RootElement.GetProperty("model").GetString());
            Assert.Equal("fast", body.RootElement.GetProperty("service_tier").GetString());
            Assert.False(body.RootElement.GetProperty("store").GetBoolean());
            Assert.True(body.RootElement.TryGetProperty("input", out _));
            Assert.False(body.RootElement.TryGetProperty("messages", out _));
            Assert.Equal(0, body.RootElement.GetProperty("temperature").GetInt32());
        }
        finally
        {
            FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        }
    }

    [Fact]
    public async Task OpenAiFasterPolishReasoningModelUsesResponsesReasoningEffort()
    {
        const string modelId = "gpt-5.4-test-fast-reasoning-w2b";
        FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        try
        {
            var handler = new ScriptedHandler(_ => JsonResponse(
                """{"status":"completed","service_tier":"fast","output":[{"type":"message","content":[{"type":"output_text","text":"Move the meeting to Friday."}]}]}"""));
            await using var provider = new OpenAiPolishProvider(
                new FakeApiKeyStore(PolishProvider.OpenAI, "test-openai-key"),
                new CloudPolishOptions(PolishProvider.OpenAI, modelId, FasterPolish: true),
                handler);

            var result = await provider.TryPolishAsync(new PolishRequest(SampleInput, "en"));

            Assert.Equal(PolishAttemptStatus.Polished, result.Status);
            using var body = JsonDocument.Parse(Assert.Single(handler.Exchanges).Body);
            Assert.Equal("low", body.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
            Assert.False(body.RootElement.TryGetProperty("temperature", out _));
        }
        finally
        {
            FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        }
    }

    [Fact]
    public async Task OpenAiFasterPolishRefusal400MemoizesFallsBackWithDefaultTierAndSkipsFastNextCall()
    {
        const string modelId = "gpt-4o-test-refusal-w2b";
        FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        try
        {
            var handler = new ScriptedHandler(request =>
            {
                if (request.RequestUri?.AbsolutePath == OpenAiPolishProvider.ResponsesEndpoint.AbsolutePath)
                {
                    return JsonResponse(
                        """{"error":{"type":"invalid_request_error","param":"service_tier","message":"Unsupported value."}}""",
                        HttpStatusCode.BadRequest);
                }

                return JsonResponse(
                    """{"choices":[{"finish_reason":"stop","message":{"content":"Move the meeting to Friday."}}]}""");
            });

            await using var provider = new OpenAiPolishProvider(
                new FakeApiKeyStore(PolishProvider.OpenAI, "test-openai-key"),
                new CloudPolishOptions(PolishProvider.OpenAI, modelId, FasterPolish: true),
                handler);

            var first = await provider.TryPolishAsync(new PolishRequest(SampleInput, "en"));
            var second = await provider.TryPolishAsync(new PolishRequest(SampleInput, "en"));

            Assert.Equal(PolishAttemptStatus.Polished, first.Status);
            Assert.Equal(PolishAttemptStatus.Polished, second.Status);
            Assert.Equal(3, handler.Exchanges.Count);
            Assert.Equal(OpenAiPolishProvider.ResponsesEndpoint.AbsolutePath, handler.Exchanges[0].Uri.AbsolutePath);
            Assert.Equal(OpenAiPolishProvider.Endpoint.AbsolutePath, handler.Exchanges[1].Uri.AbsolutePath);
            Assert.Equal(OpenAiPolishProvider.Endpoint.AbsolutePath, handler.Exchanges[2].Uri.AbsolutePath);

            using var firstFallback = JsonDocument.Parse(handler.Exchanges[1].Body);
            using var secondDirect = JsonDocument.Parse(handler.Exchanges[2].Body);
            Assert.Equal("default", firstFallback.RootElement.GetProperty("service_tier").GetString());
            Assert.Equal("default", secondDirect.RootElement.GetProperty("service_tier").GetString());
        }
        finally
        {
            FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        }
    }

    [Fact]
    public async Task OpenAiFasterPolishFastTimeoutFallsBackToStandardAndCallerCancelPreventsFallback()
    {
        const string modelId = "gpt-4o-test-budget-w2b";
        FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        try
        {
            var fastSawCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fastSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fastBudget = TimeSpan.Zero;
            var hangHandler = new ScriptedHandler(async (request, ct) =>
            {
                if (request.RequestUri?.AbsolutePath == OpenAiPolishProvider.ResponsesEndpoint.AbsolutePath)
                {
                    try
                    {
                        fastSent.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        fastSawCancel.TrySetResult();
                        throw;
                    }
                }

                return JsonResponse(
                    """{"choices":[{"finish_reason":"stop","message":{"content":"Move the meeting to Friday."}}]}""");
            });

            await using (var provider = new OpenAiPolishProvider(
                new FakeApiKeyStore(PolishProvider.OpenAI, "test-openai-key"),
                new CloudPolishOptions(PolishProvider.OpenAI, modelId, RequestTimeout: TimeSpan.FromSeconds(30), FasterPolish: true),
                hangHandler,
                // The faster try's time is up as soon as its request is out, and not by a clock the slow machine races.
                delay: (budget, token) =>
                {
                    fastBudget = budget;
                    return fastSent.Task.WaitAsync(token);
                }))
            {
                var result = await provider.TryPolishAsync(new PolishRequest(SampleInput, "en"));
                Assert.Equal(PolishAttemptStatus.Polished, result.Status);
                await fastSawCancel.Task.WaitAsync(TimeSpan.FromSeconds(10));
                // A third of the limit, which grows a little with the length of the words.
                Assert.InRange(fastBudget, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(11));
                Assert.Equal(2, hangHandler.Exchanges.Count);
                Assert.Equal(OpenAiPolishProvider.ResponsesEndpoint.AbsolutePath, hangHandler.Exchanges[0].Uri.AbsolutePath);
                Assert.Equal(OpenAiPolishProvider.Endpoint.AbsolutePath, hangHandler.Exchanges[1].Uri.AbsolutePath);
            }

            var fastStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelHandler = new ScriptedHandler(async (_, ct) =>
            {
                fastStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return JsonResponse("{}");
            });

            await using var canceledProvider = new OpenAiPolishProvider(
                new FakeApiKeyStore(PolishProvider.OpenAI, "test-openai-key"),
                new CloudPolishOptions(PolishProvider.OpenAI, modelId, RequestTimeout: TimeSpan.FromSeconds(30), FasterPolish: true),
                cancelHandler);
            using var callerCts = new CancellationTokenSource();
            var task = canceledProvider.TryPolishAsync(new PolishRequest(SampleInput, "en"), callerCts.Token);
            await fastStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await callerCts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task);
            Assert.Single(cancelHandler.Exchanges);
        }
        finally
        {
            FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        }
    }

    [Fact]
    public async Task EscapeRecoveryRequestStaysStandardSpeedWithoutFastTierOrDefaultFallbackTier()
    {
        const string modelId = "gpt-4o-test-escape-w2b";
        FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        try
        {
            var handler = new ScriptedHandler(_ => JsonResponse(
                """{"choices":[{"finish_reason":"stop","message":{"content":"Move the meeting to Friday."}}]}"""));
            await using var provider = new OpenAiPolishProvider(
                new FakeApiKeyStore(PolishProvider.OpenAI, "test-openai-key"),
                new CloudPolishOptions(PolishProvider.OpenAI, modelId, FasterPolish: true),
                handler);

            var result = await provider.TryPolishAsync(new PolishRequest(SampleInput, "en", AllowFastPolish: false));

            Assert.Equal(PolishAttemptStatus.Polished, result.Status);
            var exchange = Assert.Single(handler.Exchanges);
            Assert.Equal(OpenAiPolishProvider.Endpoint.AbsolutePath, exchange.Uri.AbsolutePath);
            using var body = JsonDocument.Parse(exchange.Body);
            Assert.False(body.RootElement.TryGetProperty("service_tier", out _));
        }
        finally
        {
            FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        }
    }

    [Fact]
    public async Task AnthropicFasterPolishSendsFastSpeedAndMemoizesRefusal400()
    {
        const string hitModel = "claude-opus-5-5-test-hit-w2b";
        const string refusedModel = "claude-sonnet-test-refuse-w2b";
        FastModeRefusals.Reset(PolishProvider.Anthropic, hitModel);
        FastModeRefusals.Reset(PolishProvider.Anthropic, refusedModel);
        try
        {
            var hitHandler = new ScriptedHandler(_ => JsonResponse(
                """{"usage":{"speed":"fast"},"stop_reason":"end_turn","content":[{"type":"text","text":"Move the meeting to Friday."}]}"""));
            await using var hitProvider = new AnthropicPolishProvider(
                new FakeApiKeyStore(PolishProvider.Anthropic, "test-anthropic-key"),
                new CloudPolishOptions(PolishProvider.Anthropic, hitModel, FasterPolish: true),
                hitHandler);

            var fastHit = await hitProvider.TryPolishAsync(new PolishRequest(SampleInput, "en"));
            Assert.Equal(PolishAttemptStatus.Polished, fastHit.Status);
            using (var hitBody = JsonDocument.Parse(Assert.Single(hitHandler.Exchanges).Body))
            {
                Assert.Equal("fast", hitBody.RootElement.GetProperty("speed").GetString());
            }

            var callIndex = 0;
            var refuseHandler = new ScriptedHandler(_ =>
            {
                callIndex++;
                if (callIndex == 1)
                {
                    return JsonResponse(
                        """{"error":{"type":"invalid_request_error","message":"'claude-sonnet' does not support the `speed` parameter."}}""",
                        HttpStatusCode.BadRequest);
                }

                return JsonResponse(
                    """{"stop_reason":"end_turn","content":[{"type":"text","text":"Move the meeting to Friday."}]}""");
            });

            await using var refuseProvider = new AnthropicPolishProvider(
                new FakeApiKeyStore(PolishProvider.Anthropic, "test-anthropic-key"),
                new CloudPolishOptions(PolishProvider.Anthropic, refusedModel, FasterPolish: true),
                refuseHandler);

            var first = await refuseProvider.TryPolishAsync(new PolishRequest(SampleInput, "en"));
            var second = await refuseProvider.TryPolishAsync(new PolishRequest(SampleInput, "en"));

            Assert.Equal(PolishAttemptStatus.Polished, first.Status);
            Assert.Equal(PolishAttemptStatus.Polished, second.Status);
            Assert.Equal(3, refuseHandler.Exchanges.Count);

            using var attempt1 = JsonDocument.Parse(refuseHandler.Exchanges[0].Body);
            using var attempt2 = JsonDocument.Parse(refuseHandler.Exchanges[1].Body);
            using var attempt3 = JsonDocument.Parse(refuseHandler.Exchanges[2].Body);
            Assert.Equal("fast", attempt1.RootElement.GetProperty("speed").GetString());
            Assert.False(attempt2.RootElement.TryGetProperty("speed", out _));
            Assert.False(attempt3.RootElement.TryGetProperty("speed", out _));
        }
        finally
        {
            FastModeRefusals.Reset(PolishProvider.Anthropic, hitModel);
            FastModeRefusals.Reset(PolishProvider.Anthropic, refusedModel);
        }
    }

    [Fact]
    public async Task PolishExecutorPropagatesAllowFastPolishFlagAndForwardingOverloadsDefaultToStandard()
    {
        var capturedRequests = new List<PolishRequest>();
        await using var stub = new RecordingPolishProvider(capturedRequests);
        var executor = new PolishExecutor(
            new ImmediateResourceAdmission(),
            new NoopPolishEffects(),
            () => []);
        var setup = new PolishSetup(stub, UsesLocalRuntime: false, RuntimeResourceKind.Cpu);

        _ = await executor.TryPolishAsync(setup, SampleInput, "en", "Notes", "en", allowFastPolish: true, CancellationToken.None);
        _ = await executor.TryPolishAsync(setup, SampleInput, "en", "Notes", "en", allowFastPolish: false, CancellationToken.None);
        _ = await executor.TryPolishAsync(setup, SampleInput, "en", CancellationToken.None);

        Assert.Equal(3, capturedRequests.Count);
        Assert.True(capturedRequests[0].AllowFastPolish);
        Assert.False(capturedRequests[1].AllowFastPolish);
        Assert.False(capturedRequests[2].AllowFastPolish);
    }

    [Fact]
    public async Task OpenAiGpt6ModelUsesReasoningEffortAndOmitsTemperatureInStandardAndFastPaths()
    {
        const string modelId = "gpt-6-astra-test-w2b";
        FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        try
        {
            var fastHandler = new ScriptedHandler(_ => JsonResponse(
                """{"status":"completed","service_tier":"fast","output":[{"type":"message","content":[{"type":"output_text","text":"Clean output."}]}]}"""));
            await using var fastProvider = new OpenAiPolishProvider(
                new FakeApiKeyStore(PolishProvider.OpenAI, "test-openai-key"),
                new CloudPolishOptions(PolishProvider.OpenAI, modelId, FasterPolish: true),
                fastHandler);
            var fastResult = await fastProvider.TryPolishAsync(new PolishRequest(SampleInput, "en"));
            Assert.Equal(PolishAttemptStatus.Polished, fastResult.Status);
            using (var fastBody = JsonDocument.Parse(Assert.Single(fastHandler.Exchanges).Body))
            {
                Assert.Equal("low", fastBody.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
                Assert.False(fastBody.RootElement.TryGetProperty("temperature", out _));
            }

            var standardHandler = new ScriptedHandler(_ => JsonResponse(
                """{"choices":[{"finish_reason":"stop","message":{"content":"Clean output."}}]}"""));
            await using var standardProvider = new OpenAiPolishProvider(
                new FakeApiKeyStore(PolishProvider.OpenAI, "test-openai-key"),
                new CloudPolishOptions(PolishProvider.OpenAI, modelId, FasterPolish: false),
                standardHandler);
            var standardResult = await standardProvider.TryPolishAsync(new PolishRequest(SampleInput, "en"));
            Assert.Equal(PolishAttemptStatus.Polished, standardResult.Status);
            using (var standardBody = JsonDocument.Parse(Assert.Single(standardHandler.Exchanges).Body))
            {
                Assert.Equal("low", standardBody.RootElement.GetProperty("reasoning_effort").GetString());
                Assert.False(standardBody.RootElement.TryGetProperty("temperature", out _));
            }
        }
        finally
        {
            FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        }
    }

    [Fact]
    public async Task AnthropicPerModelThinkingShapesHandleOpus55Fable52AndSonnet55()
    {
        const string opusModel = "claude-opus-5-5";
        const string fableModel = "claude-fable-5-2-20261201";
        const string sonnetModel = "claude-sonnet-5-5";
        FastModeRefusals.Reset(PolishProvider.Anthropic, opusModel);
        FastModeRefusals.Reset(PolishProvider.Anthropic, fableModel);
        try
        {
            var opusHandler = new ScriptedHandler(_ => JsonResponse(
                """{"usage":{"speed":"fast"},"stop_reason":"end_turn","content":[{"type":"text","text":"Clean output."}]}"""));
            await using var opusProvider = new AnthropicPolishProvider(
                new FakeApiKeyStore(PolishProvider.Anthropic, "test-key"),
                new CloudPolishOptions(PolishProvider.Anthropic, opusModel, FasterPolish: true),
                opusHandler);
            _ = await opusProvider.TryPolishAsync(new PolishRequest(SampleInput, "en"));
            using (var opusBody = JsonDocument.Parse(Assert.Single(opusHandler.Exchanges).Body))
            {
                Assert.Equal("fast", opusBody.RootElement.GetProperty("speed").GetString());
                Assert.Equal("low", opusBody.RootElement.GetProperty("output_config").GetProperty("effort").GetString());
                Assert.False(opusBody.RootElement.TryGetProperty("thinking", out _));
            }

            var fableHandler = new ScriptedHandler(_ => JsonResponse(
                """{"stop_reason":"end_turn","content":[{"type":"text","text":"Clean output."}]}"""));
            await using var fableProvider = new AnthropicPolishProvider(
                new FakeApiKeyStore(PolishProvider.Anthropic, "test-key"),
                new CloudPolishOptions(PolishProvider.Anthropic, fableModel, FasterPolish: false),
                fableHandler);
            _ = await fableProvider.TryPolishAsync(new PolishRequest(SampleInput, "en"));
            using (var fableBody = JsonDocument.Parse(Assert.Single(fableHandler.Exchanges).Body))
            {
                Assert.Equal("low", fableBody.RootElement.GetProperty("output_config").GetProperty("effort").GetString());
                Assert.False(fableBody.RootElement.TryGetProperty("thinking", out _));
            }

            var sonnetHandler = new ScriptedHandler(_ => JsonResponse(
                """{"stop_reason":"end_turn","content":[{"type":"text","text":"Clean output."}]}"""));
            await using var sonnetProvider = new AnthropicPolishProvider(
                new FakeApiKeyStore(PolishProvider.Anthropic, "test-key"),
                new CloudPolishOptions(PolishProvider.Anthropic, sonnetModel, FasterPolish: false),
                sonnetHandler);
            _ = await sonnetProvider.TryPolishAsync(new PolishRequest(SampleInput, "en"));
            using (var sonnetBody = JsonDocument.Parse(Assert.Single(sonnetHandler.Exchanges).Body))
            {
                Assert.Equal("between_tools", sonnetBody.RootElement.GetProperty("thinking").GetProperty("type").GetString());
            }
        }
        finally
        {
            FastModeRefusals.Reset(PolishProvider.Anthropic, opusModel);
            FastModeRefusals.Reset(PolishProvider.Anthropic, fableModel);
        }
    }

    [Fact]
    public async Task CloudPolishProviderBaseSharesOneOverallDeadlineAcrossFastAndFallback()
    {
        const string modelId = "gpt-4o-test-shared-deadline-w2b";
        FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        try
        {
            var fastSawCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fallbackSawCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new ScriptedHandler(async (request, ct) =>
            {
                if (request.RequestUri?.AbsolutePath == OpenAiPolishProvider.ResponsesEndpoint.AbsolutePath)
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        fastSawCancel.TrySetResult();
                        throw;
                    }
                }

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    fallbackSawCancel.TrySetResult();
                    throw;
                }

                return JsonResponse("{}");
            });

            await using var provider = new OpenAiPolishProvider(
                new FakeApiKeyStore(PolishProvider.OpenAI, "test-openai-key"),
                new CloudPolishOptions(PolishProvider.OpenAI, modelId, RequestTimeout: TimeSpan.FromMilliseconds(2_400), FasterPolish: true),
                handler);

            var result = await provider.TryPolishAsync(new PolishRequest(SampleInput, "en"));
            await fastSawCancel.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await fallbackSawCancel.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(PolishAttemptStatus.TimedOut, result.Status);
            Assert.Equal(AppErrorCode.PolishTimedOut, result.Error?.Code);
        }
        finally
        {
            FastModeRefusals.Reset(PolishProvider.OpenAI, modelId);
        }
    }

    [Fact]
    public void FasterPolishPresentationMatchesCopyVisibilityAndModelList()
    {
        var fastOpenAi = FasterPolishPresentation.Describe(
            PolishProvider.OpenAI,
            "gpt-4o-mini",
            openAiFasterPolish: true,
            anthropicFasterPolish: false);
        Assert.True(fastOpenAi.RowVisible);
        Assert.True(fastOpenAi.ToggleEnabled);
        Assert.True(fastOpenAi.ToggleOn);
        Assert.Equal("Faster replies, at twice the price.", fastOpenAi.SubtitleText);
        Assert.Contains("OpenAI charges twice its usual price", fastOpenAi.HelpText, StringComparison.Ordinal);

        var slowOpenAi = FasterPolishPresentation.Describe(
            PolishProvider.OpenAI,
            "o3",
            openAiFasterPolish: true,
            anthropicFasterPolish: false,
            listedModelIds: ["o3", "gpt-4o-mini"]);
        Assert.True(slowOpenAi.RowVisible);
        Assert.False(slowOpenAi.ToggleEnabled);
        Assert.Equal("This model has no fast mode.", slowOpenAi.SubtitleText);
        Assert.Contains("GPT-4o mini", slowOpenAi.HelpText, StringComparison.Ordinal);

        var slowAnthropic = FasterPolishPresentation.Describe(
            PolishProvider.Anthropic,
            "claude-haiku-4-5",
            openAiFasterPolish: false,
            anthropicFasterPolish: false);
        Assert.True(slowAnthropic.RowVisible);
        Assert.False(slowAnthropic.ToggleEnabled);
        Assert.Contains("Claude Opus 5.5 and Claude Fable 5.2", slowAnthropic.HelpText, StringComparison.Ordinal);

        Assert.False(FasterPolishPresentation.Describe(PolishProvider.Gemini, "gemini-3.7-flash", true, true).RowVisible);
        Assert.False(FasterPolishPresentation.Describe(PolishProvider.Ollama, "gpt-oss:20b", true, true).RowVisible);
        Assert.False(FasterPolishPresentation.Describe(PolishProvider.EgOne, "eg-1", true, true).RowVisible);
    }

    [Theory]
    [InlineData("gpt-6-luna", PolishProvider.OpenAI, "GPT-6 Luna")]
    [InlineData("gpt-4o-mini", PolishProvider.OpenAI, "GPT-4o mini")]
    [InlineData("gpt-6-astra-healthcare", PolishProvider.OpenAI, "GPT-6 Astra Healthcare")]
    [InlineData("gpt-4o-2024-08-06", PolishProvider.OpenAI, "GPT-4o (2024-08-06)")]
    [InlineData("gpt-live-1.1", PolishProvider.OpenAI, "GPT Live 1.1")]
    [InlineData("o4-mini", PolishProvider.OpenAI, "o4 mini")]
    [InlineData("chatgpt-4o-latest", PolishProvider.OpenAI, "chatgpt-4o-latest")]
    [InlineData("claude-opus-5-5", PolishProvider.Anthropic, "Claude Opus 5.5")]
    [InlineData("claude-haiku-4-5-20251001", PolishProvider.Anthropic, "Claude Haiku 4.5")]
    [InlineData("gemini-3.1-flash-lite", PolishProvider.Gemini, "Gemini 3.1 Flash Lite")]
    [InlineData("gemini-2.5-flash-preview-05-20", PolishProvider.Gemini, "Gemini 2.5 Flash Preview 05 20")]
    [InlineData("gemini-3.1-pro-preview-customtools", PolishProvider.Gemini, "Gemini 3.1 Pro Preview Custom Tools")]
    [InlineData("eg-1", PolishProvider.EgOne, "EG-1")]
    [InlineData("eg-1-mini", PolishProvider.EgOne, "EG-1 Mini")]
    [InlineData("eg-1-micro", PolishProvider.EgOne, "EG-1 Micro")]
    [InlineData("gpt-oss", PolishProvider.Ollama, "gpt-oss")]
    [InlineData("gpt-oss-120b", PolishProvider.Ollama, "gpt-oss-120b")]
    [InlineData("gemini-3-flash:cloud", PolishProvider.Ollama, "gemini-3-flash:cloud")]
    [InlineData("meta/llama3.3", null, "meta/llama3.3")]
    [InlineData("gemini-3-flash:cloud", null, "gemini-3-flash:cloud")]
    [InlineData("gpt-6-luna", null, "GPT-6 Luna")]
    public void CloudModelDisplayNamesMatchesAllModelFamiliesAndPreservesOllama(
        string modelId,
        PolishProvider? provider,
        string expected)
    {
        Assert.Equal(expected, CloudModelDisplayNames.Format(modelId, provider));
    }

    [Theory]
    [InlineData("gpt-4o-2024-02-29", "gpt-4o")]
    [InlineData("claude-haiku-4-5-20251001", "claude-haiku-4-5")]
    [InlineData("gpt-4o-2025-02-29", null)]
    [InlineData("gpt-4-20259999", null)]
    [InlineData("gpt-4-2025-1001", null)]
    [InlineData("gpt-3.5-turbo-0125", null)]
    [InlineData("claude-fable-5-1", null)]
    public void StripDateSnapshotValidatesGregorianDatesAndShapes(string modelId, string? expected)
    {
        Assert.Equal(expected, CloudModelDisplayNames.StripDateSnapshot(modelId));
    }

    [Fact]
    public void HistoryDiaryPresentationFormatsCloudNamesAndSearchesDisplayLabels()
    {
        var now = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
        var claudeEntry = new DictationHistoryEntry(
            Guid.NewGuid(),
            now,
            "Cleaned meeting summary",
            "parakeet",
            WasPolished: true,
            WasDelivered: true,
            ExpiresAt: null,
            OriginalText: "raw",
            LanguageCode: "en",
            PolishProviderId: "anthropic",
            PolishModelId: "claude-haiku-4-5-20251001");
        var ollamaEntry = new DictationHistoryEntry(
            Guid.NewGuid(),
            now.AddMinutes(-2),
            "Local polish output",
            "parakeet",
            WasPolished: true,
            WasDelivered: true,
            ExpiresAt: null,
            OriginalText: "raw",
            LanguageCode: "en",
            PolishProviderId: "ollama",
            PolishModelId: "gpt-oss:20b");

        Assert.Equal(
            "Claude Haiku 4.5",
            HistoryDiaryPresentation.FormatPolishModelLabel(
                claudeEntry.PolishModelId,
                HistoryDiaryPresentation.ParsePolishProviderId(claudeEntry.PolishProviderId)));
        Assert.Equal(
            "gpt-oss:20b",
            HistoryDiaryPresentation.FormatPolishModelLabel(
                ollamaEntry.PolishModelId,
                HistoryDiaryPresentation.ParsePolishProviderId(ollamaEntry.PolishProviderId)));

        var matches = HistoryPresenter.Filter(
            [claudeEntry, ollamaEntry],
            "Claude Haiku 4.5",
            HistoryKindFilter.All,
            HistoryDateRangeFilter.AnyTime,
            now,
            TimeZoneInfo.Utc);
        Assert.Equal([claudeEntry.Id], matches.Select(entry => entry.Id));
    }

    [Fact]
    public async Task CloudPolishModelCatalogCheckSavedKeyHealthDetectsRejectedAvailableAndWithdrawnModels()
    {
        var rejectedHandler = new ScriptedHandler(_ => JsonResponse("{}", HttpStatusCode.Unauthorized));
        using (var rejectedCatalog = new CloudPolishModelCatalog(
            new FakeApiKeyStore(PolishProvider.OpenAI, "bad-key"),
            rejectedHandler))
        {
            var result = await rejectedCatalog.CheckSavedKeyHealthAsync(PolishProvider.OpenAI, "gpt-4o-mini");
            Assert.Equal(CloudKeyHealthStatus.KeyRejected, result.Status);
        }

        var readyHandler = new ScriptedHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/gpt-4.1-nano", StringComparison.Ordinal))
            {
                return JsonResponse("""{"error":{"message":"Model not found"}}""", HttpStatusCode.NotFound);
            }

            if (path.EndsWith("/claude-haiku-4-5", StringComparison.Ordinal))
            {
                return JsonResponse("""{"id":"claude-haiku-4-5"}""");
            }

            if (path.EndsWith("/gpt-5-transient", StringComparison.Ordinal))
            {
                return JsonResponse("{}", HttpStatusCode.ServiceUnavailable);
            }

            return JsonResponse("""{"data":[{"id":"gpt-4o-mini"},{"id":"gpt-5.4"},{"id":"claude-haiku-4-5-20251001"}]}""");
        });
        using (var readyCatalog = new CloudPolishModelCatalog(
            new FakeApiKeyStore(PolishProvider.OpenAI, "good-key"),
            readyHandler))
        {
            var valid = await readyCatalog.CheckSavedKeyHealthAsync(PolishProvider.OpenAI, "gpt-4o-mini");
            var withdrawn = await readyCatalog.CheckSavedKeyHealthAsync(PolishProvider.OpenAI, "gpt-4.1-nano");
            var inconclusiveLookup = await readyCatalog.CheckSavedKeyHealthAsync(PolishProvider.OpenAI, "gpt-5-transient");
            Assert.Equal(CloudKeyHealthStatus.Accepted, valid.Status);
            Assert.Equal(CloudKeyHealthStatus.ModelUnavailable, withdrawn.Status);
            Assert.Equal("gpt-4.1-nano", withdrawn.CheckedModelId);
            Assert.Equal(CloudKeyHealthStatus.Inconclusive, inconclusiveLookup.Status);
        }

        using (var aliasCatalog = new CloudPolishModelCatalog(
            new FakeApiKeyStore(PolishProvider.Anthropic, "good-key"),
            readyHandler))
        {
            var aliasAccepted = await aliasCatalog.CheckSavedKeyHealthAsync(PolishProvider.Anthropic, "claude-haiku-4-5");
            Assert.Equal(CloudKeyHealthStatus.Accepted, aliasAccepted.Status);
        }

        using var missingCatalog = new CloudPolishModelCatalog(
            new FakeApiKeyStore(PolishProvider.OpenAI, value: null));
        var missing = await missingCatalog.CheckSavedKeyHealthAsync(PolishProvider.OpenAI, "gpt-4o-mini");
        Assert.Equal(CloudKeyHealthStatus.NotApplicable, missing.Status);
    }

    [Fact]
    public async Task CloudKeyLaunchCheckerRetriesOnceOnActivationAndIgnoresSupersededResult()
    {
        var outcomes = new List<CloudKeyLaunchOutcome>();
        var callNumber = 0;
        var checker = new CloudKeyLaunchChecker(
            (_, model, _) =>
            {
                callNumber++;
                return Task.FromResult(callNumber == 1
                    ? new CloudKeyHealthResult(CloudKeyHealthStatus.Inconclusive, [], model)
                    : new CloudKeyHealthResult(CloudKeyHealthStatus.KeyRejected, [], model));
            },
            outcomes.Add);

        await checker.TryStartAsync(hasCompletedOnboarding: true, PolishProvider.OpenAI, "gpt-4o-mini");
        Assert.True(checker.HasPendingRetry);
        Assert.Single(outcomes);
        Assert.Equal(CloudKeyHealthStatus.Inconclusive, outcomes[0].Status);

        await checker.TryRetryOnActivationAsync(PolishProvider.OpenAI, "gpt-4o-mini");
        Assert.False(checker.HasPendingRetry);
        Assert.Equal(2, outcomes.Count);
        Assert.Equal(CloudKeyHealthStatus.KeyRejected, outcomes[1].Status);
        Assert.True(outcomes[1].IsRetry);

        await checker.TryRetryOnActivationAsync(PolishProvider.OpenAI, "gpt-4o-mini");
        Assert.Equal(2, outcomes.Count);

        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleOutcomes = new List<CloudKeyLaunchOutcome>();
        var staleChecker = new CloudKeyLaunchChecker(
            async (_, model, _) =>
            {
                probeEntered.TrySetResult();
                await releaseProbe.Task;
                return new CloudKeyHealthResult(CloudKeyHealthStatus.KeyRejected, [], model);
            },
            staleOutcomes.Add);

        var launchTask = staleChecker.TryStartAsync(hasCompletedOnboarding: true, PolishProvider.OpenAI, "gpt-4o-mini");
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(staleChecker.IsCurrent(PolishProvider.OpenAI, 0));
        staleChecker.Invalidate(PolishProvider.OpenAI);
        Assert.False(staleChecker.IsCurrent(PolishProvider.OpenAI, 0));
        Assert.True(staleChecker.IsCurrent(PolishProvider.OpenAI, 1));
        releaseProbe.SetResult();
        await launchTask;
        Assert.Empty(staleOutcomes);
    }

    [Fact]
    public void SetupLeaveGuardAndHistoryReadinessSurfaceWithdrawnCloudModel()
    {
        var facts = new PolishSetupFacts(
            Provider: PolishProvider.OpenAI,
            CloudHasStoredKey: true,
            CloudKeyRejected: false,
            CloudHasUnsavedKeyDraft: false,
            SelectedModelId: "gpt-4.1-nano",
            OllamaSnapshotKnown: false,
            OllamaServer: null,
            OllamaFound: false,
            OllamaDownloading: false,
            OllamaSelectedModelInstalled: false,
            SelectedEgOneState: null,
            EgOneServerExecutableExists: false,
            CloudModelUnavailable: true);

        Assert.Equal(PolishSetupProblemKind.CloudModelUnavailable, PolishSetupLeaveGuard.DiagnoseProblem(facts));
        var content = PolishSetupLeaveGuard.BuildContent(new PolishSetupLeaveRequest(
            SettingsRoute.Normalize("history"),
            PolishProvider.OpenAI,
            PolishSetupProblemKind.CloudModelUnavailable,
            KeyNotSaved: false,
            EgOneModelId: null,
            GoBackProvider: null,
            SelectedModelId: "gpt-4.1-nano"));
        Assert.Contains("GPT-4.1 nano", content.Message, StringComparison.Ordinal);

        var readiness = HistoryPlaybackPresentation.DescribePolishReadiness(
            PolishProvider.OpenAI,
            "gpt-4.1-nano",
            isEgOneReady: false,
            isOllamaEndpointValid: false,
            hasCloudCredential: true,
            isCloudKeyRejected: false,
            isCloudModelUnavailable: true);
        Assert.False(readiness.IsReady);
        Assert.Equal("OpenAI \u00B7 Model unavailable", readiness.StatusText);

        var badge = HistoryPlaybackPresentation.ApplyCloudKeyHealthToBadge(
            EnginePolishPresentation.DescribeActivePolishProvider(PolishProvider.OpenAI, null, false, false),
            PolishProvider.OpenAI,
            isKeyRejected: false,
            unavailableModelId: "gpt-4.1-nano");
        Assert.Equal("Model unavailable", badge.BadgeText);
        Assert.Contains("GPT-4.1 nano", badge.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void InverseTextNormalizerWhenEnglishPeriodWordDisabledKeepsPeriodWordButConvertsFullStop()
    {
        var periodPhrase = InverseTextNormalizer.Normalize(
            "the grace period expires",
            spokenPunctuation: true,
            spokenSymbols: true,
            englishPeriodWord: false,
            out var periodFullStop);
        Assert.Equal("the grace period expires", periodPhrase);
        Assert.False(periodFullStop);

        var periodWithRecognizerDot = InverseTextNormalizer.Normalize(
            "wait period.",
            spokenPunctuation: true,
            spokenSymbols: true,
            englishPeriodWord: false,
            out var recognizedPeriodFullStop);
        Assert.Equal("wait period.", periodWithRecognizerDot);
        Assert.False(recognizedPeriodFullStop);

        var fullStopPhrase = InverseTextNormalizer.Normalize(
            "the grace period expires full stop",
            spokenPunctuation: true,
            spokenSymbols: true,
            englishPeriodWord: false,
            out var explicitFullStop);
        Assert.Equal("the grace period expires.", fullStopPhrase);
        Assert.True(explicitFullStop);

        var defaultPeriodWord = InverseTextNormalizer.Normalize(
            "hello period",
            spokenPunctuation: true,
            spokenSymbols: true,
            englishPeriodWord: true,
            out var enabledFullStop);
        Assert.Equal("hello.", defaultPeriodWord);
        Assert.True(enabledFullStop);
    }

    [Fact]
    public async Task DeterministicTextPipelineRespectsEnglishPeriodWordAndStartWordsFromPreferences()
    {
        var prefs = DictationPreferences.Default with
        {
            SpokenPunctuationEnabled = true,
            EnglishPeriodWordEnabled = false,
            SpokenPunctuationStartWords = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["en"] = "command",
            },
        };
        var options = DeterministicTextOptions.From(prefs);
        Assert.False(options.EnglishPeriodWordEnabled);
        Assert.Equal("command", options.SpokenPunctuationStartWords?["en"]);

        var pipeline = PatientPipeline.Create();
        var bareResult = await pipeline.ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "the grace period expires full stop", "whisper", DetectedLanguage: "en"),
            CustomWords: [],
            Options: options with { SpokenPunctuationStartWords = null }));
        Assert.Equal("the grace period expires.", bareResult.Output.Text);

        var startWordPeriodIgnored = await pipeline.ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "grace command period command full stop", "whisper", DetectedLanguage: "en"),
            CustomWords: [],
            Options: options));
        Assert.Contains("command period", startWordPeriodIgnored.Output.Text, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".", startWordPeriodIgnored.Output.Text, StringComparison.Ordinal);

        var clearedGermanOverride = await pipeline.ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "Hallo Punkt", "whisper", DetectedLanguage: "de"),
            CustomWords: [],
            Options: options with
            {
                SpokenPunctuationStartWords = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["de"] = string.Empty,
                },
            }));
        Assert.Equal("Hallo.", clearedGermanOverride.Output.Text);
    }

    [Fact]
    public void SpokenPunctuationEditorValidatesSavesResetsAndUpdatesExampleLive()
    {
        var editor = new SpokenPunctuationEditorPresentation(
            initialOverrides: null,
            englishPeriodWordEnabled: true,
            initialDictationLanguage: "de-DE");

        Assert.Equal("de", editor.Language);
        Assert.Equal("Diktiere", editor.Draft);
        Assert.Equal("Say \"Diktiere Punkt\" to insert a period.", editor.ExampleLine);
        Assert.False(editor.ShowsNoStartWordWarning);

        editor.UserEdited("say please");
        Assert.False(editor.CommitDraft());
        Assert.Equal(StartWordRejectionReason.NotOneToken, editor.Rejection);
        Assert.Equal("Diktiere", editor.Draft);

        editor.UserEdited("Punkt");
        Assert.False(editor.CommitDraft());
        Assert.Equal(StartWordRejectionReason.CollidesWithCommand, editor.Rejection);

        editor.UserEdited("Sag");
        Assert.True(editor.CommitDraft());
        Assert.Null(editor.Rejection);
        Assert.Equal("Sag", editor.CurrentOverrides?["de"]);
        Assert.Equal("Say \"Sag Punkt\" to insert a period.", editor.ExampleLine);

        editor.UserEdited(string.Empty);
        Assert.True(editor.ShowsNoStartWordWarning);
        Assert.True(editor.CommitDraft());
        Assert.Equal(string.Empty, editor.CurrentOverrides?["de"]);
        Assert.True(editor.HasNoStartWord);

        editor.Reset();
        Assert.Equal("Diktiere", editor.Draft);
        Assert.Null(editor.CurrentOverrides);

        editor.SelectLanguage("en");
        Assert.Equal(string.Empty, editor.Draft);
        Assert.Equal("Say \"period\" to insert a period.", editor.ExampleLine);
        editor.SetEnglishPeriodWordEnabled(false);
        Assert.Equal("Say \"full stop\" to insert a period.", editor.ExampleLine);

        editor.UserEdited("1invalid");
        Assert.False(editor.SettleForClosing());
        Assert.Equal(StartWordRejectionReason.InvalidCharacters, editor.Rejection);
        Assert.True(editor.SettleForClosing());
    }

    [Fact]
    public async Task SettingsStoreAndPresenterRoundTripWave2BFieldsAndMigrateV32Safely()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var store = new JsonSettingsStore(path);
            var startWords = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["en"] = "command",
                ["fr"] = string.Empty,
            };
            var before = AppSettings.Default with
            {
                UserData = ReusableUserData.Empty.WithHasSeededStarterSnippets(true),
            };
            using var presenter = new SettingsPresenter(store, before);
            var input = CreateGeneralSettingsInput() with
            {
                OpenAiFasterPolish = true,
                AnthropicFasterPolish = true,
                SpokenPunctuationStartWords = startWords,
                EnglishPeriodWordEnabled = false,
            };

            var saveOutcome = await presenter.SaveGeneralAsync(input);
            Assert.True(saveOutcome.Saved);

            var reloaded = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Loaded, reloaded.Status);
            Assert.True(reloaded.Settings.Preferences.Polish.OpenAiFasterPolish);
            Assert.True(reloaded.Settings.Preferences.Polish.AnthropicFasterPolish);
            Assert.False(reloaded.Settings.Preferences.Dictation.EnglishPeriodWordEnabled);
            Assert.Equal("command", reloaded.Settings.Preferences.Dictation.SpokenPunctuationStartWords?["en"]);
            Assert.Equal(string.Empty, reloaded.Settings.Preferences.Dictation.SpokenPunctuationStartWords?["fr"]);

            var portablePath = Path.Combine(directory, "profile.json");
            var profiles = new JsonPortableProfileService();
            var export = await profiles.ExportAsync(reloaded.Settings.ToPortableProfile(), portablePath);
            Assert.True(export.Succeeded);
            var import = await profiles.ImportAsync(portablePath);
            Assert.Equal(PortableProfileImportStatus.Imported, import.Status);
            Assert.Equal(reloaded.Settings.ToPortableProfile(), import.Profile);

            var v32Path = Path.Combine(directory, "settings-v32.json");
            var node = JsonNode.Parse(JsonSerializer.Serialize(AppSettings.Default, JsonSettingsStore.SerializerOptions))!.AsObject();
            node["schemaVersion"] = 32;
            var dictationNode = node["preferences"]!["dictation"]!.AsObject();
            dictationNode.Remove("spokenPunctuationStartWords");
            dictationNode.Remove("englishPeriodWordEnabled");
            var polishNode = node["preferences"]!["polish"]!.AsObject();
            polishNode.Remove("openAiFasterPolish");
            polishNode.Remove("anthropicFasterPolish");
            await File.WriteAllTextAsync(v32Path, node.ToJsonString(JsonSettingsStore.SerializerOptions));

            var migrated = await new JsonSettingsStore(v32Path).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migrated.Status);
            Assert.Equal(32, migrated.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migrated.Settings.SchemaVersion);
            Assert.True(migrated.Settings.Preferences.Dictation.EnglishPeriodWordEnabled);
            Assert.Null(migrated.Settings.Preferences.Dictation.SpokenPunctuationStartWords);
            Assert.False(migrated.Settings.Preferences.Polish.OpenAiFasterPolish);
            Assert.False(migrated.Settings.Preferences.Polish.AnthropicFasterPolish);
        });
    }

    [Fact]
    public void SettingsPageViewXamlExposesFasterPolishAndSpokenPunctuationConfigureControls()
    {
        var root = FindRepositoryRoot();
        var document = AppXamlSources.LoadMainWindowAndPagesDocument(root);

        XElement? FindNamed(string name) => document.Descendants().FirstOrDefault(el =>
            string.Equals((string?)el.Attribute(XName.Get("Name", XamlNamespace)), name, StringComparison.Ordinal));

        var configureButton = FindNamed("ConfigureSpokenPunctuationButton");
        var spokenToggle = FindNamed("SpokenPunctuationToggle");
        Assert.NotNull(configureButton);
        Assert.NotNull(spokenToggle);
        Assert.Same(spokenToggle!.Parent, configureButton!.Parent);
        Assert.Equal("Grid", spokenToggle.Parent?.Name.LocalName);

        var fasterRow = FindNamed("FasterPolishRow");
        var fasterToggle = FindNamed("FasterPolishToggle");
        var cloudPanel = FindNamed("CloudPolishSettingsPanel");
        Assert.NotNull(fasterRow);
        Assert.NotNull(fasterToggle);
        Assert.NotNull(cloudPanel);
        Assert.Contains(fasterRow!, cloudPanel!.Descendants());
        Assert.Equal("Collapsed", (string?)fasterRow!.Attribute("Visibility"));

        var picker = FindNamed("PolishModelPicker");
        Assert.NotNull(picker);
        Assert.Equal("{StaticResource BrandTrimmedDisplayNameTemplate}", (string?)picker!.Attribute("ItemTemplate"));

        var pageCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "Settings", "DictationEngineSectionView.xaml.cs"));
        Assert.Contains("ConfigureSpokenPunctuationButton_Click", pageCs, StringComparison.Ordinal);

        var presentationCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.Presentation", "EnviousWispr.Presentation.csproj"));
        Assert.DoesNotContain("EnviousWispr.LLM", presentationCs, StringComparison.Ordinal);
    }

    private static GeneralSettingsInput CreateGeneralSettingsInput() => new(
        RecordingShortcut: "F8",
        CancelShortcut: "Escape",
        QuickAddShortcut: "Ctrl+Alt+W",
        FinalEngineIndex: 0,
        WordCorrection: true,
        FillerRemoval: false,
        EmojiFormatter: true,
        SpokenPunctuation: false,
        WhisperLanguage: "fr",
        EnglishSpellingIndex: 1,
        RecordingModeIndex: 1,
        EscapeRecovery: true,
        AutoStop: true,
        AutoStopSeconds: 3.5,
        PolishProviderIndex: 3,
        PolishModel: "llama3",
        OllamaEndpoint: "http://localhost:11434",
        HistoryEnabled: true,
        HistoryRetentionDays: 45,
        ThemeIndex: 2,
        LivePreview: true,
        OverlayPositionIndex: 1,
        LevelRailPill: true,
        PlayRecordingSounds: true,
        RecordingSoundPairing: RecordingSoundPairing.AirGlint,
        CopyInsteadOfPaste: true,
        LocalDiagnostics: true,
        DiagnosticRetentionDays: 30,
        ShareTelemetry: true,
        TelemetryAvailable: true,
        PasteLastShortcut: "Alt+Shift+Z",
        CopyLastShortcut: "Ctrl+Shift+F9");

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }

    private static HttpResponseMessage JsonResponse(
        string body,
        HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class FakeApiKeyStore(PolishProvider provider, string? value) : IApiKeyStore
    {
        public ApiKeyReadResult Read(PolishProvider requestedProvider)
        {
            Assert.Equal(provider, requestedProvider);
            return value is null ? ApiKeyReadResult.Missing : ApiKeyReadResult.Found(value);
        }

        public void Store(PolishProvider requestedProvider, string newValue) =>
            throw new NotSupportedException();

        public void Delete(PolishProvider requestedProvider) =>
            throw new NotSupportedException();
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;

        public ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> send)
            : this((request, _) => Task.FromResult(send(request)))
        {
        }

        public ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        {
            _send = send;
        }

        public List<CapturedExchange> Exchanges { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var contentHeaders = request.Content?.Headers
                ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>();
            var headers = request.Headers
                .Concat(contentHeaders)
                .ToDictionary(
                    pair => pair.Key,
                    pair => string.Join(",", pair.Value),
                    StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(CancellationToken.None);
            Exchanges.Add(new CapturedExchange(
                request.RequestUri ?? throw new InvalidOperationException(),
                headers,
                body));
            return await _send(request, cancellationToken);
        }
    }

    private sealed record CapturedExchange(
        Uri Uri,
        IReadOnlyDictionary<string, string> Headers,
        string Body);

    private sealed class RecordingPolishProvider(List<PolishRequest> recorded) : IPolishProvider
    {
        public string ProviderId => "recording";

        public Task<PolishResult> TryPolishAsync(
            PolishRequest request,
            CancellationToken cancellationToken = default)
        {
            recorded.Add(request);
            return Task.FromResult(new PolishResult(request.Input, PolishAttemptStatus.Unchanged));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ImmediateResourceAdmission : IRuntimeResourceAdmission
    {
        public Task<RuntimeResourceAcquireResult> AcquireAsync(
            RuntimeResourceKind resource,
            RuntimeWorkloadKind workload,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeResourceAcquireResult(true, new NoopLease()));

        private sealed class NoopLease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class NoopPolishEffects : IPolishAttemptEffects
    {
        public void RecordPolishStarted(string providerId)
        {
        }

        public void RecordPolishFinished(
            string providerId,
            PolishResult result,
            bool usesLocalRuntime,
            long elapsedMilliseconds)
        {
        }
    }
}
