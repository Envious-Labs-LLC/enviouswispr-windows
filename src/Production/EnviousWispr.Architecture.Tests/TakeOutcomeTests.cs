using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Diagnostics;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Every take that starts ends in exactly one DictationEnded line, through the composed session (#498).</summary>
public sealed class TakeOutcomeTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    public enum Ending
    {
        Pasted,
        RequestedCopy,
        ClipboardFallback,
        Refused,
        BlankText,
        AllZeroAudio,
        Cancelled,
        BriefTap,
        EscapeRecovery,
        EscapeRecoveryNotSaved,
        NoEngine,
        EngineThrows,
        CaptureStopFailed,
    }

    [Theory]
    [InlineData(Ending.Pasted, DictationTakeOutcome.Pasted, null)]
    [InlineData(Ending.RequestedCopy, DictationTakeOutcome.ClipboardOnly, null)]
    [InlineData(Ending.ClipboardFallback, DictationTakeOutcome.ClipboardOnly, AppErrorCode.DeliveryElevatedTarget)]
    [InlineData(Ending.Refused, DictationTakeOutcome.NotDelivered, AppErrorCode.DeliveryProtectedField)]
    [InlineData(Ending.BlankText, DictationTakeOutcome.NoSpeech, null)]
    [InlineData(Ending.AllZeroAudio, DictationTakeOutcome.NoSound, null)]
    [InlineData(Ending.Cancelled, DictationTakeOutcome.Cancelled, null)]
    [InlineData(Ending.BriefTap, DictationTakeOutcome.TooShort, null)]
    [InlineData(Ending.EscapeRecovery, DictationTakeOutcome.SavedAfterCancel, null)]
    [InlineData(Ending.EscapeRecoveryNotSaved, DictationTakeOutcome.HeldForRecovery, null)]
    [InlineData(Ending.NoEngine, DictationTakeOutcome.Failed, AppErrorCode.ModelPackUnavailable)]
    [InlineData(Ending.EngineThrows, DictationTakeOutcome.Failed, AppErrorCode.TranscriptionFailed)]
    [InlineData(Ending.CaptureStopFailed, DictationTakeOutcome.Failed, AppErrorCode.AudioDeviceLost)]
    public async Task EveryEndingWritesOneLineWithItsOutcome(Ending ending, DictationTakeOutcome outcome, AppErrorCode? code)
    {
        var world = ComposedSessionWorld.Create(ending == Ending.BlankText ? "" : "hello world");
        world.Capture.Take = FakeAudioCapture.Script((true, 1000));
        world.Capture.ReturnTake = true;
        var signal = PushToTalkSignal.Released;
        switch (ending)
        {
            case Ending.RequestedCopy:
                world.Delivery.Answer = new DeliveryResult(default, Delivered: true, ClipboardFallback: false, TextDeliveryRoute.ClipboardOnly);
                break;
            case Ending.ClipboardFallback:
                world.Delivery.Answer = new DeliveryResult(default, Delivered: false, ClipboardFallback: true, TextDeliveryRoute.ClipboardOnly, TextDeliveryRefusalReason.ElevatedTarget);
                break;
            case Ending.Refused:
                world.Delivery.Refuse = true;
                break;
            case Ending.AllZeroAudio:
                world.Capture.Take = new float[32_000];
                break;
            case Ending.Cancelled:
                signal = PushToTalkSignal.Cancelled;
                break;
            case Ending.BriefTap:
                signal = PushToTalkSignal.Discarded;
                break;
            case Ending.EscapeRecovery:
            case Ending.EscapeRecoveryNotSaved:
                world.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = true };
                world.HistoryStore.Reject = ending == Ending.EscapeRecoveryNotSaved;

                signal = PushToTalkSignal.Cancelled;
                break;
            case Ending.NoEngine:
                world.EngineRef = null!;
                break;
            case Ending.EngineThrows:
                world.Engine.BeforeReturning = () => throw new TranscriptionEngineException(
                    new AppError(AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: true));
                break;
            case Ending.CaptureStopFailed:
                world.Capture.StopResultFactory = id => new CapturedAudio(
                    id,
                    Array.Empty<float>(),
                    SampleRate: 16_000,
                    Channels: 1,
                    Error: new AppError(AppErrorCode.AudioDeviceLost, AppErrorStage.AudioCapture, CanRetry: true));
                break;
        }

        await world.PressAsync();
        await world.Coordinator.SubmitAsync(signal).WaitAsync(Patience);
        // A kept cancel writes its one line when its words are written up, after the key is answered.
        Assert.True(await world.Coordinator.WaitForInFlightOnExitAsync(Patience));

        var line = Assert.Single(Endings(world));
        Assert.Equal(outcome, line.TakeOutcome);
        Assert.Equal(code, line.ErrorCode);

        // Only words that were pasted or copied count as a completed dictation.
        var accepted = outcome is DictationTakeOutcome.Pasted or DictationTakeOutcome.ClipboardOnly;
        Assert.Equal(accepted ? 1 : 0, world.Log.Events.Count(code => code == AppEventCode.DictationCompleted));
    }

    [Fact]
    public async Task AFailedTakeKeepsItsWaitSampleWithoutCountingAsCompleted()
    {
        var world = ComposedSessionWorld.Create("hello");
        world.Engine.BeforeReturning = () => throw new TranscriptionEngineException(
            new AppError(AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: true));

        await world.PressAsync();
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);

        var sample = Assert.Single(world.Log.Entries, entry => entry.Event == AppEventCode.DictationFinalizationWait);
        Assert.NotNull(sample.ElapsedMilliseconds);
        Assert.DoesNotContain(AppEventCode.DictationCompleted, world.Log.Events);
    }

    [Fact]
    public async Task EscapeWhileTranscribingEndsAsSavedAfterCancel()
    {
        var world = ComposedSessionWorld.Create("recover these words");
        world.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = true };
        world.Capture.Take = FakeAudioCapture.Script((true, 1000));
        world.Capture.ReturnTake = true;
        world.Engine.Hold = true;

        await world.PressAsync();
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.Engine.Entered.Task.WaitAsync(Patience);
        var escape = world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled);
        world.Engine.Release();
        await release.WaitAsync(Patience);
        await escape.WaitAsync(Patience);

        Assert.Empty(world.Delivery.Requests);
        Assert.Equal(DictationTakeOutcome.SavedAfterCancel, Assert.Single(Endings(world)).TakeOutcome);
    }

    [Fact]
    public async Task TheFirstEndingWinsAndAStuckReportDoesNotEndTheSession()
    {
        var world = ComposedSessionWorld.Create("hello");
        await world.PressAsync();

        world.Controller.ReportStuck(AppErrorCode.RuntimeResourceBusy);
        Assert.Equal(DictationSessionState.Recording, world.Controller.CurrentSession?.State);
        await world.Controller.AbortAsync(new AppError(AppErrorCode.SessionTimedOut, AppErrorStage.Session, CanRetry: true));

        var line = Assert.Single(Endings(world));
        Assert.Equal(DictationTakeOutcome.Stuck, line.TakeOutcome);
        Assert.Equal(AppErrorCode.RuntimeResourceBusy, line.ErrorCode);
    }

    [Fact]
    public async Task ClosingWithALiveTakeEndsItAsInterrupted()
    {
        var world = ComposedSessionWorld.Create("hello");
        await world.PressAsync();

        await world.Controller.DisposeAsync();

        Assert.Equal(DictationTakeOutcome.Interrupted, Assert.Single(Endings(world)).TakeOutcome);
    }

    [Fact]
    public async Task QuittingDuringATranscriptionThatIsCancelledEndsItAsInterruptedNotTimedOut()
    {
        var world = ComposedSessionWorld.Create("hello world");
        world.Capture.Take = FakeAudioCapture.Script((true, 1000));
        world.Capture.ReturnTake = true;
        world.Engine.Hold = true;
        await world.PressAsync();
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.Engine.Entered.Task.WaitAsync(Patience);

        // What the shell does when its quit grace runs out.
        world.Persistence.SetExitPreservationMode(true);
        world.Coordinator.CloseForExitPreservation();
        world.Coordinator.Close();
        world.Coordinator.CancelProcessing();
        await release.WaitAsync(Patience);

        var line = Assert.Single(Endings(world));
        Assert.Equal(DictationTakeOutcome.Interrupted, line.TakeOutcome);
        Assert.DoesNotContain(world.Log.Entries, entry => entry.ErrorCode == AppErrorCode.SessionTimedOut);
    }

    [Fact]
    public async Task TheTakesEndingStaysOnThisPcEvenWithUsageMetricsOn()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "app.jsonl");
            var transport = new CountingTransport();
            var observed = new List<AppEventCode>();
            var now = DateTimeOffset.UtcNow;
            await using (var logger = new PrivacySafeObservabilityLogger(new JsonLineFileLogger(path, enabled: true), transport))
            {
                logger.AttachObserver(record => observed.Add(record.Event));
                logger.Configure(new ObservabilityPreferences(true, 14, true), now);
                logger.Write(new AppLogEntry(now, AppEventCode.DictationEnded, ErrorCode: AppErrorCode.AudioDeviceMuted, TakeOutcome: DictationTakeOutcome.NoSound));
                logger.Write(new AppLogEntry(now, AppEventCode.DictationFinalizationWait, ElapsedMilliseconds: 5));
                logger.Write(new AppLogEntry(now, AppEventCode.ApplicationStarting));
            }

            Assert.Equal([AppEventCode.ApplicationStarting], transport.Sent);
            Assert.Equal([AppEventCode.ApplicationStarting], observed);
            var lines = await File.ReadAllLinesAsync(path);
            Assert.Equal(3, lines.Length);
            Assert.True(JsonLineFileLogger.TryParseRecord(lines[0], out var ended));
            Assert.Equal(DictationTakeOutcome.NoSound, ended!.TakeOutcome);
            Assert.Equal(AppErrorCode.AudioDeviceMuted, ended.ErrorCode);
            Assert.True(JsonLineFileLogger.TryParseRecord(lines[2], out var older));
            Assert.Null(older!.TakeOutcome);
        });
    }

    private static AppLogEntry[] Endings(ComposedSessionWorld world) =>
        world.Log.Entries.Where(entry => entry.Event == AppEventCode.DictationEnded).ToArray();

    private sealed class CountingTransport : IPrivacySafeTelemetryTransport
    {
        private readonly List<AppEventCode> _sent = [];

        public IReadOnlyList<AppEventCode> Sent
        {
            get
            {
                lock (_sent)
                {
                    return _sent.ToArray();
                }
            }
        }

        public Task SendAsync(PrivacySafeDiagnosticRecord record, CancellationToken cancellationToken = default)
        {
            lock (_sent)
            {
                _sent.Add(record.Event);
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
