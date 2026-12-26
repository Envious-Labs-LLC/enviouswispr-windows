using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A dictation that could not be delivered is offered back without taking over the desk (#646).</summary>
public sealed class FailedDeliveryTests
{
    [Fact]
    public async Task AFailedPasteLeavesTheProgramInFrontAlone()
    {
        var world = ComposedSessionWorld.Create("hello world");
        world.Delivery.Answer = new DeliveryResult(default, Delivered: false, ClipboardFallback: false,
            TextDeliveryRoute.None, TextDeliveryRefusalReason.ClipboardUnavailable);
        world.Capture.Take = FakeAudioCapture.Script((true, 1000));
        world.Capture.ReturnTake = true;

        await world.PressAsync();
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Released).WaitAsync(TimeSpan.FromSeconds(10));
        await world.Persistence.WaitForPendingHistoryAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(Assert.Single(world.RuntimeView.Recovered).Record!.HeldThisRun);
        Assert.Equal(0, world.RuntimeView.MainWindowShown);
        Assert.Equal(PillActionKind.OpenHistory, Assert.Single(world.View.Deliveries).Delivered.Status().Action?.Kind);
    }
}
