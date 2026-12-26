using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Which presses the key is told to forget, and what stays on the pill after one. Ref: #645.</summary>
public sealed class RefusedPressTests
{
    private const uint F8 = 0x77;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static Task Hand(ComposedSessionWorld world, PushToTalkSignal signal) =>
        world.Runtime.Queue.HandAsync(signal, forSession: null).WaitAsync(Patience);

    [Fact]
    public async Task ARefusedPressTellsTheKeyAndLettingGoKeepsTheReason()
    {
        var world = ComposedSessionWorld.Create(
            "words",
            TimeProvider.System,
            new FakeRunState(),
            Guid.NewGuid(),
            resources: new MachineOf(new SystemResourceSnapshot(10L << 30, 1, 99)));

        await Hand(world, PushToTalkSignal.Pressed);
        var reason = world.View.Statuses[^1];
        await Hand(world, PushToTalkSignal.Released);

        Assert.Equal(1, world.RefusedPresses);
        Assert.NotEqual(DictationOverlayState.Recording, reason.State);
        Assert.Equal(reason, world.View.Statuses[^1]);
    }

    [Fact]
    public async Task ThePressThatStopsAToggleRecordingIsNotRefused()
    {
        var tracker = new HotkeyEdgeTracker(
            new HotkeyBinding(F8, HotkeyModifiers.None),
            new HotkeyBinding(0x1B, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.Toggle);
        var world = ComposedSessionWorld.Create("words");
        world.Dictation = world.Dictation with { RecordingMode = DictationRecordingMode.Toggle };

        await Hand(world, tracker.Process(F8, isKeyDown: true, HotkeyModifiers.None).Signal!.Value);
        tracker.SetRecordingActive(true);
        tracker.Process(F8, isKeyDown: false, HotkeyModifiers.None);
        var stop = tracker.Process(F8, isKeyDown: true, HotkeyModifiers.None).Signal!.Value;
        await Hand(world, stop);

        Assert.Equal(PushToTalkSignal.Released, stop);
        Assert.Equal(0, world.RefusedPresses);
    }

    [Fact]
    public async Task APressBesideACancelledTakeStillBeingWrittenUpIsNotRefused()
    {
        var world = ComposedSessionWorld.Create("words");
        world.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = true };
        world.Engine.Hold = true;
        await world.PressAsync();
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled).WaitAsync(Patience);
        // deadline-fallback: the engine is inside the cancelled take's transcription before the next press.
        await world.Engine.Entered.Task.WaitAsync(Patience);

        await Hand(world, PushToTalkSignal.Pressed);

        Assert.True(world.Coordinator.IsFinishingCancelledTake);
        Assert.Equal(DictationSessionState.Recording, world.Controller.CurrentSession?.State);
        Assert.Equal(0, world.RefusedPresses);
        world.Engine.Release();
    }
}
