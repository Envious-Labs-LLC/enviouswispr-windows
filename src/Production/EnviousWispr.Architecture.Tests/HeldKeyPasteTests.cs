using System.Windows.Forms;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Services.Input;
using static EnviousWispr.Services.Input.WindowsClipboardPaste;
using static EnviousWispr.Services.Input.WindowsTextTargetAdapter;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A dictation that finishes while keys are held: the paste waits for them, and what ends the wait (#499).</summary>
[Collection("SystemClipboard")]
public sealed class HeldKeyPasteTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("released", false, false, TextDeliveryRefusalReason.None)]
    [InlineData("released, caret moved", true, false, TextDeliveryRefusalReason.TargetChanged)]
    [InlineData("another window in front", true, false, TextDeliveryRefusalReason.TargetChanged)]
    [InlineData("held past the limit", true, false, TextDeliveryRefusalReason.InputStateUnsafe)]
    [InlineData("locked desktop", false, true, TextDeliveryRefusalReason.TargetUnavailable)]
    [InlineData("stopped while held", false, true, TextDeliveryRefusalReason.Cancelled)]
    [InlineData("stopped during the field check", false, true, TextDeliveryRefusalReason.Cancelled)]
    public async Task TheWaitEndsOneWay(string scene, bool copies, bool stopped, TextDeliveryRefusalReason reason)
    {
        var gate = new PasteKeyGate();
        var take = new DictationSessionId(Guid.NewGuid());
        gate.Open(take);
        using var wait = gate.BeginWait(take)!;
        var clock = new SteppingClock();
        var started = clock.GetTimestamp();
        var polls = 0;
        var checkedField = 0;
        var copied = new List<TextDeliveryRefusalReason>();

        var result = await SettleHeldKeysAsync(
            wait,
            keyHeld: () =>
            {
                if (++polls == 3 && scene == "stopped while held")
                {
                    gate.Stop();
                }

                return scene is "held past the limit" or "another window in front" or "stopped while held" || polls < 3;
            },
            frontWindow: () => scene switch
            {
                "another window in front" => FrontWindow.Other,
                "locked desktop" => FrontWindow.None,
                _ => FrontWindow.Target,
            },
            recheckField: () =>
            {
                checkedField++;
                if (scene == "stopped during the field check")
                {
                    gate.Stop();
                }

                return Task.FromResult(scene == "released, caret moved"
                    ? TextDeliveryRefusalReason.TargetChanged
                    : TextDeliveryRefusalReason.None);
            },
            copyUnlessCopied: why =>
            {
                copied.Add(why);
                return Task.FromResult(new TextCommitResult(TextDeliveryRoute.ClipboardOnly, false, true, false, why));
            },
            clock,
            CancellationToken.None).WaitAsync(Patience);

        Assert.Equal(copies ? [reason] : [], copied);
        Assert.Equal(stopped, result?.PasteStopped == true);
        Assert.Equal(reason, result?.RefusalReason ?? TextDeliveryRefusalReason.None);
        Assert.Equal(scene.StartsWith("released", StringComparison.Ordinal) || scene == "stopped during the field check" ? 1 : 0, checkedField);
        if (scene == "held past the limit")
        {
            Assert.True(clock.GetElapsedTime(started) >= HeldKeyLimit);
        }
    }

    [Theory]
    [InlineData("escape")]
    [InlineData("record key")]
    [InlineData("lock")]
    [InlineData("quit")]
    public async Task TheSessionStopsAWaitingPaste(string act)
    {
        var world = ComposedSessionWorld.Create("words that wait for a key");
        world.Delivery.Hold = true;
        var busy = new List<(PushToTalkSignal, SessionHolder?)>();
        world.Coordinator.CommandBusy += (signal, holder) => busy.Add((signal, holder));
        await world.PressAsync();
        Assert.Null(world.KeyGate.BeginWait(world.SessionId));
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.Delivery.Entered.Task.WaitAsync(Patience);

        // A paste of saved words is not this take and never waits.
        Assert.Null(world.KeyGate.BeginWait(new DictationSessionId(Guid.NewGuid())));
        using var wait = world.KeyGate.BeginWait(world.SessionId)!;
        Assert.False(wait.IsStopped);
        Task<SessionCommandResult>? acted = act switch
        {
            "escape" => world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled),
            "record key" => world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed),
            "lock" => world.Coordinator.InterruptAsync(SystemLifecycleTransition.SessionLocked),
            _ => null,
        };
        if (acted is null)
        {
            world.Coordinator.Close();
        }

        Assert.True(wait.IsStopped);
        Assert.False(wait.TryClaimWrite());
        if (act is "escape" or "record key")
        {
            // Done at once: Escape queues nothing, and the record key starts no recording.
            var answer = await acted!.WaitAsync(Patience);
            Assert.Equal(act == "escape" ? SessionCommandDisposition.Applied : SessionCommandDisposition.Busy, answer.Disposition);
            Assert.Equal(1, world.Capture.StartCount);
        }

        // The refused record press is said: with no holder named, the app shows that it is busy with a dictation.
        Assert.Equal(act == "record key" ? [(PushToTalkSignal.Pressed, null)] : [], busy);

        wait.Dispose();
        world.Delivery.AllowExit.SetResult();
        await release.WaitAsync(Patience);
        Assert.Equal([true, false], world.PasteWaitArmed);
        Assert.Null(world.KeyGate.BeginWait(world.SessionId));
    }

    [Fact]
    public void TheCancelKeyIsTakenWithAKeyHeldOnlyWhileAPasteWaits()
    {
        const uint Escape = 0x1B;
        var tracker = new HotkeyEdgeTracker(
            new HotkeyBinding(0x77, HotkeyModifiers.None),
            new HotkeyBinding(Escape, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk);

        Assert.False(tracker.Process(Escape, isKeyDown: true, HotkeyModifiers.Control).Consume);
        tracker.Process(Escape, isKeyDown: false, HotkeyModifiers.Control);
        tracker.SetPasteWaitArmed(true);
        var taken = tracker.Process(Escape, isKeyDown: true, HotkeyModifiers.Control);
        tracker.SetPasteWaitArmed(false);

        Assert.True(taken.Consume);
        Assert.Equal(PushToTalkSignal.Cancelled, taken.Signal);
        Assert.True(tracker.Process(Escape, isKeyDown: false, HotkeyModifiers.Control).Consume);
        Assert.False(tracker.Process(Escape, isKeyDown: true, HotkeyModifiers.Control).Consume);
    }

    [Fact]
    public void AWaitingPasteNeverTakesAPlainCopyForAChosenCancelChord()
    {
        const uint C = 'C';
        var tracker = new HotkeyEdgeTracker(
            new HotkeyBinding(0x77, HotkeyModifiers.None),
            new HotkeyBinding(C, HotkeyModifiers.Control | HotkeyModifiers.Shift),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk);
        tracker.SetPasteWaitArmed(true);

        Assert.False(tracker.Process(C, isKeyDown: true, HotkeyModifiers.Control).Consume);
        Assert.False(tracker.Process(C, isKeyDown: false, HotkeyModifiers.Control).Consume);
        var taken = tracker.Process(C, isKeyDown: true, HotkeyModifiers.Control | HotkeyModifiers.Shift | HotkeyModifiers.Alt);
        Assert.Equal(PushToTalkSignal.Cancelled, taken.Signal);
    }

    /// <summary>The real clipboard: a wait that ends in a copy never replaces what the person copied meanwhile.</summary>
    [ClipboardTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACopyMadeDuringTheWaitIsKept(bool personCopies)
    {
        var saved = await RunOnStaForTestingAsync(() => TrySnapshotClipboard());
        try
        {
            using var board = new ClipboardBoardOwnership();
            await RunOnStaForTestingAsync(() => { Clipboard.SetText("before the wait"); return true; });
            var noted = await SettledSequenceAsync(board, CancellationToken.None);
            if (personCopies)
            {
                await RunOnStaForTestingAsync(() => { Clipboard.SetText("their newer copy"); return true; });
            }

            var result = await CopyUnlessCopiedSinceAsync(
                "the dictated words", TextDeliveryRefusalReason.TargetChanged, noted, board, CancellationToken.None);

            Assert.Equal(personCopies, result.PasteStopped);
            Assert.Equal(!personCopies, result.ClipboardFallback);
            Assert.Equal(
                personCopies ? "their newer copy" : "the dictated words",
                await RunOnStaForTestingAsync(() => Clipboard.GetText()));

            // The paste that goes ahead after the wait and is then refused keeps their copy the same way, with the
            // give-back setting off too. A refused paste sends no keystroke.
            await RunOnStaForTestingAsync(() => { Clipboard.SetText("before the wait"); return true; });
            noted = await SettledSequenceAsync(board, CancellationToken.None);
            if (personCopies)
            {
                await RunOnStaForTestingAsync(() => { Clipboard.SetText("their newer copy"); return true; });
            }

            var refused = (await PasteDeferredRestoreAsync(
                "the dictated words", "the dictated words", restoreClipboard: false, PasteKeystrokeKind.CtrlV,
                () => TextDeliveryRefusalReason.TargetChanged, CancellationToken.None, boardOwnership: board, noted: noted)).Result;

            Assert.Equal(personCopies, refused.PasteStopped);
            Assert.Equal(!personCopies, refused.ClipboardFallback);
            Assert.Equal(
                personCopies ? "their newer copy" : "the dictated words",
                await RunOnStaForTestingAsync(() => Clipboard.GetText()));
        }
        finally
        {
            await RunOnStaForTestingAsync(() => TryRestoreClipboard(saved!));
        }
    }

    /// <summary>Each timer moves the clock by what it was asked to wait and fires at once.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _now);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Add(ref _now, dueTime.Ticks);
            return System.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }
}
