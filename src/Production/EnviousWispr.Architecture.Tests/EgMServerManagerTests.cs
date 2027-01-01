using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.LLM.EgM;
using Xunit;

namespace EnviousWispr.Architecture.Tests;

public sealed class EgMServerManagerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _serverExe;
    private readonly string _modelDir;
    private readonly string _modelEntry;
    private readonly string _loraFile;

    public EgMServerManagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ew-egm-test-{Guid.NewGuid():N}");
        _modelDir = Path.Combine(_tempRoot, "models", "egm");
        var binDir = Path.Combine(_tempRoot, "bin");
        Directory.CreateDirectory(_modelDir);
        Directory.CreateDirectory(binDir);

        _serverExe = Path.Combine(binDir, "llama-server.exe");
        _modelEntry = Path.Combine(_modelDir, EgMRuntimeDefaults.ModelEntrypointFilename);
        _loraFile = Path.Combine(_modelDir, EgMRuntimeDefaults.LoraFilename);

        File.WriteAllBytes(_serverExe, []);
        File.WriteAllBytes(_modelEntry, []);
        File.WriteAllBytes(_loraFile, []);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task StartGpuFitModeUsesRelativeLoraWithoutDriveColonEvenUnderCommaLocale()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

            var launcher = new FakeProcessLauncher();
            var handler = new StubHttpHandler(_ => Task.FromResult(JsonOk("""[{"id":0,"path":"egm-12b-biz-dpo-v2-lora.gguf","scale":0.45}]""")));
            handler.OnHealth = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

            var options = CreateOptions(preferGpu: true, allowCpuFallback: true);
            await using var manager = new EgMServerManager(
                options,
                handler,
                launcher,
                new FakeGpuProbe(vulkanAvailable: true),
                TimeProvider.System,
                () => 19_001);

            var endpoint = await manager.EnsureReadyAsync();

            Assert.NotNull(endpoint);
            Assert.Equal(EgMRuntimeMode.GpuFit, endpoint.RuntimeMode);
            var spec = Assert.Single(launcher.LaunchSpecs);
            Assert.Equal(Path.GetFullPath(_modelDir), spec.WorkingDirectory);

            var args = spec.Arguments;
            AssertArgPair(args, "-m", EgMRuntimeDefaults.ModelEntrypointFilename);
            AssertArgPair(args, "--lora-scaled", "egm-12b-biz-dpo-v2-lora.gguf:0.4500");
            AssertArgPair(args, "--fit", "on");
            AssertArgPair(args, "--fit-ctx", "16384");
            AssertArgPair(args, "--fit-target", "1024");
            AssertArgPair(args, "--reasoning", "on");
            AssertArgPair(args, "--reasoning-format", "deepseek");
            AssertArgPair(args, "--reasoning-budget", "256");
            Assert.Contains("--cache-prompt", args);

            // Never pass --gpu-layers 99 to EG-M 12B.
            var gpuLayersIndex = IndexOfArg(args, "--gpu-layers");
            Assert.Equal(-1, gpuLayersIndex);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void CreateArgumentsRejectsColonOrRootedLoraPathAndRespectsReasoningOff()
    {
        var options = CreateOptions(preferGpu: false, enableReasoning: false);

        Assert.False(EgMServerManager.IsSafeRelativeLoraArgument(@"C:\weights\adapter.gguf"));
        Assert.False(EgMServerManager.IsSafeRelativeLoraArgument("sub:adapter.gguf"));
        Assert.False(EgMServerManager.IsSafeRelativeLoraArgument("a,b.gguf"));
        Assert.Throws<ArgumentException>(() => EgMServerManager.CreateArguments(
            options,
            EgMRuntimeMode.CpuOnly,
            EgMRuntimeDefaults.ModelEntrypointFilename,
            @"C:\bad\lora.gguf",
            19_002,
            "tok"));

        var cpuArgs = EgMServerManager.CreateArguments(
            options,
            EgMRuntimeMode.CpuOnly,
            EgMRuntimeDefaults.ModelEntrypointFilename,
            EgMRuntimeDefaults.LoraFilename,
            19_002,
            "tok");

        AssertArgPair(cpuArgs, "--gpu-layers", "0");
        AssertArgPair(cpuArgs, "--fit", "off");
        AssertArgPair(cpuArgs, "--reasoning", "off");
        Assert.Equal(-1, IndexOfArg(cpuArgs, "--reasoning-budget"));
    }

    [Fact]
    public async Task StartUnsafeLoraDelimiterInPathFailsWithInvalidAdapterPath()
    {
        var nestedDir = Path.Combine(_tempRoot, "sub;dir");
        Directory.CreateDirectory(nestedDir);
        var unsafeLora = Path.Combine(_modelDir, "sub,lora.gguf");
        File.WriteAllBytes(unsafeLora, []);

        var launcher = new FakeProcessLauncher();
        var options = CreateOptions(loraPath: unsafeLora);
        await using var manager = new EgMServerManager(
            options,
            new StubHttpHandler(),
            launcher,
            new FakeGpuProbe(vulkanAvailable: true),
            TimeProvider.System,
            () => 19_003);

        var endpoint = await manager.EnsureReadyAsync();

        Assert.Null(endpoint);
        Assert.Equal(EgMStartFailure.InvalidAdapterPath, manager.LastStartFailure);
        Assert.Empty(launcher.LaunchSpecs);
    }

    [Fact]
    public async Task StartVulkanUnavailableStartsInCpuOnlyModeWithExplicitThreadBudget()
    {
        var launcher = new FakeProcessLauncher();
        var handler = new StubHttpHandler(_ => Task.FromResult(JsonOk("""[{"id":0,"path":"egm-12b-biz-dpo-v2-lora.gguf","scale":0.45}]""")));
        handler.OnHealth = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

        var options = CreateOptions(preferGpu: true, allowCpuFallback: true, threads: 6, batchThreads: 12);
        await using var manager = new EgMServerManager(
            options,
            handler,
            launcher,
            new FakeGpuProbe(vulkanAvailable: false),
            TimeProvider.System,
            () => 19_004);

        var endpoint = await manager.EnsureReadyAsync();

        Assert.NotNull(endpoint);
        Assert.Equal(EgMRuntimeMode.CpuOnly, endpoint.RuntimeMode);
        Assert.False(manager.GetDiagnostics().UsedCpuFallback);
        var spec = Assert.Single(launcher.LaunchSpecs);
        AssertArgPair(spec.Arguments, "--gpu-layers", "0");
        AssertArgPair(spec.Arguments, "--fit", "off");
        AssertArgPair(spec.Arguments, "--threads", "6");
        AssertArgPair(spec.Arguments, "--threads-batch", "12");
    }

    [Fact]
    public async Task StartGpuFitHealthFailureRetriesOnceOnCpuFallbackAndKillsFailedProcess()
    {
        var firstProcess = new FakeProcessHandle(101);
        var secondProcess = new FakeProcessHandle(202);
        var launcher = new FakeProcessLauncher(firstProcess, secondProcess);

        var ports = new Queue<int>([19_010, 19_011]);
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.Port == 19_011)
            {
                return Task.FromResult(JsonOk("""[{"id":0,"path":"egm-12b-biz-dpo-v2-lora.gguf","scale":0.45}]"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });
        handler.OnHealth = req =>
        {
            if (req.RequestUri!.Port == 19_010)
            {
                firstProcess.MarkExited(1);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };

        var options = CreateOptions(preferGpu: true, allowCpuFallback: true);
        await using var manager = new EgMServerManager(
            options,
            handler,
            launcher,
            new FakeGpuProbe(vulkanAvailable: true),
            TimeProvider.System,
            ports.Dequeue);

        var endpoint = await manager.EnsureReadyAsync();

        Assert.NotNull(endpoint);
        Assert.Equal(EgMRuntimeMode.CpuFallback, endpoint.RuntimeMode);
        Assert.Equal(202, manager.OwnedProcessId);
        Assert.Equal(2, launcher.LaunchSpecs.Count);
        Assert.Equal(2, manager.GetDiagnostics().AttemptCount);
        Assert.True(manager.GetDiagnostics().UsedCpuFallback);
        AssertArgPair(launcher.LaunchSpecs[0].Arguments, "--fit", "on");
        AssertArgPair(launcher.LaunchSpecs[1].Arguments, "--gpu-layers", "0");
    }

    [Theory]
    [InlineData("""[{"id":0,"path":"egm-12b-biz-dpo-v2-lora.gguf","scale":0.0}]""", HttpStatusCode.OK)]
    [InlineData("""[]""", HttpStatusCode.OK)]
    [InlineData("""{}""", HttpStatusCode.InternalServerError)]
    public async Task StartLoraAdapterUnverifiedFailsStartupAndKillsProcess(string loraBody, HttpStatusCode loraStatus)
    {
        var process = new FakeProcessHandle(303);
        var launcher = new FakeProcessLauncher(process);
        var handler = new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(loraStatus)
        {
            Content = new StringContent(loraBody, Encoding.UTF8, "application/json"),
        }));
        handler.OnHealth = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

        var options = CreateOptions(preferGpu: false, allowCpuFallback: false);
        await using var manager = new EgMServerManager(
            options,
            handler,
            launcher,
            new FakeGpuProbe(vulkanAvailable: false),
            TimeProvider.System,
            () => 19_020);

        var endpoint = await manager.EnsureReadyAsync();

        Assert.Null(endpoint);
        Assert.Equal(EgMStartFailure.LoraVerificationFailed, manager.LastStartFailure);
        Assert.True(process.KillCalled);
        Assert.Null(manager.OwnedProcessId);
    }

    [Fact]
    public async Task StopAsyncAndCancellationMidHealthKillSpawnedProcessCleanly()
    {
        var p1 = new FakeProcessHandle(401);
        var p2 = new FakeProcessHandle(402);
        var launcher = new FakeProcessLauncher(p1, p2);
        var handler = new StubHttpHandler(_ => Task.FromResult(JsonOk("""[{"id":0,"path":"egm-12b-biz-dpo-v2-lora.gguf","scale":0.45}]""")));

        var healthAttempts = 0;
        handler.OnHealth = _ =>
        {
            healthAttempts++;
            return Task.FromResult(new HttpResponseMessage(
                healthAttempts == 1 ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable));
        };

        var options = CreateOptions(
            preferGpu: false,
            allowCpuFallback: false,
            startupTimeout: TimeSpan.FromSeconds(5),
            healthPollInterval: TimeSpan.FromMilliseconds(15));
        await using var manager = new EgMServerManager(
            options,
            handler,
            launcher,
            new FakeGpuProbe(vulkanAvailable: false),
            TimeProvider.System,
            () => 19_030);

        var endpoint = await manager.EnsureReadyAsync();
        Assert.NotNull(endpoint);
        Assert.Equal(401, manager.OwnedProcessId);

        await manager.StopAsync();
        Assert.True(p1.KillCalled);
        Assert.Null(manager.OwnedProcessId);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.EnsureReadyAsync(cts.Token));
        Assert.True(p2.KillCalled);
        Assert.Null(manager.OwnedProcessId);
    }

    [Fact]
    public async Task BorrowAsyncSerializesCallersAndTearsDownBetweenLeases()
    {
        var p1 = new FakeProcessHandle(501);
        var p2 = new FakeProcessHandle(502);
        var launcher = new FakeProcessLauncher(p1, p2);
        var handler = new StubHttpHandler(_ => Task.FromResult(JsonOk("""[{"id":0,"path":"egm-12b-biz-dpo-v2-lora.gguf","scale":0.45}]""")));
        handler.OnHealth = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

        var portSeed = 19_040;
        var options = CreateOptions(preferGpu: false, allowCpuFallback: false);
        await using var manager = new EgMServerManager(
            options,
            handler,
            launcher,
            new FakeGpuProbe(vulkanAvailable: false),
            TimeProvider.System,
            () => Interlocked.Increment(ref portSeed));

        var activeLeases = 0;
        var maxConcurrent = 0;

        async Task RunBorrowAsync()
        {
            await using var lease = await manager.BorrowAsync();
            Assert.NotNull(lease);
            var nowActive = Interlocked.Increment(ref activeLeases);
            maxConcurrent = Math.Max(maxConcurrent, nowActive);
            await Task.Delay(30);
            Interlocked.Decrement(ref activeLeases);
        }

        await Task.WhenAll(RunBorrowAsync(), RunBorrowAsync());

        Assert.Equal(1, maxConcurrent);
        Assert.True(p1.KillCalled);
        Assert.True(p2.KillCalled);
        Assert.Null(manager.OwnedProcessId);
    }

    [Fact]
    public async Task ProviderSummarizeAsyncRetriesThinkingOnLengthAndTearsDownServerOnCompletion()
    {
        var process = new FakeProcessHandle(601);
        var launcher = new FakeProcessLauncher(process);
        var capturedBodies = new ConcurrentQueue<(string Auth, string Json)>();
        var completionTurn = 0;

        var handler = new StubHttpHandler(_ => Task.FromResult(JsonOk("""[{"id":0,"path":"egm-12b-biz-dpo-v2-lora.gguf","scale":0.45}]""")));
        handler.OnHealth = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        handler.OnSlots = _ => Task.FromResult(JsonOk("""[{"is_processing":true,"next_token":[{"n_decoded":48}]}]"""));
        handler.OnChat = async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            capturedBodies.Enqueue((req.Headers.Authorization?.Parameter ?? string.Empty, body));
            var turn = Interlocked.Increment(ref completionTurn);
            if (turn == 1)
            {
                return JsonOk("""{"choices":[{"finish_reason":"length","message":{"content":""}}]}""");
            }

            return JsonOk("""{"choices":[{"finish_reason":"stop","message":{"content":"<|thought|>\nplan<channel|>Title: Latency Sync\nSubtitle: Budget confirmed at 12ms.\n\n## Overview\nLatency budget confirmed at 12ms."}}]}""");
        };

        var options = CreateOptions(preferGpu: true, allowCpuFallback: false, enableReasoning: true);
        await using var manager = new EgMServerManager(
            options,
            handler,
            launcher,
            new FakeGpuProbe(vulkanAvailable: true),
            TimeProvider.System,
            () => 19_050);

        await using var provider = new EgMSummaryProvider(
            manager,
            options,
            handler,
            callTimeout: TimeSpan.FromSeconds(10),
            slotPollInterval: TimeSpan.FromMilliseconds(10));

        var result = await provider.SummarizeAsync(new EgMSummaryGenerationRequest(
            Transcript: "[00:00] Alice: Our latency budget is 12ms across gateway calls."));

        Assert.True(result.Succeeded);
        Assert.Equal(EgMRuntimeMode.GpuFit, result.RuntimeMode);
        Assert.Single(result.EffectiveVerifiedLoraAdapters);
        Assert.Equal("Latency Sync", result.SuggestedTitle);
        Assert.Equal("## Overview\nLatency budget confirmed at 12ms.", result.SummaryText);
        Assert.True(process.KillCalled);
        Assert.Null(manager.OwnedProcessId);

        var attempts = capturedBodies.ToArray();
        Assert.Equal(2, attempts.Length);
        using (var firstDoc = JsonDocument.Parse(attempts[0].Json))
        {
            Assert.Equal(3072, firstDoc.RootElement.GetProperty("max_tokens").GetInt32());
            Assert.Equal(0, firstDoc.RootElement.GetProperty("temperature").GetInt32());
            Assert.False(firstDoc.RootElement.GetProperty("stream").GetBoolean());
            Assert.True(firstDoc.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        }

        using (var retryDoc = JsonDocument.Parse(attempts[1].Json))
        {
            Assert.Equal(2304, retryDoc.RootElement.GetProperty("max_tokens").GetInt32());
            Assert.False(retryDoc.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        }
    }

    [Fact]
    public async Task ProviderSummarizeAsyncContextOverflowMapsToInputTooLargeAndRecoversViaChunkedMap()
    {
        var process = new FakeProcessHandle(701);
        var launcher = new FakeProcessLauncher(process);
        var mapMaxTokens = new ConcurrentBag<int>();
        var callIndex = 0;

        var handler = new StubHttpHandler(_ => Task.FromResult(JsonOk("""[{"id":0,"path":"egm-12b-biz-dpo-v2-lora.gguf","scale":0.45}]""")));
        handler.OnHealth = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        handler.OnChat = async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            var idx = Interlocked.Increment(ref callIndex);
            using var doc = JsonDocument.Parse(body);
            var userMsg = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
            var maxTok = doc.RootElement.GetProperty("max_tokens").GetInt32();

            if (idx == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"type":"exceed_context_size_error","message":"request exceeds context size"}}""", Encoding.UTF8, "application/json"),
                };
            }

            if (userMsg.Contains("Transcript part ", StringComparison.Ordinal))
            {
                mapMaxTokens.Add(maxTok);
                return JsonOk("""{"choices":[{"finish_reason":"stop","message":{"content":"- Chunk fact captured."}}]}""");
            }

            return JsonOk("""{"choices":[{"finish_reason":"stop","message":{"content":"Title: Chunked Summary\nSubtitle: Recovered from context limit.\n\n## Overview\nRecovered cleanly."}}]}""");
        };

        var turns = Enumerable.Range(1, 20)
            .Select(i => $"[00:{i:00}] Alice: Item {i} verifies chunk recovery across long calls.")
            .ToArray();
        var options = CreateOptions(preferGpu: false, allowCpuFallback: false);
        await using var manager = new EgMServerManager(
            options,
            handler,
            launcher,
            new FakeGpuProbe(vulkanAvailable: false),
            TimeProvider.System,
            () => 19_060);
        await using var provider = new EgMSummaryProvider(manager, options, handler, TimeSpan.FromSeconds(10));

        var result = await provider.SummarizeAsync(new EgMSummaryGenerationRequest(
            Transcript: string.Join('\n', turns)));

        Assert.True(result.Succeeded);
        Assert.True(result.InParts);
        Assert.Contains(1792, mapMaxTokens);
        Assert.True(process.KillCalled);
    }

    [Fact]
    public async Task ProviderCompletePromptAsyncAndCancellationCleanUpProcessPromptly()
    {
        var p1 = new FakeProcessHandle(801);
        var p2 = new FakeProcessHandle(802);
        var launcher = new FakeProcessLauncher(p1, p2);
        var handler = new StubHttpHandler(_ => Task.FromResult(JsonOk("""[{"id":0,"path":"egm-12b-biz-dpo-v2-lora.gguf","scale":0.45}]""")));
        handler.OnHealth = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

        var portSeed = 19_070;
        var cancelRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chatCall = 0;
        handler.OnChat = async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            Assert.False(doc.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());

            if (Interlocked.Increment(ref chatCall) == 1)
            {
                return JsonOk("""{"choices":[{"finish_reason":"stop","message":{"content":"<think>hidden</think>Visible completion"}}]}""");
            }

            cancelRequested.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return JsonOk("{}");
        };

        var options = CreateOptions(preferGpu: false, allowCpuFallback: false, enableReasoning: false);
        await using var manager = new EgMServerManager(
            options,
            handler,
            launcher,
            new FakeGpuProbe(vulkanAvailable: false),
            TimeProvider.System,
            () => Interlocked.Increment(ref portSeed));
        await using var provider = new EgMSummaryProvider(manager, options, handler, TimeSpan.FromSeconds(10));

        var direct = await provider.CompletePromptAsync("System rules", "Say hello");
        Assert.Equal(PromptCompletionStatus.Succeeded, direct.Status);
        Assert.Equal("Visible completion", direct.Content);
        Assert.True(p1.KillCalled);

        using var cts = new CancellationTokenSource();
        var summarizeTask = provider.SummarizeAsync(
            new EgMSummaryGenerationRequest(Transcript: "[00:00] Alice: Discussing release readiness."),
            cancellationToken: cts.Token);
        await cancelRequested.Task;
        cts.Cancel();

        var cancelled = await summarizeTask;
        Assert.False(cancelled.Succeeded);
        Assert.Equal(EgMSummaryFailureReason.Cancelled, cancelled.FailureReason);
        Assert.Equal(AppErrorCode.Cancelled, cancelled.Error?.Code);
        Assert.True(p2.KillCalled);
    }

    [Fact]
    public async Task DisposeAsyncDrainsInFlightLeaseWithoutThrowingOnBorrowGateRelease()
    {
        var portSeed = 54_700;
        var process = new FakeProcessHandle(555);
        var launcher = new FakeProcessLauncher(process);
        using var handler = new StubHttpHandler(_ => Task.FromResult(JsonOk("""[{"id":0,"path":"egm-12b-biz-dpo-v2-lora.gguf","scale":0.45}]""")))
        {
            OnHealth = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)),
        };

        var options = CreateOptions(preferGpu: false, allowCpuFallback: false, enableReasoning: false);
        await using var manager = new EgMServerManager(
            options,
            handler,
            launcher,
            new FakeGpuProbe(vulkanAvailable: false),
            TimeProvider.System,
            () => Interlocked.Increment(ref portSeed));

        var lease = await manager.BorrowAsync();
        Assert.NotNull(lease);

        var disposeTask = manager.DisposeAsync().AsTask();
        // Dispose kills process immediately but waits for the active lease to finish unwinding before disposing semaphores.
        await Task.Delay(30);
        Assert.True(process.KillCalled);
        Assert.False(disposeTask.IsCompleted);

        await lease!.DisposeAsync();
        await disposeTask;
    }

    private EgMServerOptions CreateOptions(
        string? loraPath = null,
        bool preferGpu = true,
        bool allowCpuFallback = true,
        bool enableReasoning = true,
        int? threads = null,
        int? batchThreads = null,
        TimeSpan? startupTimeout = null,
        TimeSpan? healthPollInterval = null) =>
        new(
            ServerExecutable: _serverExe,
            ModelEntryPath: _modelEntry,
            LoraPath: loraPath ?? _loraFile,
            PreferGpu: preferGpu,
            AllowCpuFallback: allowCpuFallback,
            Threads: threads,
            BatchThreads: batchThreads,
            EnableReasoning: enableReasoning,
            StartupTimeout: startupTimeout ?? TimeSpan.FromSeconds(5),
            HealthPollInterval: healthPollInterval ?? TimeSpan.FromMilliseconds(10));

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static int IndexOfArg(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static void AssertArgPair(IReadOnlyList<string> args, string flag, string expectedValue)
    {
        var idx = IndexOfArg(args, flag);
        Assert.True(idx >= 0 && idx + 1 < args.Count, $"Expected flag '{flag}' in arguments: [{string.Join(", ", args)}]");
        Assert.Equal(expectedValue, args[idx + 1]);
    }

    private sealed class FakeGpuProbe(bool vulkanAvailable) : IEgMGpuProbe
    {
        public bool IsVulkanAvailable(string serverExecutablePath) => vulkanAvailable;
    }

    private sealed class FakeProcessLauncher(params FakeProcessHandle[] handles) : IEgMProcessLauncher
    {
        private readonly Queue<FakeProcessHandle> _handles = new(handles);
        private int _nextPid = 1_000;

        public List<EgMProcessLaunchSpec> LaunchSpecs { get; } = [];

        public IEgMProcessHandle Start(EgMProcessLaunchSpec spec)
        {
            LaunchSpecs.Add(spec);
            return _handles.Count > 0
                ? _handles.Dequeue()
                : new FakeProcessHandle(Interlocked.Increment(ref _nextPid));
        }
    }

    private sealed class FakeProcessHandle(int processId) : IEgMProcessHandle
    {
        private readonly TaskCompletionSource _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _exited;
        private int _exitCode;

        public int ProcessId => processId;

        public bool HasExited => _exited;

        public int ExitCode => _exitCode;

        public bool KillCalled { get; private set; }

        public void MarkExited(int code)
        {
            _exitCode = code;
            _exited = true;
            _exitTcs.TrySetResult();
        }

        public void Kill(bool entireProcessTree)
        {
            KillCalled = true;
            MarkExited(-1);
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
            _exitTcs.Task.WaitAsync(cancellationToken);

        public void Dispose()
        {
        }
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>>? _onLora;

        public StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>>? onLora = null)
        {
            _onLora = onLora;
        }

        public Func<HttpRequestMessage, Task<HttpResponseMessage>>? OnHealth { get; set; }

        public Func<HttpRequestMessage, Task<HttpResponseMessage>>? OnSlots { get; set; }

        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? OnChat { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path == "/health" && OnHealth is not null)
            {
                return OnHealth(request);
            }

            if (path == "/lora-adapters" && _onLora is not null)
            {
                return _onLora(request);
            }

            if (path == "/slots" && OnSlots is not null)
            {
                return OnSlots(request);
            }

            if (path == "/v1/chat/completions" && OnChat is not null)
            {
                return OnChat(request, cancellationToken);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
