using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Input;
using EnviousWispr.Storage.Reliability;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A cancelled dictation that is kept for Undo is finished without holding up the next recording (#635).</summary>
public sealed class CancelledTakeFinisherTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TheNextRecordingIsAcceptedAndUndoBelongsToTheNewestCancelledTakeOnly()
    {
        var world = ComposedSessionWorld.Create("unused");
        world.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = true };
        world.Engine.Words.Enqueue("first take");
        world.Engine.Words.Enqueue("second take");
        world.Engine.Hold = true;
        await world.PressAsync();
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled).WaitAsync(Patience);
        // deadline-fallback: the engine is inside the cancelled take's transcription before the next press.
        await world.Engine.Entered.Task.WaitAsync(Patience);

        await world.PressAsync();
        world.Engine.Release();
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled).WaitAsync(Patience);
        Assert.True(await world.Coordinator.WaitForInFlightOnExitAsync(Patience));

        Assert.Equal(2, world.HistoryStore.Added.Count);
        Assert.All(world.HistoryStore.Added, entry => Assert.NotNull(entry.ExpiresAt));
        Assert.Equal([true], world.RuntimeView.UndoOffered);
        Assert.Contains("second take", world.Persistence.PendingRecord!.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, world.RuntimeView.MainWindowShown);

        var history = new HistoryPresenter(world.HistoryStore, world.RecoveryStore, () => world.History);
        history.EntriesDeleted += deleted => _ = world.Persistence.ForgetCancelledAsync(deleted);
        await history.DeleteEntryAsync(world.HistoryStore.Added[^1].Id);
        Assert.Null(world.Persistence.PendingRecord);
        Assert.Null(world.Persistence.UndoOffer);
    }

    /// <summary>A second Escape during "Transcribing" throws the held take away; a held key is one Escape.</summary>
    [Fact]
    public async Task ASecondEscapeThrowsAHeldTakeAwayAndAHeldKeyCountsOnce()
    {
        var tracker = new HotkeyEdgeTracker(
            new HotkeyBinding(0x77, HotkeyModifiers.None),
            new HotkeyBinding(0x1B, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk);
        tracker.SetCancelArmed(true);
        Assert.Equal(PushToTalkSignal.Cancelled, tracker.Process(0x1B, isKeyDown: true, HotkeyModifiers.None).Signal);
        Assert.Null(tracker.Process(0x1B, isKeyDown: true, HotkeyModifiers.None).Signal);

        using var temp = new TemporaryDirectory();
        var spools = new RecoverySpoolStore(Path.Combine(temp.Path, "spools"));
        Action<ReadOnlyMemory<float>>? sink = null;
        var world = ComposedSessionWorld.CreateWithSpool("the words", spools, () => next => sink = next);
        world.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = true };
        world.Engine.Hold = true;
        await world.PressAsync();
        sink!.Invoke(FakeAudioCapture.Script((true, 2_000)));
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.Engine.Entered.Task.WaitAsync(Patience);

        var held = world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled);
        Assert.False(world.Engine.Token!.Value.IsCancellationRequested);
        var thrownAway = world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled);
        await Task.WhenAll(release, held, thrownAway).WaitAsync(Patience);

        Assert.True(world.Engine.Token!.Value.IsCancellationRequested);
        Assert.Empty(world.HistoryStore.Added);
        Assert.Empty(world.RecoveryStore.Saved);
        Assert.False(world.Persistence.HasPendingRecovery);
        Assert.Null(world.Persistence.UndoOffer);
        Assert.Empty(new RecoverySpoolStore(spools.DirectoryPath).ListOrphanSpools());
        Assert.Equal(SessionCommandDisposition.Applied, (await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed)).Disposition);
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Discarded).WaitAsync(Patience);
    }

    /// <summary>The recording is deleted only once History has the words, so a take never comes back twice.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task TheRecordingGoesOnlyAfterHistoryHasTheWords(bool historyRefuses, int leftForTheNextLaunch)
    {
        using var temp = new TemporaryDirectory();
        var spools = new RecoverySpoolStore(Path.Combine(temp.Path, "spools"));
        Action<ReadOnlyMemory<float>>? sink = null;
        var world = ComposedSessionWorld.CreateWithSpool("the words", spools, () => next => sink = next);
        world.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = true };
        world.HistoryStore.Reject = historyRefuses;
        world.Engine.Hold = true;
        await world.PressAsync();
        sink!.Invoke(FakeAudioCapture.Script((true, 2_000)));
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled).WaitAsync(Patience);
        await world.Engine.Entered.Task.WaitAsync(Patience);
        Assert.Single(new RecoverySpoolStore(spools.DirectoryPath).ListOrphanSpools());

        var quietAgain = 0;
        world.Coordinator.BecameIdle += () => Interlocked.Increment(ref quietAgain);
        world.Engine.Release();
        Assert.True(await world.Coordinator.WaitForInFlightOnExitAsync(Patience));
        Assert.True(await world.Persistence.DrainPendingHistoryAsync(Patience));

        Assert.Equal(leftForTheNextLaunch, new RecoverySpoolStore(spools.DirectoryPath).ListOrphanSpools().Count);
        // What waited for a quiet app (a pending update) is told when the last write-up ends.
        Assert.True(quietAgain > 0);
    }

    /// <summary>A failed write-up says nothing over a running recording, and stopping one saves nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteUpThatFailsOrIsStoppedSavesNothing(bool stopped)
    {
        var world = ComposedSessionWorld.Create("words");
        world.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = true };
        world.Engine.Hold = true;
        if (!stopped)
        {
            world.Engine.BeforeReturning = () => throw new InvalidOperationException("engine failed");
        }

        await world.PressAsync();
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled).WaitAsync(Patience);
        await world.Engine.Entered.Task.WaitAsync(Patience);
        await world.PressAsync();
        var shown = world.View.Statuses.Count;

        if (stopped)
        {
            world.Coordinator.StopCancelledTakes();
        }

        world.Engine.Release();
        Assert.True(await world.Coordinator.WaitForInFlightOnExitAsync(Patience));

        Assert.Empty(world.HistoryStore.Added);
        Assert.Equal(shown, world.View.Statuses.Count);
    }
}
