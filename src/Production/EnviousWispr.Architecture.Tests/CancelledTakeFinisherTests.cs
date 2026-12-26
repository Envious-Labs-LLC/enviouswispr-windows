using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A cancelled dictation that is kept for Undo is finished without holding up the next recording (#635).</summary>
public sealed class CancelledTakeFinisherTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ARecordingStartedWhileAKeptCancelIsTranscribedIsNotRefused()
    {
        var world = ComposedSessionWorld.Create("first take");
        world.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = true };
        world.Engine.Hold = true;
        await world.PressAsync();

        _ = world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled);
        // deadline-fallback: the engine is inside the cancelled take's transcription before the next press.
        await world.Engine.Entered.Task.WaitAsync(Patience);
        var next = await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed).WaitAsync(Patience);

        Assert.Equal(SessionCommandDisposition.Applied, next.Disposition);
    }
}
