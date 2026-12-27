using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.History;
using Microsoft.Data.Sqlite;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A dictation History did not keep says so (#627), and a meeting is not "held" (#628).</summary>
public sealed class HistoryNotSavedTests
{
    private const string Unsaved = "Couldn't save to history: a storage error";

    [Theory]
    [InlineData(13, "disk is full")]
    [InlineData(8, "permission denied")]
    [InlineData(10, "a storage error")]
    public void TheReasonIsTheStoresOwn(int sqliteError, string reason)
    {
        var code = SqliteHistoryStore.MapSaveException(new SqliteException("x", sqliteError)).Error!.Code;

        Assert.Equal("Couldn't save to history: " + reason, DictationStatus.HistoryNotSaved(code).Text);
    }

    [Fact]
    public void AFullDiskSeenAsAFileErrorIsAFullDiskToo() =>
        Assert.Equal(AppErrorCode.LowDiskSpace,
            SqliteHistoryStore.MapSaveException(new IOException("x", unchecked((int)0x80070070))).Error!.Code);

    [Fact]
    public async Task APastedTakeThatWasNotSavedSaysSoAtOnce()
    {
        var world = World(new Deterministic.ManualClock());

        await Take(world, PushToTalkSignal.Released);

        Assert.Equal(Unsaved, Assert.Single(world.View.Statuses, status => status.OnlyOntoEmptyPill).Text);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task TheSentenceWaitsForTheTakesOwnPillAndANewerTakeDropsIt(bool newerTake, int said)
    {
        var clock = new Deterministic.ManualClock();
        var world = World(clock);
        world.Delivery.Answer = new DeliveryResult(default, Delivered: false, ClipboardFallback: true,
            TextDeliveryRoute.ClipboardOnly, TextDeliveryRefusalReason.ElevatedTarget);
        await Take(world, PushToTalkSignal.Released);
        Assert.DoesNotContain(world.View.Statuses, status => status.OnlyOntoEmptyPill);
        var ownPill = Assert.Single(world.View.Deliveries).Delivered.Status();

        if (newerTake)
        {
            world.HistoryStore.Reject = false;
            await Take(world, PushToTalkSignal.Released);
        }

        // Past the take's own pill, however long that one stays. Off the test's context, so the waiting
        // sentence runs on this call before it returns.
        await Task.Run(() => clock.Advance(TimeSpan.FromSeconds(ownPill.DwellSeconds!.Value + 1)));

        Assert.Equal(said, world.View.Statuses.Count(status => status.OnlyOntoEmptyPill));
    }

    [Fact]
    public async Task ACancelledDictationThatWasNotSavedIsNotPromisedToStayInHistory()
    {
        var world = World(new Deterministic.ManualClock());
        world.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = true };

        await Take(world, PushToTalkSignal.Cancelled);

        Assert.Equal("The dictation is ready to copy in History.", Assert.Single(world.View.Notices).Message);
        Assert.Equal(Unsaved, Assert.Single(world.View.Statuses, status => status.OnlyOntoEmptyPill).Text);
    }

    [Fact]
    public void AMeetingIsNotHeldAndAnUnpastedDictationIs()
    {
        var unpasted = new DictationHistoryEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "words", "engine",
            WasPolished: false, WasDelivered: false, ExpiresAt: null);

        Assert.True(HistoryEntryKinds.IsHeld(unpasted));
        Assert.False(HistoryEntryKinds.IsHeld(unpasted with { MeetingId = Guid.NewGuid() }));
    }

    private static ComposedSessionWorld World(TimeProvider clock)
    {
        var world = ComposedSessionWorld.Create("hello world", clock);
        world.HistoryStore.Reject = true;
        return world;
    }

    private static async Task Take(ComposedSessionWorld world, PushToTalkSignal ending)
    {
        world.Capture.Take = FakeAudioCapture.Script((true, 1000));
        world.Capture.ReturnTake = true;
        await world.PressAsync();
        await world.Coordinator.SubmitAsync(ending).WaitAsync(TimeSpan.FromSeconds(10));
        // A cancelled take is written up after the command returns, so wait for that work's own end.
        Assert.True(await world.Coordinator.WaitForInFlightOnExitAsync(TimeSpan.FromSeconds(10))
            .WaitAsync(TimeSpan.FromSeconds(10)));
        await world.Persistence.WaitForPendingHistoryAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }
}
