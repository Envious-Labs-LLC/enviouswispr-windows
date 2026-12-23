using EnviousWispr.App.Composition;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Presentation;
using EnviousWispr.LLM;

namespace EnviousWispr.Architecture.Tests;

public sealed class PolishStartTests
{
    // #495: the engine was rebuilt while holding the session, and the warm-up it asked for saw that hold.
    [Fact]
    public void AWarmUpAskedForWhileBusyRunsOnceWhenIdle()
    {
        var busy = true;
        var started = 0;
        var deferred = 0;
        var warmup = new PolishWarmup(() => busy, () => started++, () => deferred++);

        warmup.Request();
        warmup.OnIdle();
        Assert.Equal((0, 1, true), (started, deferred, warmup.IsPending));

        busy = false;
        warmup.OnIdle();
        warmup.OnIdle();
        Assert.Equal((1, false), (started, warmup.IsPending));
    }

    [Fact]
    public void AWarmUpThatCouldNotRunAfterStartingRunsAtTheNextIdle()
    {
        var started = 0;
        var warmup = new PolishWarmup(() => false, () => started++, () => { });

        warmup.Request();
        warmup.Requeue();
        warmup.OnIdle();

        Assert.Equal(2, started);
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

    [Theory]
    [InlineData(true, TextDeliveryRoute.ClipboardPaste, "Pasted without AI polish.")]
    [InlineData(true, TextDeliveryRoute.UiAutomationValue, "Pasted without AI polish.")]
    [InlineData(true, TextDeliveryRoute.ClipboardOnly, "Copied to your clipboard")]
    [InlineData(false, TextDeliveryRoute.ClipboardPaste, "Pasted safely")]
    public void APastedTakeThatLostItsPolishSaysSo(bool polishFailed, TextDeliveryRoute route, string expected)
    {
        var report = DeliveryReport.For(new DeliveryResult(DictationSessionId.Create(), Delivered: true, ClipboardFallback: false, route), polishFailed: polishFailed);

        Assert.Equal(expected, report.Status().Text);
    }
}
