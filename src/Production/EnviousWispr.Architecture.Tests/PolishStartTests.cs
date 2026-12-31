using EnviousWispr.App.Composition;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Presentation;
using EnviousWispr.LLM;

namespace EnviousWispr.Architecture.Tests;

public sealed class PolishStartTests
{
    // #495: the engine was rebuilt while holding the session, and the warm-up it asked for saw that hold.
    [Fact]
    public void AWarmUpAskedForWhileBlockedRunsOnceWhenNothingIsInTheWay()
    {
        var blocked = true;
        var runs = 0;
        var deferred = 0;
        var warmup = new PolishWarmup(() => blocked, () => Task.FromResult(++runs > 0), () => deferred++);

        warmup.Request();
        warmup.OnIdle();
        Assert.Equal((0, 1, true), (runs, deferred, warmup.IsPending));

        blocked = false;
        warmup.OnIdle();
        warmup.OnIdle();
        Assert.Equal((1, false), (runs, warmup.IsPending));
    }

    [Fact]
    public void AnInterruptedWarmUpRunsAgainAtTheNextIdleAndNotBefore()
    {
        var runs = 0;
        var current = new TaskCompletionSource<bool>();
        var warmup = new PolishWarmup(
            () => false,
            () =>
            {
                runs++;
                current = new TaskCompletionSource<bool>();
                return current.Task;
            },
            () => { });

        warmup.Request();
        current.SetResult(false);
        Assert.Equal((1, true), (runs, warmup.IsPending));

        warmup.OnIdle();
        Assert.Equal((2, false), (runs, warmup.IsPending));

        // The take that interrupted it can end before the interruption is reported.
        warmup.OnIdle();
        current.SetResult(false);
        Assert.Equal(3, runs);
        current.SetResult(true);
        warmup.OnIdle();
        Assert.Equal((3, false), (runs, warmup.IsPending));
    }

    // #495: the server was given `active.gguf` in the data folder; a delivered model is not there.
    [Fact]
    public async Task AModelInstalledAfterTheFirstLookupIsFoundByTheNextOne()
    {
        var installed = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var guessed = installed + ".guess";
        var lookups = 0;
        var resolution = new ModelFileResolution(
            _ =>
            {
                lookups++;
                return Task.FromResult(File.Exists(installed) ? installed : guessed);
            },
            CancellationToken.None);
        try
        {
            Assert.Equal(guessed, await resolution.GetAsync(CancellationToken.None));
            Assert.Null(await resolution.PeekAsync(CancellationToken.None));

            await File.WriteAllTextAsync(installed, "model");
            Assert.Equal(installed, await resolution.GetAsync(CancellationToken.None));
            await resolution.GetAsync(CancellationToken.None);

            Assert.Equal(2, lookups);
            Assert.Equal(installed, await resolution.PeekAsync(CancellationToken.None));
        }
        finally
        {
            File.Delete(installed);
        }
    }

    [Fact]
    public async Task ACancelledWaitLeavesTheLookupRunningForTheNextCaller()
    {
        var found = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookups = 0;
        var resolution = new ModelFileResolution(
            _ =>
            {
                Interlocked.Increment(ref lookups);
                return found.Task;
            },
            CancellationToken.None);
        using var press = new CancellationTokenSource();

        var warmup = resolution.GetAsync(press.Token);
        await press.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => warmup);
        var take = resolution.GetAsync(CancellationToken.None);
        found.SetResult("model.gguf");

        Assert.Equal("model.gguf", await take.WaitAsync(TimeSpan.FromSeconds(30))); // deadline-fallback: fail, never hang
        Assert.Equal(1, lookups);
    }

    [Fact]
    public async Task TheServerWaitsForTheLookupAndAMissingModelCostsNoAttempt()
    {
        var server = Path.GetTempFileName();
        var lookups = 0;
        try
        {
            await using var manager = new EgOneServerManager(new EgOneServerOptions(
                server,
                "not-there.gguf",
                ResolveModelFile: _ =>
                {
                    lookups++;
                    return Task.FromResult("also-not-there.gguf");
                }));

            for (var attempt = 0; attempt < 3; attempt++)
            {
                Assert.Null(await manager.EnsureReadyAsync(CancellationToken.None));
                Assert.Equal(EgOneStartFailure.ModelMissing, manager.LastStartFailure);
            }

            Assert.Equal(3, lookups);
        }
        finally
        {
            File.Delete(server);
        }
    }

    [Fact]
    public async Task ATerminateDuringTheLookupStartsNoServer()
    {
        var server = Path.GetTempFileName();
        var model = Path.GetTempFileName();
        var found = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var manager = new EgOneServerManager(new EgOneServerOptions(
                server,
                model,
                ResolveModelFile: _ => found.Task));

            var start = manager.EnsureReadyAsync(CancellationToken.None);
            manager.TerminateImmediately();
            found.SetResult(model);

            // The server path is an empty file: had a process been started, the failure would name it.
            Assert.Null(await start.WaitAsync(TimeSpan.FromSeconds(30))); // deadline-fallback: fail, never hang
            Assert.Equal(EgOneStartFailure.None, manager.LastStartFailure);
            Assert.Null(manager.OwnedProcessId);
        }
        finally
        {
            File.Delete(server);
            File.Delete(model);
        }
    }

    /// <summary>The same, one step earlier: the load is already through its gate and has not counted yet.</summary>
    [Fact]
    public async Task ATerminateBetweenTheGateAndTheLookupStartsNoServer()
    {
        var server = Path.GetTempFileName();
        var model = Path.GetTempFileName();
        var time = new HeldClock();
        try
        {
            await using var manager = new EgOneServerManager(
                new EgOneServerOptions(server, model, ResolveModelFile: _ => Task.FromResult(model)),
                healthHandler: null,
                time);

            // Two failed starts, then long enough ago to be forgotten: the next load reads the clock between
            // its gate and its own count, which is where the terminate lands.
            Assert.Null(await manager.EnsureReadyAsync(CancellationToken.None));
            Assert.Null(await manager.EnsureReadyAsync(CancellationToken.None));
            time.Advance(TimeSpan.FromMinutes(6));
            time.OnNextRead = manager.TerminateImmediately;

            Assert.Null(await manager.EnsureReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30))); // deadline-fallback: fail, never hang

            Assert.Null(time.OnNextRead);
            Assert.Equal(EgOneStartFailure.None, manager.LastStartFailure);
            Assert.Null(manager.OwnedProcessId);
        }
        finally
        {
            File.Delete(server);
            File.Delete(model);
        }
    }

    private sealed class HeldClock : TimeProvider
    {
        private long _now;

        public Action? OnNextRead { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan by) => _now += by.Ticks;

        public override long GetTimestamp()
        {
            var hook = OnNextRead;
            OnNextRead = null;
            hook?.Invoke();
            return _now;
        }
    }

    [Theory]
    [InlineData(true, TextDeliveryRoute.ClipboardPaste, "Pasted without AI polish.")]
    [InlineData(true, TextDeliveryRoute.UiAutomationValue, "Pasted without AI polish.")]
    [InlineData(true, TextDeliveryRoute.ClipboardOnly, "Copied to your clipboard")]
    [InlineData(false, TextDeliveryRoute.ClipboardPaste, "Pasted safely")]
    public void APastedTakeThatLostItsPolishSaysSo(bool polishFailed, TextDeliveryRoute route, string expected)
    {
        var report = DeliveryReport.For(new DeliveryResult(DictationSessionId.Create(), Delivered: true, ClipboardFallback: false, route), shortfall: polishFailed ? new PolishShortfall(PolishShortfall.Unpolished) : null);

        Assert.Equal(expected, report.Status().Text);
    }
}
