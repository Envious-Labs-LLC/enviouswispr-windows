using EnviousWispr.App.Composition;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The shell's exit, seen from the session: the coordinator's shutdown protocol (plan-2 step 8)
/// against the production session - RuntimeComposition and SessionComposition over the real
/// coordinator, executor, controller, runner and persistence, fakes only at the leaves.
/// </summary>
/// <remarks>
/// PRODUCTION WIRING, NOT A SUBSTITUTE (plan-2 step 10). These proofs once ran against a hand-built
/// shell adapter and a hand-built background owner, which proved that the adapter did what the test
/// said it did. They run against <see cref="ComposedSessionWorld"/> now, so what is proved is what
/// the app's own composition does under a shutdown: which delivery is never issued, which words are
/// kept, when the microphone is closed, and what is left alone beside a command still running.
/// </remarks>
public sealed class SessionShutdownTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task OrdinaryAppRouteDrainsTheIssuedPrefixAndTranscribesOnlyItsTail()
    {
        var clock = new OwnershipClock();
        var world = ComposedSessionWorld.Create("words", clock);
        world.Capture.Take = FakeAudioCapture.Script((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Capture.ReturnTake = true;
        world.Engine.HoldIgnoringCancel = true;
        world.Engine.Words.Enqueue("prefix");
        world.Engine.Words.Enqueue("tail");
        await world.PressAsync();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await world.Engine.Entered.Task.WaitAsync(Patience);
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await clock.WhenRegistered(TimeSpan.FromMinutes(3)).WaitAsync(Patience);
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.False(release.IsCompleted);
        Assert.False(world.Engine.Tokens[0].IsCancellationRequested);
        world.Engine.AllowExit.SetResult();
        Assert.Equal(SessionCommandDisposition.Applied, (await release.WaitAsync(Patience)).Disposition);
        Assert.Equal(2, world.Engine.Calls);
        Assert.Equal(world.Capture.Take.Length - world.Engine.Requests[0].Samples.Length, world.Engine.Requests[1].Samples.Length);
        Assert.Contains("prefix tail", Assert.Single(world.Delivery.Requests).Text.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(EnviousWispr.Core.Diagnostics.AppEventCode.StreamingHeadStartUsed, world.Log.Events);
        Assert.False(world.Coordinator.IsProcessing);
        Assert.True((await world.Coordinator.ShutdownAsync(Patience)).Clean);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    public async Task RetainedRealAppWorkKeepsOriginalSlotUntilLateCompletion(bool close, bool fault, bool cancelProcessing)
    {
        var clock = new OwnershipClock();
        var world = ComposedSessionWorld.Create("words", clock);
        world.Capture.Take = FakeAudioCapture.Script((false, 200), (true, 3000), (false, 1200), (true, 500));
        world.Capture.ReturnTake = true;
        world.Engine.HoldIgnoringCancel = true;
        await world.PressAsync();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await world.Engine.Entered.Task.WaitAsync(Patience);
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await EnterProcessingCleanup(world, clock, cancelProcessing);
        Assert.Equal(SessionCommandDisposition.Failed, (await release.WaitAsync(Patience)).Disposition);
        AssertRetained(world);
        Assert.False(world.CancelArmed[^1], "Escape cancel must be disarmed once retained cleanup begins");
        Assert.Contains(world.View.Statuses, status =>
            status.Text == "Waiting for dictation work to finish before recovery");
        Assert.DoesNotContain(world.View.Statuses, status =>
            status.Text == "Windows interrupted the active dictation; recovery is still pending");
        Assert.Equal(SessionCommandDisposition.Busy, (await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed)).Disposition);
        Assert.Equal(1, world.Capture.StartCount);
        Assert.Empty(world.Delivery.Requests);
        Assert.Equal(1, world.Engine.Calls);
        Assert.False(world.Capture.Disposed);
        if (close)
        {
            world.Coordinator.Close();
        }

        if (fault)
        {
            world.Engine.BeforeReturning = () => throw new InvalidOperationException("late worker failure");
        }

        world.Engine.AllowExit.SetResult();
        await world.Coordinator.RetainedSlotCompletion!.WaitAsync(Patience);
        Assert.Null(world.Controller.CurrentSession);
        Assert.False(world.Coordinator.IsProcessing);
        Assert.Equal(0, world.Coordinator.PendingCount);
        Assert.Empty(world.Delivery.Requests);
        if (close)
        {
            Assert.Equal(SessionCommandDisposition.Stopping, (await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed)).Disposition);
        }
        else
        {
            using var hold = world.Coordinator.TryHold(SessionHolder.FileTranscription).Hold;
            Assert.NotNull(hold);
        }

        Assert.True((await world.Coordinator.ShutdownAsync(Patience)).Clean);
    }

    [Fact]
    public async Task HeldRequestCallbackRemainsOwnedAfterItsLoopEnds()
    {
        var clock = new OwnershipClock();
        var world = ComposedSessionWorld.Create("words", clock);
        world.Capture.Take = FakeAudioCapture.Script((true, 3000), (false, 1200), (true, 500));
        world.Engine.HoldIgnoringCancel = true;
        world.Engine.HoldRequestCallback = true;
        await world.PressAsync();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await world.Engine.Entered.Task.WaitAsync(Patience);
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        Exception? primary = null;
        try
        {
            await EnterProcessingCleanup(world, clock, cancelProcessing: false);
            await world.Engine.CallbackEntered.Task.WaitAsync(Patience);
            Assert.Equal(SessionCommandDisposition.Failed, (await release.WaitAsync(Patience)).Disposition);
            world.Engine.AllowExit.SetResult();
            await world.Runtime.Streaming.Loop!.WaitAsync(Patience);
            AssertRetained(world);
            Assert.False(world.Capture.Disposed);
            _ = world.Engine.Tokens[0].WaitHandle;
            world.Engine.ReleaseCallback.SetResult();
            await world.Coordinator.RetainedSlotCompletion!.WaitAsync(Patience);
            Assert.Null(world.Controller.CurrentSession);
            Assert.True((await world.Coordinator.ShutdownAsync(Patience)).Clean);
        }
        catch (Exception error)
        {
            primary = error;
            throw;
        }
        finally
        {
            world.Engine.ReleaseCallback.TrySetResult();
            world.Engine.AllowExit.TrySetResult();
            await CleanupPreservingPrimary(primary, async () =>
            {
                world.Coordinator.CancelProcessing();
                await release.WaitAsync(Patience);
                if (world.Coordinator.RetainedSlotCompletion is { } retained)
                {
                    await retained.WaitAsync(Patience);
                }

                await world.Coordinator.ShutdownAsync(Patience).WaitAsync(Patience);
            });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealTimerCancellationCallbacksCannotBypassSharedBudget(bool watchdog)
    {
        var clock = new OwnershipClock();
        var world = ComposedSessionWorld.Create("words", clock);
        if (!watchdog)
        {
            world.Dictation = world.Dictation with
            {
                RecordingMode = EnviousWispr.Core.Settings.DictationRecordingMode.Toggle,
                AutoStopEnabled = true,
            };
        }

        await world.PressAsync();
        clock.HoldDisposeFor = watchdog ? InitialWatchdogDelay() : TimeSpan.FromMilliseconds(250);
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        Exception? primary = null;
        try
        {
            await clock.DisposeEntered.Task.WaitAsync(Patience);
            Assert.Equal(SessionCommandDisposition.Failed, (await AdvanceUntilEndedAsync(clock, release)).Disposition);
            AssertRetained(world);
            Assert.Equal(0, world.Engine.Calls);
            Assert.False(world.Capture.Disposed);
            if (watchdog)
            {
                Assert.True(world.Capture.IsCapturing);
            }

            clock.ReleaseDispose.SetResult();
            await world.Coordinator.RetainedSlotCompletion!.WaitAsync(Patience);
            Assert.Null(world.Controller.CurrentSession);
            Assert.True((await world.Coordinator.ShutdownAsync(Patience)).Clean);
        }
        catch (Exception error)
        {
            primary = error;
            throw;
        }
        finally
        {
            clock.ReleaseDispose.TrySetResult();
            await CleanupPreservingPrimary(primary, async () =>
            {
                world.Coordinator.CancelProcessing();
                await release.WaitAsync(Patience);
                if (world.Coordinator.RetainedSlotCompletion is { } retained)
                {
                    await retained.WaitAsync(Patience);
                }

                await world.Coordinator.ShutdownAsync(Patience).WaitAsync(Patience);
            });
        }
    }

    [Fact]
    public async Task ShutdownDuringRetainedWorkIsUncleanAndCannotDisposeDependencies()
    {
        var clock = new OwnershipClock();
        var world = ComposedSessionWorld.Create("words", clock);
        world.Capture.Take = FakeAudioCapture.Script((true, 3000), (false, 1200), (true, 500));
        world.Engine.HoldIgnoringCancel = true;
        await world.PressAsync();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await world.Engine.Entered.Task.WaitAsync(Patience);
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await EnterProcessingCleanup(world, clock, cancelProcessing: false);
        await release.WaitAsync(Patience);
        var shutdown = await world.Coordinator.ShutdownAsync(TimeSpan.Zero);
        Assert.False(shutdown.Clean);
        Assert.True(shutdown.CommandOutstanding);
        Assert.Null(shutdown.Teardown);
        await world.Coordinator.DisposeAsync();
        Assert.False(world.Capture.Disposed);
        Assert.Equal(0, world.TearDowns);
        world.Engine.AllowExit.SetResult();
        await world.Coordinator.RetainedSlotCompletion!.WaitAsync(Patience);
        Assert.Equal(SessionCommandDisposition.Stopping, (await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed)).Disposition);
    }

    [Fact]
    public async Task FailedSerializedAbortKeepsUnsafeSlotAndRefusesDisposal()
    {
        var clock = new OwnershipClock();
        var world = ComposedSessionWorld.Create("words", clock);
        world.Capture.Take = FakeAudioCapture.Script((true, 3000), (false, 1200), (true, 500));
        world.Engine.HoldIgnoringCancel = true;
        await world.PressAsync();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await world.Engine.Entered.Task.WaitAsync(Patience);
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await EnterProcessingCleanup(world, clock, cancelProcessing: false);
        await release.WaitAsync(Patience);
        var aborts = 0;
        world.Controller.SessionChanged += (_, session) =>
        {
            if (session.State == DictationSessionState.Failed)
            {
                Interlocked.Increment(ref aborts);
                throw new InvalidOperationException("abort observer failed");
            }
        };
        var interruption = world.Coordinator.InterruptAsync(SystemLifecycleTransition.SessionLocked);
        Assert.False(interruption.IsCompleted);
        var stop = world.Coordinator.StopAsync(Patience);
        world.Engine.AllowExit.SetResult();
        Assert.False(await stop.WaitAsync(Patience));
        Assert.Equal(SessionCommandDisposition.Stopping, (await interruption.WaitAsync(Patience)).Disposition);
        Assert.Equal(1, aborts);
        Assert.True(world.Coordinator.IsProcessing);
        Assert.Equal(1, world.Coordinator.PendingCount);
        Assert.False(world.Coordinator.IsIdle);
        Assert.False(world.Coordinator.RetainedSlotCompletion!.IsCompleted);
        Assert.NotNull(world.Controller.CurrentSession);
        var report = await world.Coordinator.ShutdownAsync(TimeSpan.Zero);
        Assert.False(report.Clean);
        Assert.True(report.CommandOutstanding);
        Assert.Null(report.Teardown);
        await world.Coordinator.DisposeAsync();
        Assert.False(world.Capture.Disposed);
        Assert.Equal(0, world.TearDowns);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 3)]
    public async Task PreviewAbortUsesPostDrainCleanupPhaseAndRetainsWholeInvocation(bool synchronous, int spentSeconds)
    {
        var clock = new OwnershipClock();
        var world = ComposedSessionWorld.Create("words", clock);
        world.LivePreviewEnabled = true;
        world.PreviewEngine.RefuseStop = true;
        world.PreviewEngine.HoldAbort = !synchronous;
        world.PreviewEngine.HoldAbortSynchronously = synchronous;
        await world.PressAsync();
        if (spentSeconds > 0)
        {
            clock.HoldDisposeFor = InitialWatchdogDelay();
        }

        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        Exception? primary = null;
        try
        {
            if (spentSeconds > 0)
            {
                await clock.DisposeEntered.Task.WaitAsync(Patience);
                clock.Advance(TimeSpan.FromSeconds(spentSeconds));
                clock.ReleaseDispose.SetResult();
            }

            await world.PreviewEngine.AbortEntered.Task.WaitAsync(Patience);
            // Watchdog cleanup finished before ordinary processing began. Its elapsed time
            // cannot consume or refresh the distinct post-drain cleanup phase.
            Assert.Equal(SessionCommandDisposition.Failed, (await AdvanceUntilEndedAsync(clock, release)).Disposition);
            AssertRetained(world);
            Assert.Equal(1, world.PreviewEngine.Aborts);
            Assert.Equal(0, world.Engine.Calls);
            Assert.False(world.Capture.Disposed);
            world.PreviewEngine.ReleaseAbort.SetResult();
            await world.Coordinator.RetainedSlotCompletion!.WaitAsync(Patience);
            Assert.Equal(1, world.PreviewEngine.Aborts);
            Assert.Null(world.Controller.CurrentSession);
            Assert.False(world.Coordinator.IsProcessing);
            Assert.True((await world.Coordinator.ShutdownAsync(Patience)).Clean);
        }
        catch (Exception error)
        {
            primary = error;
            throw;
        }
        finally
        {
            clock.ReleaseDispose.TrySetResult();
            world.PreviewEngine.ReleaseAbort.TrySetResult();
            await CleanupPreservingPrimary(primary, async () =>
            {
                world.Coordinator.CancelProcessing();
                await release.WaitAsync(Patience);
                if (world.Coordinator.RetainedSlotCompletion is { } retained)
                {
                    await retained.WaitAsync(Patience);
                }

                await world.Coordinator.ShutdownAsync(Patience).WaitAsync(Patience);
            });
        }
    }

    private static async Task CleanupPreservingPrimary(Exception? primary, Func<Task> cleanup)
    {
        try
        {
            await cleanup();
        }
        catch (Exception error) when (primary is not null)
        {
            Console.Error.WriteLine("TestCleanupFailedAfterPrimary:" + error.GetType().FullName);
            primary.Data["CleanupFailure"] = error;
        }
    }

    /// <summary>Moves time past each five second cleanup limit once it is armed, until the release ends.</summary>
    /// <remarks>
    /// AFTER IT IS ARMED, NEVER BEFORE (#701): a limit armed behind a moved clock is due five seconds later on a clock
    /// that never moves again. A release arms several, so no one count names the last.
    /// </remarks>
    private static async Task<SessionCommandResult> AdvanceUntilEndedAsync(OwnershipClock clock, Task<SessionCommandResult> release)
    {
        for (var armed = 1; !release.IsCompleted; armed++)
        {
            await Task.WhenAny(release, clock.WhenRegistered(TimeSpan.FromSeconds(5), armed)).WaitAsync(Patience);
            if (!release.IsCompleted)
            {
                clock.Advance(TimeSpan.FromSeconds(6));
            }
        }

        return await release;
    }

    private static async Task EnterProcessingCleanup(ComposedSessionWorld world, OwnershipClock clock, bool cancelProcessing)
    {
        await clock.WhenRegistered(TimeSpan.FromMinutes(3)).WaitAsync(Patience);
        var allowance = TimeSpan.FromSeconds(5);
        var before = clock.Registrations(allowance);
        if (cancelProcessing)
        {
            world.Coordinator.CancelProcessing();
        }
        else
        {
            await Task.Run(() => clock.Advance(TimeSpan.FromMinutes(3))).WaitAsync(Patience);
        }

        await world.Engine.RequestCancellationObserved.Task.WaitAsync(Patience);
        await clock.WhenRegistered(allowance, before + 1).WaitAsync(Patience);
        await Task.Run(() => clock.Advance(TimeSpan.FromSeconds(6))).WaitAsync(Patience);
    }

    private static void AssertRetained(ComposedSessionWorld world)
    {
        Assert.NotNull(world.Controller.CurrentSession);
        Assert.True(world.Coordinator.IsProcessing);
        Assert.True(world.Coordinator.PendingCount > 0);
        foreach (var holder in Enum.GetValues<SessionHolder>())
        {
            Assert.Equal(SessionHoldRefusal.Dictation, world.Coordinator.TryHold(holder).Refusal);
        }

        // These are the actual off-hold guards at Quick Add/download/retry entry points.
        Assert.True(world.Controller.CurrentSession is not null);
        Assert.True(world.Controller.CurrentSession is not null || world.Coordinator.IsProcessing);
        Assert.Equal(
            SelectionAcquisition.Refuse,
            SelectionAcquisitionPolicy.Decide(
                true,
                null,
                world.Controller.CurrentSession is not null,
                world.Coordinator.IsProcessing));
    }

    [Fact]
    public async Task QuittingDuringATranscriptionWaitsForItKeepsTheWordsAndThenClosesTheMicrophone()
    {
        // THE APP IS LEAVING, AND A DELIVERY NOT YET ISSUED IS NOT ISSUED. The transcription is
        // waited for - nothing is torn down under it - and its words go to the recovery copy rather
        // than into whatever is in front of an app that is shutting down; the teardown runs under
        // the session once the command is over.
        var world = ComposedSessionWorld.Create("hello world");
        await world.PressAsync();
        world.Engine.Hold = true;
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.Engine.Entered.Task.WaitAsync(Patience);

        var shutdown = world.Coordinator.ShutdownAsync(Patience);
        Assert.False(shutdown.IsCompleted);
        Assert.False(world.Capture.Disposed);
        Assert.Equal(0, world.Delivery.Deliveries);

        world.Engine.Release();
        Assert.Equal(SessionCommandDisposition.Applied, (await release.WaitAsync(Patience)).Disposition);
        var report = await shutdown.WaitAsync(Patience);

        Assert.True(report.Clean);
        Assert.Equal(0, world.Delivery.Deliveries);
        Assert.Equal(1, world.Engine.Calls);
        Assert.Equal(["hello world"], world.RecoveryStore.Saved);
        Assert.True(world.Persistence.HasPendingRecovery, "the words wait on Home for the next launch");
        Assert.True(world.Capture.Disposed, "the teardown disposed the session controller, which disposed the capture");
        Assert.Equal(1, world.TearDowns);

        // Nothing after the teardown: a late timeout and a late lock are refused, and neither the
        // engine nor the delivery route is asked anything again.
        Assert.Equal(SessionCommandDisposition.Stopping, (await world.Coordinator.TimeOutAsync(world.SessionId)).Disposition);
        Assert.Equal(SessionCommandDisposition.Stopping, (await world.Coordinator.InterruptAsync(SystemLifecycleTransition.SessionLocked)).Disposition);
        Assert.Equal(0, world.Delivery.Deliveries);
        Assert.Equal(1, world.Engine.Calls);
    }

    [Fact]
    public async Task QuittingWhileTheMicrophoneIsOpeningRefusesTheQueuedReleaseAndClosesTheMicrophoneWithoutDelivering()
    {
        var world = ComposedSessionWorld.Create("hello world");
        world.Capture.HoldStart = true;
        var press = world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed);
        await world.Capture.StartEntered.Task.WaitAsync(Patience);
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);

        var shutdown = world.Coordinator.ShutdownAsync(Patience);
        Assert.False(shutdown.IsCompleted);

        world.Capture.AllowStartExit.SetResult();
        Assert.Equal(SessionCommandDisposition.Applied, (await press.WaitAsync(Patience)).Disposition);
        Assert.Equal(SessionCommandDisposition.Stopping, (await release.WaitAsync(Patience)).Disposition);
        Assert.True((await shutdown.WaitAsync(Patience)).Clean);

        Assert.Equal(0, world.Delivery.Deliveries);
        Assert.Equal(0, world.Engine.Calls);
        Assert.True(world.Capture.Cancelled.Task.IsCompleted, "the recording that was open when the teardown came was cancelled, not delivered");
        Assert.True(world.Capture.Disposed);
        Assert.Equal(1, world.TearDowns);
    }

    [Fact]
    public async Task ATranscriptionThatFinishesInsideTheBudgetIsHeldForRecoveryAndTornDownUnderTheSession()
    {
        // ONE BUDGET. A transcription that finishes inside it ends with its words kept - delivery is
        // closed from the moment the shutdown began - and the teardown runs under the session once
        // it is over; the shutdown is clean. Crossed on the manual clock: the budget's timer is
        // registered, the engine let go before it is advanced.
        var clock = new OwnershipClock();
        var world = ComposedSessionWorld.Create("hello world", clock);
        await world.PressAsync();
        world.Engine.Hold = true;
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.Engine.Entered.Task.WaitAsync(Patience);

        var budget = TimeSpan.FromSeconds(10);
        var shutdown = world.Coordinator.ShutdownAsync(budget);
        // Wait for this shutdown's timer, independently of other owners' earlier timers.
        await clock.WhenRegistered(budget).WaitAsync(Patience);
        Assert.False(shutdown.IsCompleted);
        Assert.Equal(0, world.TearDowns);
        world.Engine.Release();

        Assert.Equal(SessionCommandDisposition.Applied, (await release.WaitAsync(Patience)).Disposition);
        var report = await shutdown.WaitAsync(Patience);
        Assert.True(report.Clean, "the transcription finished inside the budget");
        Assert.Equal(0, world.Delivery.Deliveries);
        Assert.True(world.Persistence.HasPendingRecovery);
        Assert.True(world.Capture.Disposed);
        Assert.Equal(1, world.TearDowns);
    }

    [Fact]
    public async Task ATimeoutStillRunningWhenTheBudgetEndsIsReportedOutstandingAndNothingIsTornDown()
    {
        // THE WATCHDOG'S TIMEOUT IS STOPPING THE LOOPS when the budget runs out - the preview's
        // worker has not answered its stop. Nothing is torn down beside it: the microphone it is
        // closing is its to close, the shutdown says the command is outstanding, and when the worker
        // answers the timeout finishes on its own terms.
        var world = ComposedSessionWorld.Create("hello world");
        world.LivePreviewEnabled = true;
        world.PreviewEngine.HoldStop = true;
        await world.PressAsync();
        var timeout = world.Coordinator.TimeOutAsync(world.SessionId);
        await world.PreviewEngine.StopEntered.Task.WaitAsync(Patience);

        var report = await world.Coordinator.ShutdownAsync(TimeSpan.FromMilliseconds(100)).WaitAsync(Patience);

        Assert.Equal(ShutdownOutcome.Unclean, report.Outcome);
        Assert.True(report.CommandOutstanding);
        Assert.Null(report.Teardown);
        Assert.Equal(0, world.TearDowns);
        Assert.False(world.Capture.Disposed);

        world.PreviewEngine.AllowStopExit.SetResult();
        Assert.Equal(SessionCommandDisposition.Applied, (await timeout.WaitAsync(Patience)).Disposition);
        Assert.True(world.Capture.Stopped.Task.IsCompleted, "the timeout closed the microphone gracefully");
        Assert.Equal(0, world.Delivery.Deliveries);
        Assert.Equal(1, world.Engine.Calls);
        Assert.True(world.Persistence.HasPendingRecovery);
        Assert.Equal(0, world.TearDowns);
    }

    private static TimeSpan InitialWatchdogDelay()
    {
        var duration = RecordingLimits.WatchdogDuration();
        var lead = RecordingLimits.WarningLead();
        return lead > TimeSpan.Zero && duration > lead ? duration - lead : duration;
    }

    [Fact]
    public async Task ATranscriptionThatOutlivesTheBudgetIsReportedOutstandingAndNotTornDownBeside()
    {
        // NEVER BESIDE A RESOURCE USER. A transcription that will not finish inside the budget is left
        // what it holds: the shutdown says the command is outstanding and runs no teardown. When the
        // engine answers at last the command ends on its own terms - its words kept, nothing
        // delivered into an app that is leaving - and nothing was disposed under it.
        var world = ComposedSessionWorld.Create("hello world");
        await world.PressAsync();
        world.Engine.Hold = true;
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.Engine.Entered.Task.WaitAsync(Patience);

        var report = await world.Coordinator.ShutdownAsync(TimeSpan.FromMilliseconds(100)).WaitAsync(Patience);

        Assert.Equal(ShutdownOutcome.Unclean, report.Outcome);
        Assert.True(report.CommandOutstanding);
        Assert.False(report.ExpiriesOutstanding);
        Assert.Equal(0, report.HoldsOutstanding);
        Assert.Null(report.Teardown);
        Assert.Equal(0, world.TearDowns);
        Assert.False(world.Capture.Disposed);
        Assert.Equal(0, world.Delivery.Deliveries);

        world.Engine.Release();
        var result = await release.WaitAsync(Patience);
        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Equal(0, world.Delivery.Deliveries);
        Assert.True(world.Persistence.HasPendingRecovery);
        Assert.Equal(1, world.Engine.Calls);
        Assert.Equal(0, world.TearDowns);
    }

    [Fact]
    public async Task ADeliveryNotYetAdmittedWhenTheShutdownClosesIsNeverIssued()
    {
        // THE CLOSURE AND THE ADMISSION ARE ONE DECISION. The finalisation has read delivery as open
        // and moved the session to Delivering; it is held there, on the transition's own notification,
        // when the shutdown closes delivery. Resumed, it finds delivery closed at the admission that
        // counts - the one taken under the closure's lock, with the issue following at once - so
        // nothing is issued: the words go to the recovery copy and the teardown runs after. A check
        // made only before the transition would have let this delivery through.
        var world = ComposedSessionWorld.Create("hello world");
        await world.PressAsync();
        var delivering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Controller.SessionChanged += (_, snapshot) =>
        {
            if (snapshot.State != DictationSessionState.Delivering)
            {
                return;
            }

            delivering.TrySetResult();
            if (!resume.Task.Wait(Patience))
            {
                throw new TimeoutException("the finalisation held at Delivering was never resumed");
            }
        };
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await delivering.Task.WaitAsync(Patience);

        var shutdown = world.Coordinator.ShutdownAsync(Patience);
        Assert.False(shutdown.IsCompleted);
        resume.SetResult();

        Assert.Equal(SessionCommandDisposition.Applied, (await release.WaitAsync(Patience)).Disposition);
        var report = await shutdown.WaitAsync(Patience);
        Assert.True(report.Clean);
        Assert.Equal(0, world.Delivery.Deliveries);
        Assert.True(world.Persistence.HasPendingRecovery, "the words not delivered are kept for recovery");
        Assert.Null(world.Controller.CurrentSession);
        Assert.Equal(1, world.TearDowns);
    }

    [Fact]
    public async Task IssuedDeliveryIsNeverRetriedDuringShutdown()
    {
        // A DELIVERY ALREADY ISSUED WHEN THE SHUTDOWN BEGINS IS LEFT TO SETTLE, and settles once.
        // The route is held mid-delivery; the shutdown waits; the route answers refused; nothing asks
        // it again, the words go to the recovery copy, and the teardown runs after.
        var world = ComposedSessionWorld.Create("hello world");
        await world.PressAsync();
        world.Delivery.Hold = true;
        world.Delivery.Refuse = true;
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.Delivery.Entered.Task.WaitAsync(Patience);

        var shutdown = world.Coordinator.ShutdownAsync(Patience);
        Assert.False(shutdown.IsCompleted);
        world.Delivery.AllowExit.SetResult();

        Assert.Equal(SessionCommandDisposition.Applied, (await release.WaitAsync(Patience)).Disposition);
        var report = await shutdown.WaitAsync(Patience);
        Assert.True(report.Clean);
        Assert.Equal(1, world.Delivery.Deliveries);
        Assert.True(world.Persistence.HasPendingRecovery, "the refused delivery left its words for recovery");
        Assert.Equal(1, world.TearDowns);
    }
}
