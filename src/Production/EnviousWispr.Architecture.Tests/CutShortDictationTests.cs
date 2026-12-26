using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A dictation the microphone left in the middle of is pasted, says so and is marked. Ref: #621.</summary>
public sealed class CutShortDictationTests
{
    private const string Disconnected = "Microphone disconnected. Text may be cut short.";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(AppErrorCode.AudioDeviceLost, Disconnected)]
    [InlineData(AppErrorCode.AudioDeviceUnavailable, "Recording interrupted. Text may be cut short.")]
    public void TheSentenceNamesTheMicrophoneOnlyWhenItWasLost(AppErrorCode code, string sentence)
    {
        var status = DictationStatus.CutShort(code);

        Assert.Equal((sentence, DictationOverlayState.Warning, true), (status.Text, status.State, status.OnlyOntoEmptyPill));
        Assert.Equal(DictationStatus.Advisory(sentence).DwellSeconds, status.DwellSeconds);
    }

    [Theory]
    [InlineData(false)] // the person let go of the key and the capture reported the loss
    [InlineData(true)] // the device stopped by itself while the key was held
    public async Task ACutTakeIsPastedThenSaidAndMarked(bool deviceStoppedByItself)
    {
        var world = CutWorld("hello world");
        await world.PressAsync();

        if (deviceStoppedByItself)
        {
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            world.Controller.SessionChanged += (_, snapshot) =>
            {
                if (snapshot is { State: DictationSessionState.Completed or DictationSessionState.Failed })
                {
                    finished.TrySetResult();
                }
            };
            world.Capture.RaiseUnexpectedStop(Lost);
            await finished.Task.WaitAsync(Patience);
            await world.Coordinator.ShutdownAsync(Patience);
        }
        else
        {
            await world.Coordinator.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);
        }

        await world.Persistence.WaitForPendingHistoryAsync(CancellationToken.None).WaitAsync(Patience);

        Assert.Equal("hello world", Assert.Single(world.Delivery.Requests).Text.Text);
        Assert.Equal(Disconnected, Assert.Single(world.View.Statuses, status => status.OnlyOntoEmptyPill).Text);
        Assert.True(Assert.Single(world.HistoryStore.Added).MicrophoneRemoved);
    }

    [Fact]
    public async Task ATakeThatEndedNormallyIsNeitherToldNorMarked()
    {
        var world = ComposedSessionWorld.Create("hello world", new Deterministic.ManualClock());

        await Take(world, PushToTalkSignal.Released);

        Assert.DoesNotContain(world.View.Statuses, status => status.OnlyOntoEmptyPill);
        Assert.False(Assert.Single(world.HistoryStore.Added).MicrophoneRemoved);
    }

    [Fact]
    public async Task ACutTakeWithNoWordsIsAsBefore()
    {
        var world = CutWorld("");

        await Take(world, PushToTalkSignal.Released);

        Assert.DoesNotContain(world.View.Statuses, status => status.OnlyOntoEmptyPill);
        Assert.Empty(world.HistoryStore.Added);
    }

    [Fact]
    public async Task ACutTakeHistoryRefusedSaysOnlyThatItWasNotSaved()
    {
        var world = CutWorld("hello world");
        world.HistoryStore.Reject = true;

        await Take(world, PushToTalkSignal.Released);

        Assert.Equal(
            "Couldn't save to history: a storage error",
            Assert.Single(world.View.Statuses, status => status.OnlyOntoEmptyPill).Text);
    }

    [Fact]
    public async Task ACutTakeEscapedWhileItIsWrittenUpIsMarkedAndNothingMoreIsSaid()
    {
        var world = CutWorld("hello world");
        world.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = true };
        world.Engine.Hold = true;
        await world.PressAsync();
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.Engine.Entered.Task.WaitAsync(Patience);

        var escape = world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled);
        world.Engine.Release();
        await release.WaitAsync(Patience);
        await escape.WaitAsync(Patience);
        await world.Persistence.WaitForPendingHistoryAsync(CancellationToken.None).WaitAsync(Patience);

        Assert.Empty(world.Delivery.Requests);
        Assert.DoesNotContain(world.View.Statuses, status => status.OnlyOntoEmptyPill);
        Assert.True(Assert.Single(world.HistoryStore.Added).MicrophoneRemoved);
    }

    private static AppError Lost => new(AppErrorCode.AudioDeviceLost, AppErrorStage.AudioCapture, CanRetry: true);

    /// <summary>A world whose microphone hands over its take as the capture hands over one it lost part way.</summary>
    private static ComposedSessionWorld CutWorld(string spoken)
    {
        var world = ComposedSessionWorld.Create(spoken, new Deterministic.ManualClock());
        world.Capture.StopResultFactory = session => new CapturedAudio(
            session,
            FakeAudioCapture.Script((true, 1000)),
            SampleRate: 16_000,
            Channels: 1,
            AudioCaptureOutcome.Interrupted,
            Lost);
        return world;
    }

    private static async Task Take(ComposedSessionWorld world, PushToTalkSignal ending)
    {
        await world.PressAsync();
        await world.Coordinator.SubmitAsync(ending).WaitAsync(Patience);
        await world.Persistence.WaitForPendingHistoryAsync(CancellationToken.None).WaitAsync(Patience);
    }
}
