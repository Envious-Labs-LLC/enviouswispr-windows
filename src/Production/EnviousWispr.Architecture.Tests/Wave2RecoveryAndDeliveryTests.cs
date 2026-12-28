using System.Buffers.Binary;
using System.Collections.Concurrent;
using EnviousWispr.App.Composition;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Preview;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Input;
using EnviousWispr.Services.Reliability;
using EnviousWispr.Storage.Reliability;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave2RecoveryAndDeliveryTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task RecoverySpoolStoreStreamsEncryptedAudioAndRecoversPrefixAfterTornCrashTail()
    {
        using var temp = new TempFolder();
        var store = new RecoverySpoolStore(temp.Path);
        var sessionId = DictationSessionId.Create();
        var created = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
        var header = new RecoverySpoolHeader(
            sessionId,
            SampleRate: 16_000,
            Channels: 1,
            LanguageCode: "fr",
            AutoLanguageDetection: false,
            CreatedAt: created);

        var writer = await store.OpenSessionAsync(header, canPersistRecovery: true);
        Assert.NotNull(writer);

        var packet1 = CreateSineSamples(16_000, 0.25f);
        var packet2 = CreateSineSamples(8_000, 0.5f);
        writer!.EnqueueSamples(packet1);
        await writer.FlushAsync().WaitAsync(TestTimeout);
        writer.EnqueueSamples(packet2);
        await writer.MarkFinalizingAsync().WaitAsync(TestTimeout);
        var filePath = writer.FilePath;
        await writer.DisposeAsync().AsTask().WaitAsync(TestTimeout);

        Assert.True(File.Exists(filePath));
        var rawBytes = await File.ReadAllBytesAsync(filePath);
        Assert.Equal("EWREC1"u8.ToArray(), rawBytes[..6]);
        var rawAscii = System.Text.Encoding.UTF8.GetString(rawBytes);
        Assert.DoesNotContain(sessionId.Value.ToString(), rawAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"fr\"", rawAscii, StringComparison.OrdinalIgnoreCase);

        // Simulate a partial torn frame written right before crash/power loss.
        await using (var append = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            await append.WriteAsync(new byte[] { 0x45, 0x52, 0x4D, 0x46, 0x01, 0x99, 0xAA });
        }

        // Emulate a relaunched process with a fresh RecoverySpoolStore instance over the same directory.
        var relaunchStore = new RecoverySpoolStore(temp.Path);
        var orphans = relaunchStore.ListOrphanSpools();
        var orphan = Assert.Single(orphans);
        Assert.Equal(sessionId, orphan.SessionId);
        Assert.Equal("fr", orphan.LanguageCode);
        Assert.False(orphan.AutoLanguageDetection);
        Assert.Equal(24_000, orphan.SampleCount);

        var read = await relaunchStore.ReadAsync(orphan.FilePath);
        Assert.True(read.Succeeded);
        Assert.True(read.TruncatedTail);
        Assert.Equal(RecoverySpoolStatus.Finalizing, read.Status);
        Assert.NotNull(read.Header);
        Assert.Equal(24_000, read.Samples.Length);
        Assert.Equal(packet1.Concat(packet2), read.Samples);

        Assert.True(await relaunchStore.DeleteSessionAsync(sessionId));
        Assert.Empty(relaunchStore.ListOrphanSpools());
    }

    [Fact]
    public async Task RecoverySpoolStoreRefusesCreationWhenAdmissionOrDiskHeadroomDisallowsPersistence()
    {
        using var temp = new TempFolder();
        var store = new RecoverySpoolStore(
            temp.Path,
            availableDiskBytesProvider: _ => SystemResourceAdmissionPolicy.MinimumRecoveryDiskBytes - 1);

        var header = new RecoverySpoolHeader(
            DictationSessionId.Create(),
            16_000,
            1,
            LanguageCatalog.AutomaticCode,
            AutoLanguageDetection: true,
            DateTimeOffset.UtcNow);

        Assert.Null(await store.OpenSessionAsync(header, canPersistRecovery: true));
        Assert.Null(await new RecoverySpoolStore(temp.Path).OpenSessionAsync(header, canPersistRecovery: false));
        Assert.Empty(store.ListOrphanSpools());
    }

    [Fact]
    public async Task WasapiAudioCaptureAttachRecoverySpoolSinkCapturesPreRollAndLiveSamplesCleanly()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero));
        var recorder = new FakeRecorderSession(new AudioBufferFormat(16_000, 1, AudioSampleEncoding.Ieee754Single));
        await using var capture = new WasapiAudioCapture(
            new SingleRecorderFactory(recorder),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromMinutes(1),
            clock,
            static _ => false);

        await capture.SetWarmPolicyAsync(MicrophoneWarmPolicy.Seconds30);
        var warmPrimingId = DictationSessionId.Create();
        Assert.True((await capture.StartAsync(new AudioCaptureRequest(warmPrimingId, new AudioDeviceId("mic-1")))).Succeeded);
        recorder.EmitFloats([0.05f]);
        await capture.StopAsync().WaitAsync(TestTimeout);

        var preRoll = new float[] { 0.1f, 0.2f };
        recorder.EmitFloats(preRoll);

        var streamed = new List<float>();
        capture.AttachRecoverySpoolSink(chunk => streamed.AddRange(chunk.ToArray()));

        var sessionId = DictationSessionId.Create();
        var startResult = await capture.StartAsync(new AudioCaptureRequest(sessionId, new AudioDeviceId("mic-1")));
        Assert.True(startResult.Succeeded);

        var live = new float[] { 0.3f, 0.4f, 0.5f };
        recorder.EmitFloats(live);

        var captured = await capture.StopAsync().WaitAsync(TestTimeout);
        capture.AttachRecoverySpoolSink(null);

        Assert.Equal(AudioCaptureOutcome.Completed, captured.Outcome);
        Assert.Equal(preRoll.Concat(live), captured.Samples.ToArray());
        Assert.Equal(captured.Samples.ToArray(), streamed);
    }

    [Fact]
    public async Task JsonApplicationRunStateStoreRecordsAndClearsActiveRecoverySpoolMetadata()
    {
        using var temp = new TempFolder();
        var path = Path.Combine(temp.Path, "run-state.json");
        using var store = new JsonApplicationRunStateStore(path);
        var startedAt = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
        var start = await store.BeginRunAsync(startedAt);
        var spoolId = Guid.NewGuid();

        Assert.True(await store.SetActiveRecoverySpoolAsync(start.RunId, spoolId, RecoverySpoolStatus.Recording, startedAt.AddSeconds(1)));
        var recordingJson = await File.ReadAllTextAsync(path);
        Assert.Contains(spoolId.ToString(), recordingJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Recording", recordingJson, StringComparison.OrdinalIgnoreCase);

        Assert.True(await store.SetActiveRecoverySpoolAsync(start.RunId, spoolId, RecoverySpoolStatus.Finalizing, startedAt.AddSeconds(2)));
        var finalizingJson = await File.ReadAllTextAsync(path);
        Assert.Contains("Finalizing", finalizingJson, StringComparison.OrdinalIgnoreCase);

        Assert.True(await store.SetActiveRecoverySpoolAsync(start.RunId, null, null, startedAt.AddSeconds(3)));
        var clearedJson = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain(spoolId.ToString(), clearedJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AfterACrashNothingSavedIsSaidOnlyWhenTheTakesRecordingCannotBeRead()
    {
        using var temp = new TempFolder();
        var path = Path.Combine(temp.Path, "run-state.json");
        var spools = Path.Combine(temp.Path, "spools");
        var writing = new RecoverySpoolStore(spools);
        await WriteOrphanSpoolAsync(writing, sampleCount: 16_000, "en", TimeSpan.FromMinutes(-5));
        var take = await WriteOrphanSpoolAsync(writing, sampleCount: 16_000, "en");

        // A run that ended in the middle of a dictation whose recording it had noted, and the start after it.
        async Task<StartupNotice> NextStartAsync(Guid? noted)
        {
            using (var ended = new JsonApplicationRunStateStore(path))
            {
                var run = await ended.BeginRunAsync(DateTimeOffset.UtcNow);
                await ended.SetActiveRecoverySpoolAsync(run.RunId, noted, RecoverySpoolStatus.Recording, DateTimeOffset.UtcNow);
                await ended.SetDictationActiveAsync(run.RunId, true, DateTimeOffset.UtcNow);
            }

            using var next = new JsonApplicationRunStateStore(path);
            var start = await next.BeginRunAsync(DateTimeOffset.UtcNow);
            return StartupNoticeDecision.For(
                start.RecoveredInterruptedRun,
                start.PreviousRunWasDictating,
                RecoveryTextLoadStatus.Missing,
                StartupNoticeDecision.TakeRecordingKept(
                    start.PreviousRunRecordingSessionId,
                    new RecoverySpoolStore(spools).ListOrphanSpools()));
        }

        Assert.Equal(StartupNotice.None, await NextStartAsync(take.Value));
        Assert.Equal(StartupNotice.DictationMayBeLost, await NextStartAsync(null));

        // Damaged beyond reading: the older run's recording does not answer for this take, and the file stays.
        var file = Assert.Single(Directory.GetFiles(spools, $"*-{take.Value:N}.ewrec"));
        await File.WriteAllBytesAsync(file, [0]);
        Assert.Equal(StartupNotice.DictationMayBeLost, await NextStartAsync(take.Value));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task TheRecordingNotedForTheNextStartIsNeverAnEarlierTakes()
    {
        // The next start asks the run record whether the interrupted take's recording is kept (#622). The
        // History write of the take before can settle after that take has started, and a take can get none.
        using var temp = new TempFolder();
        var path = Path.Combine(temp.Path, "run-state.json");
        using var runState = new JsonApplicationRunStateStore(path);
        var run = await runState.BeginRunAsync(DateTimeOffset.UtcNow);
        var persistence = new SessionPersistence(
            new InMemoryRecoveryTextStore(),
            new GatedFakeHistoryStore(),
            new TestLogger(),
            TimeProvider.System,
            () => HistoryPreferences.Default,
            new NullPersistenceEffects(),
            recoverySpoolStore: new RecoverySpoolStore(Path.Combine(temp.Path, "spools")),
            runStateStore: runState,
            runIdAccessor: () => run.RunId);
        var earlier = DictationSessionId.Create();
        var later = DictationSessionId.Create();

        await persistence.CommitOrOpenAudioSpoolAsync(earlier, DictationPreferences.Default, canPersistRecovery: true);
        await persistence.FlushAndFinalizeAudioSpoolAsync(earlier);
        await persistence.CommitOrOpenAudioSpoolAsync(later, DictationPreferences.Default, canPersistRecovery: true);
        await persistence.DeleteAudioSpoolAfterPersistenceAsync(earlier, Guid.NewGuid());
        Assert.Contains(later.Value.ToString(), await File.ReadAllTextAsync(path), StringComparison.OrdinalIgnoreCase);

        // A take that gets no recording (low disk) leaves nothing noted, so the kept one cannot answer for it.
        await persistence.FlushAndFinalizeAudioSpoolAsync(later);
        await persistence.CommitOrOpenAudioSpoolAsync(
            DictationSessionId.Create(), DictationPreferences.Default, canPersistRecovery: false);
        Assert.DoesNotContain(later.Value.ToString(), await File.ReadAllTextAsync(path), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SessionPersistenceDeletesSpoolImmediatelyOnDiscardAndOnlyAfterQueuedHistorySettles()
    {
        using var temp = new TempFolder();
        var spoolDir = Path.Combine(temp.Path, RecoverySpoolConstants.DirectoryName);
        var spoolStore = new RecoverySpoolStore(spoolDir);
        var historyStore = new GatedFakeHistoryStore();
        var runState = new FakeRunStateStore();
        var runId = Guid.NewGuid();
        var logger = new TestLogger();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero));
        Action<ReadOnlyMemory<float>>? attachedSink = null;

        var persistence = new SessionPersistence(
            new InMemoryRecoveryTextStore(),
            historyStore,
            logger,
            clock,
            () => HistoryPreferences.Default,
            new NullPersistenceEffects(),
            audioArchive: null,
            recoverySpoolStore: spoolStore,
            runStateStore: runState,
            runIdAccessor: () => runId,
            attachCaptureSpoolSink: () => sink => attachedSink = sink);

        // 1. Cancelled take deletes spool immediately.
        var cancelledId = DictationSessionId.Create();
        persistence.BeginAudioSpoolCapture();
        Assert.NotNull(attachedSink);
        attachedSink!(CreateSineSamples(4_000, 0.25f));
        await persistence.CommitOrOpenAudioSpoolAsync(cancelledId, DictationPreferences.Default, canPersistRecovery: true);
        Assert.Single(Directory.GetFiles(spoolDir, "*.ewrec"));
        await persistence.DiscardAudioSpoolAsync(cancelledId);
        Assert.Empty(Directory.GetFiles(spoolDir, "*.ewrec"));

        // 2. Delivered take deletes spool ONLY AFTER queued SaveHistoryAsync settles.
        var deliveredId = DictationSessionId.Create();
        persistence.BeginAudioSpoolCapture();
        await persistence.CommitOrOpenAudioSpoolAsync(deliveredId, DictationPreferences.Default, canPersistRecovery: true);
        attachedSink!(CreateSineSamples(16_000, 0.3f));
        await persistence.FlushAndFinalizeAudioSpoolAsync(deliveredId);
        Assert.Single(Directory.GetFiles(spoolDir, "*.ewrec"));

        historyStore.BlockNextAdd();
        var transcript = new Transcript(deliveredId, "hello recovery spool", "parakeet-v3", []);
        persistence.QueueHistorySaveAndSpoolCleanup(
            deliveredId,
            () => persistence.SaveHistoryAsync(
                transcript,
                "hello recovery spool",
                HistoryWriteIntent.Delivered(wasPolished: false, wasDelivered: true), HistorySnippetMask.None));

        // Still on disk while SaveHistoryAsync is pending.
        await historyStore.AddEntered.Task.WaitAsync(TestTimeout);
        Assert.Single(Directory.GetFiles(spoolDir, "*.ewrec"));

        var pasteLastWait = persistence.WaitForPendingHistoryAsync(CancellationToken.None);
        Assert.False(pasteLastWait.IsCompleted);

        historyStore.ReleaseNextAdd();
        await pasteLastWait.WaitAsync(TestTimeout);
        Assert.Single(historyStore.Added);
        Assert.Empty(Directory.GetFiles(spoolDir, "*.ewrec"));
    }

    [Fact]
    public async Task StartupRecoveryReplayCoordinatorZeroCostNoOpWhenEmptyAndNeverAutoPastesOnReplay()
    {
        using var temp = new TempFolder();
        var spoolStore = new RecoverySpoolStore(temp.Path);
        var logger = new TestLogger();
        var statuses = new List<DictationStatus>();
        var engine = new CountingEngine("replayed phrase");
        var history = new GatedFakeHistoryStore();
        var persistence = CreatePersistence(history, logger, temp.Path, spoolStore);

        var coordinator = CreateReplayCoordinator(
            spoolStore,
            () => engine,
            persistence,
            logger,
            statuses.Add,
            minimumSpokenSamples: RecoverySpoolConstants.MinimumSpokenSamples);

        var emptySummary = await coordinator.ReplayPendingSpoolsAsync();
        Assert.Equal(0, emptySummary.FoundCount);
        Assert.Equal(0, engine.Calls);
        Assert.Empty(statuses);

        // Seed 1 too-short spool (< 8000 samples) and 1 valid spool (> 8000 samples).
        var shortId = await WriteOrphanSpoolAsync(spoolStore, sampleCount: 2_000, "en");
        var validId = await WriteOrphanSpoolAsync(spoolStore, sampleCount: 16_000, "fr");
        Assert.Equal(2, new RecoverySpoolStore(temp.Path).ListOrphanSpools().Count);

        var summary = await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        Assert.Equal(2, summary.FoundCount);
        Assert.Equal(1, summary.ReplayedCount);
        Assert.Equal(1, summary.SavedCount);
        Assert.Equal(1, engine.Calls);

        var saved = Assert.Single(history.Added);
        Assert.False(saved.WasDelivered); // Never auto-pasted!
        Assert.Equal("replayed phrase", saved.Text);
        Assert.Contains(statuses, s => s.State == DictationOverlayState.Recovering && s.Action?.Kind == PillActionKind.DiscardRecovery);
        Assert.Contains(AppEventCode.ApplicationRunRecovered, logger.Codes);
        Assert.Contains(AppEventCode.DictationSessionRecovered, logger.Codes);
        Assert.Empty(new RecoverySpoolStore(temp.Path).ListOrphanSpools());
    }

    [Fact]
    public async Task ARecordingThatFailsAtEveryStartStaysUntilItIsDiscarded()
    {
        // A take the engine cannot read is kept (#577), so each start tries it again: the pass ends on its
        // own, and Discard on the recovering pill removes it.
        using var temp = new TempFolder();
        var spoolStore = new RecoverySpoolStore(temp.Path);
        await WriteOrphanSpoolAsync(spoolStore, sampleCount: 16_000, "en");
        var logger = new TestLogger();
        var persistence = CreatePersistence(new GatedFakeHistoryStore(), logger, temp.Path, spoolStore);
        ITranscriptionEngine engine = new CallbackEngine((_, _) => throw new TranscriptionEngineException(
            new AppError(AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: true)));
        var coordinator = CreateReplayCoordinator(
            spoolStore, () => engine, persistence, logger, _ => { }, minimumSpokenSamples: RecoverySpoolConstants.MinimumSpokenSamples);

        for (var start = 0; start < 2; start++)
        {
            var summary = await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
            Assert.Equal(1, summary.FailedCount);
            Assert.Single(new RecoverySpoolStore(temp.Path).ListOrphanSpools());
        }

        var held = new HeldEngine();
        engine = held;
        var third = coordinator.ReplayPendingSpoolsAsync();
        await held.Entered.Task.WaitAsync(TestTimeout);
        Assert.True(await coordinator.DiscardActiveAsync().WaitAsync(TestTimeout));
        held.Release();
        await third.WaitAsync(TestTimeout);
        Assert.Empty(new RecoverySpoolStore(temp.Path).ListOrphanSpools());
    }

    [Fact]
    public async Task StartupRecoveryReplayCoordinatorYieldsCleanlyBetweenItemsForLiveDictationAndSupportsDiscard()
    {
        using var temp = new TempFolder();
        var spoolStore = new RecoverySpoolStore(temp.Path);
        var first = await WriteOrphanSpoolAsync(spoolStore, sampleCount: 12_000, "en", TimeSpan.FromMinutes(-5));
        var second = await WriteOrphanSpoolAsync(spoolStore, sampleCount: 12_000, "en", TimeSpan.FromMinutes(-1));

        var logger = new TestLogger();
        var history = new GatedFakeHistoryStore();
        var persistence = CreatePersistence(history, logger, temp.Path, spoolStore);
        var statuses = new List<DictationStatus>();

        StartupRecoveryReplayCoordinator? coordinator = null;
        var callbackCalls = 0;
        var yieldingEngine = new CallbackEngine(async (_, ct) =>
        {
            callbackCalls++;
            if (callbackCalls == 1)
            {
                await Task.CompletedTask;
                return "first orphan saved";
            }

            // Trigger live-dictation yield while the 2nd orphan starts ASR: cancels ASR without deleting 2nd spool.
            coordinator!.RequestYieldBetweenItems();
            ct.ThrowIfCancellationRequested();
            return "never saved";
        });

        coordinator = CreateReplayCoordinator(
            spoolStore,
            () => yieldingEngine,
            persistence,
            logger,
            statuses.Add,
            minimumSpokenSamples: RecoverySpoolConstants.MinimumSpokenSamples);

        var yieldSummary = await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        Assert.True(yieldSummary.YieldedToLiveDictation, $"Expected replay to yield to live dictation, got {yieldSummary}.");
        Assert.Equal(1, yieldSummary.SavedCount);
        var remaining = Assert.Single(new RecoverySpoolStore(temp.Path).ListOrphanSpools());
        Assert.Equal(second, remaining.SessionId);

        // Now test Discard action on the remaining item while ASR holds.
        var heldEngine = new HeldEngine();
        var discardCoordinator = CreateReplayCoordinator(
            spoolStore,
            () => heldEngine,
            persistence,
            logger,
            statuses.Add,
            minimumSpokenSamples: RecoverySpoolConstants.MinimumSpokenSamples);

        var replayTask = discardCoordinator.ReplayPendingSpoolsAsync();
        await heldEngine.Entered.Task.WaitAsync(TestTimeout);
        var discarded = await discardCoordinator.DiscardActiveAsync().WaitAsync(TestTimeout);
        Assert.True(
            discarded,
            $"Expected DiscardActiveAsync to delete active orphan spool '{remaining.FilePath}'; orphansRemaining={new RecoverySpoolStore(temp.Path).ListOrphanSpools().Count}.");

        var discardSummary = await replayTask.WaitAsync(TestTimeout);
        Assert.True(
            discardSummary.DiscardedCount == 1,
            $"Expected DiscardedCount == 1, got {discardSummary}.");
        Assert.Empty(new RecoverySpoolStore(temp.Path).ListOrphanSpools());
        Assert.True(
            logger.Codes.Contains(AppEventCode.RecoveryTextCleared),
            "Expected AppEventCode.RecoveryTextCleared to be logged on discard.");
    }

    [Fact]
    public async Task StartupRecoveryReplayCoordinatorDiscardSerializesConcurrentDeleteWithReplayCancellation()
    {
        using var temp = new TempFolder();
        var writerStore = new RecoverySpoolStore(temp.Path);
        _ = await WriteOrphanSpoolAsync(writerStore, sampleCount: 12_000, "en", TimeSpan.FromMinutes(-2));

        var heldEngine = new CancellationTrackingHeldEngine();
        var replayStore = new CrossProcessSimSpoolStore(temp.Path);
        var spyStore = new SerializedDeleteSpySpoolStore(replayStore, () => heldEngine.Exited.Task.WaitAsync(TestTimeout));
        var logger = new TestLogger();
        var persistence = CreatePersistence(new GatedFakeHistoryStore(), logger, temp.Path, spyStore);
        var statuses = new List<DictationStatus>();

        using var coordinator = CreateReplayCoordinator(
            (IRecoverySpoolStore)spyStore,
            () => heldEngine,
            persistence,
            logger,
            statuses.Add,
            minimumSpokenSamples: RecoverySpoolConstants.MinimumSpokenSamples);

        var replayTask = coordinator.ReplayPendingSpoolsAsync();
        await heldEngine.Entered.Task.WaitAsync(TestTimeout);

        // Caller enters DeleteFileAsync while holding _discardDeleteGate, waiting for replay's
        // TranscribeAsync to exit on cancellation so both caller and replay contend on discard cleanup.
        var discarded = await coordinator.DiscardActiveAsync().WaitAsync(TestTimeout);
        Assert.True(
            discarded,
            $"Expected coordinated DiscardActiveAsync to report true; deleteCalls={spyStore.DeleteCallCount}, maxConcurrentDeletes={spyStore.MaxConcurrentDeletes}.");

        var summary = await replayTask.WaitAsync(TestTimeout);
        Assert.True(
            summary.DiscardedCount == 1,
            $"Expected DiscardedCount == 1 after concurrent cancellation, got {summary}.");
        Assert.True(
            spyStore.DeleteCallCount == 1,
            $"Expected single serialized spool delete call across caller and replay, observed {spyStore.DeleteCallCount}.");
        Assert.True(
            spyStore.MaxConcurrentDeletes == 1,
            $"Expected DeleteFileAsync concurrency == 1, observed {spyStore.MaxConcurrentDeletes}.");
        Assert.Empty(new RecoverySpoolStore(temp.Path).ListOrphanSpools());
        Assert.Contains(AppEventCode.RecoveryTextCleared, logger.Codes);
    }

    [Fact]
    public async Task ExitDuringFinalizationCompletesInsideGraceWindowAndPreservesSpoolWhenBudgetExpires()
    {
        using var temp = new TempFolder();
        var spoolDir = Path.Combine(temp.Path, RecoverySpoolConstants.DirectoryName);
        var spoolStore = new RecoverySpoolStore(spoolDir);
        var logger = new TestLogger();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero));

        // Part A: Mid-take exit completes within the bounded window without prematurely cancelling ASR.
        {
            var world = BuildHarness(spoolStore, clock, logger, new HeldEngine("finished inside grace"));
            await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed);
            world.Capture.EmitLiveAudio(CreateSineSamples(16_000, 0.4f));
            world.HoldEngine.Hold = true;
            var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
            await world.HoldEngine.Entered.Task.WaitAsync(TestTimeout);

            var lifetime = BuildExitLifetime(world, clock);
            var exitTask = lifetime.ExitAsync();

            // Advance 2 seconds (well inside 9s window) then release engine cleanly.
            clock.Advance(TimeSpan.FromSeconds(2));
            world.HoldEngine.Release();

            var report = await exitTask.WaitAsync(TestTimeout);
            await release.WaitAsync(TestTimeout);
            Assert.True(report.Clean);
            Assert.False(world.HoldEngine.WasCancelled);
            Assert.Single(world.History.Added);
            Assert.Empty(new RecoverySpoolStore(spoolDir).ListOrphanSpools());
        }

        // Part B: Finalization exceeding 9s window cancels ASR cleanly AND keeps encrypted spool on disk for next launch!
        {
            var spoolDir2 = Path.Combine(temp.Path, "partB-spools");
            var spoolStore2 = new RecoverySpoolStore(spoolDir2);
            var world = BuildHarness(spoolStore2, clock, logger, new HeldEngine("stuck in long asr"));
            await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed);
            world.Capture.EmitLiveAudio(CreateSineSamples(16_000, 0.4f));
            world.HoldEngine.Hold = true;
            var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
            await world.HoldEngine.Entered.Task.WaitAsync(TestTimeout);

            var lifetime = BuildExitLifetime(world, clock);
            var exitTask = lifetime.ExitAsync();
            await clock.WhenTimerRegisteredAsync().WaitAsync(TestTimeout);

            // Advance past 9s preservation grace so CancelProcessing runs and preserves the encrypted spool.
            clock.Advance(ApplicationLifetime.MaxDictationPreservationWindow + TimeSpan.FromMilliseconds(50));

            var report = await exitTask.WaitAsync(TestTimeout);
            Assert.True(report.Clean);
            Assert.True(world.HoldEngine.WasCancelled);
            Assert.Empty(world.History.Added);

            // Encrypted spool survived exit intact on disk and replays cleanly on next launch!
            var relaunchedSpools = new RecoverySpoolStore(spoolDir2);
            var orphan = Assert.Single(relaunchedSpools.ListOrphanSpools());
            Assert.Equal(16_000, orphan.SampleCount);

            var replayCoordinator = CreateReplayCoordinator(
                relaunchedSpools,
                () => new CountingEngine("salvaged on next launch"),
                CreatePersistence(world.History, logger, temp.Path, relaunchedSpools),
                logger,
                _ => { },
                RecoverySpoolConstants.MinimumSpokenSamples);
            var replayed = await replayCoordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
            Assert.Equal(1, replayed.SavedCount);
            Assert.Equal("salvaged on next launch", Assert.Single(world.History.Added).Text);
            Assert.Empty(relaunchedSpools.ListOrphanSpools());
        }
    }

    [Fact]
    public void PasteRevealPatienceMaxCapRaisedTo2500MsAndGrowsSlowlyDecays()
    {
        Assert.Equal(2_500, PasteRevealPatience.CapMilliseconds);
        var patience = new PasteRevealPatience();
        var floor = TimeSpan.FromMilliseconds(200);
        var token = patience.RecordDispatch("code");
        Assert.True(patience.RecordSighting(token, revealMilliseconds: 1_800, floor));
        var nextDelay = patience.GetSettleDelay("code", floor);
        Assert.Equal(2_500, nextDelay.TotalMilliseconds);
    }

    [Fact]
    public async Task CheckedMissRetainsUnmarkedClipboardAbortsGiveBackAndDrainsCleanlyOnSuccess()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero));

        // 1. Checked-miss NotObserved on eligible target aborts GiveBack, rewrites unmarked, surfaces notice.
        {
            var ownership = new ClipboardBoardOwnership();
            var tracker = new ClipboardCleanupTracker(ownership, clock);
            var restoreCount = 0;
            var rewriteCount = 0;
            ClipboardCleanupOutcome? captured = null;
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            tracker.SchedulePostPaste(new PendingPostPasteCleanup
            {
                Request = DummyCommitRequest(TextTargetKind.StandardEdit, isScreenDerived: false),
                EligibleForCheckedMissRetention = true,
                SnapshotPresent = true,
                OwnedSequence = 42,
                FallbackText = "dictated words",
                SettleDelay = TimeSpan.FromMilliseconds(200),
                SettleFloor = TimeSpan.FromMilliseconds(200),
                ObserveArrivalAsync = _ => Task.FromResult((PasteArrivalStatus.NotObserved, 240)),
                IsSequenceStillOurs = () => true,
                RestoreClipboardAsync = () =>
                {
                    restoreCount++;
                    return Task.FromResult((true, false));
                },
                RewriteUnmarkedFallbackAsync = () =>
                {
                    rewriteCount++;
                    return Task.FromResult((true, true));
                },
                OnCompleted = outcome =>
                {
                    captured = outcome;
                    settled.TrySetResult();
                },
            });

            Assert.True(tracker.HasPendingCleanup);
            await clock.WhenTimerRegisteredAsync().WaitAsync(TestTimeout);
            clock.Advance(TimeSpan.FromMilliseconds(200));

            Assert.True(await tracker.DrainAsync(TestTimeout));
            await settled.Task.WaitAsync(TestTimeout);
            Assert.Equal(0, restoreCount);
            Assert.Equal(1, rewriteCount);
            Assert.NotNull(captured);
            Assert.True(captured!.RetainedOnClipboard);
            Assert.False(captured.ClipboardRestored);
        }

        // 2. Confirmed paste runs GiveBack AFTER ObserveArrivalAsync and drains cleanly on shutdown.
        {
            var ownership = new ClipboardBoardOwnership();
            var tracker = new ClipboardCleanupTracker(ownership, clock);
            var order = new List<string>();
            ClipboardCleanupOutcome? captured = null;

            tracker.SchedulePostPaste(new PendingPostPasteCleanup
            {
                Request = DummyCommitRequest(TextTargetKind.StandardEdit, isScreenDerived: false),
                EligibleForCheckedMissRetention = true,
                SnapshotPresent = true,
                OwnedSequence = 99,
                FallbackText = "dictated words",
                SettleDelay = TimeSpan.FromMilliseconds(200),
                SettleFloor = TimeSpan.FromMilliseconds(200),
                ObserveArrivalAsync = _ =>
                {
                    order.Add("observe");
                    return Task.FromResult((PasteArrivalStatus.Confirmed, 210));
                },
                IsSequenceStillOurs = () => true,
                RestoreClipboardAsync = () =>
                {
                    order.Add("giveback");
                    return Task.FromResult((true, false));
                },
                RewriteUnmarkedFallbackAsync = () =>
                {
                    order.Add("rewrite");
                    return Task.FromResult((false, false));
                },
                OnCompleted = outcome => captured = outcome,
            });

            await clock.WhenTimerRegisteredAsync().WaitAsync(TestTimeout);
            clock.Advance(TimeSpan.FromMilliseconds(200));
            Assert.True(await tracker.DrainAsync(TestTimeout));
            Assert.Equal(["observe", "giveback"], order);
            Assert.NotNull(captured);
            Assert.True(captured!.ClipboardRestored);
            Assert.False(captured.RetainedOnClipboard);
        }
    }

    /// <summary>
    /// A pasted text that carries changes read from the screen does not stay on the clipboard: the words as said
    /// take its place. A window that has not answered still has to read it, so it is left there (#810).
    /// </summary>
    [Theory]
    [InlineData(PasteArrivalStatus.Confirmed, false, 1)]
    [InlineData(PasteArrivalStatus.Confirmed, true, 0)]
    [InlineData(PasteArrivalStatus.TargetNotResponding, false, 0)]
    public async Task AKeptClipboardDoesNotKeepWhatWasReadFromTheScreen(
        PasteArrivalStatus arrival,
        bool givenBack,
        int replacements)
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero));
        var tracker = new ClipboardCleanupTracker(new ClipboardBoardOwnership(), clock);
        var replaced = 0;

        tracker.SchedulePostPaste(new PendingPostPasteCleanup
        {
            Request = DummyCommitRequest(TextTargetKind.StandardEdit, isScreenDerived: false),
            EligibleForCheckedMissRetention = false,
            SnapshotPresent = givenBack,
            OwnedSequence = 7,
            FallbackText = "words as said",
            SettleDelay = TimeSpan.FromMilliseconds(200),
            SettleFloor = TimeSpan.FromMilliseconds(200),
            ObserveArrivalAsync = _ => Task.FromResult((arrival, 200)),
            IsSequenceStillOurs = () => true,
            RestoreClipboardAsync = () => Task.FromResult((true, false)),
            RewriteUnmarkedFallbackAsync = () => Task.FromResult((false, false)),
            ReplaceScreenTextAsync = () =>
            {
                replaced++;
                return Task.CompletedTask;
            },
        });

        await clock.WhenTimerRegisteredAsync().WaitAsync(TestTimeout);
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.True(await tracker.DrainAsync(TestTimeout));

        Assert.Equal(replacements, replaced);
    }

    [Fact]
    public async Task QuickAddBeginTakeoverPreemptsPendingCleanupRestoringSnapshotAndHoldsLease()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero));
        var ownership = new ClipboardBoardOwnership();
        var tracker = new ClipboardCleanupTracker(ownership, clock);
        var restored = 0;
        ClipboardCleanupOutcome? captured = null;

        tracker.SchedulePostPaste(new PendingPostPasteCleanup
        {
            Request = DummyCommitRequest(TextTargetKind.Browser, isScreenDerived: false),
            EligibleForCheckedMissRetention = true,
            SnapshotPresent = true,
            OwnedSequence = 55,
            FallbackText = "pasted text",
            SettleDelay = TimeSpan.FromMilliseconds(500),
            SettleFloor = TimeSpan.FromMilliseconds(350),
            ObserveArrivalAsync = ct => Task.Delay(TimeSpan.FromSeconds(1), clock, ct).ContinueWith(_ => (PasteArrivalStatus.NotObserved, 0), CancellationToken.None),
            IsSequenceStillOurs = () => true,
            RestoreClipboardAsync = () =>
            {
                Interlocked.Increment(ref restored);
                return Task.FromResult((true, false));
            },
            RewriteUnmarkedFallbackAsync = () => Task.FromResult((false, false)),
            OnCompleted = outcome => captured = outcome,
        });

        await clock.WhenTimerRegisteredAsync().WaitAsync(TestTimeout);

        // QuickAdd calls BeginTakeoverAsync without advancing the 500ms timer: must preempt immediately & restore snapshot!
        await using var lease = await ownership.BeginTakeoverAsync().WaitAsync(TestTimeout);
        Assert.Equal(1, Volatile.Read(ref restored));
        Assert.NotNull(captured);
        Assert.True(captured!.Preempted);
        Assert.True(captured.ClipboardRestored);
        Assert.False(tracker.HasPendingCleanup);

        // While QuickAdd holds the takeover lease across its 400ms copy window, stale cleanup restores are rejected.
        Assert.Null(await ownership.TryBeginRestoreAsync(0));
    }

    [Fact]
    public void DeliveryClipboardDiagnosticsSuppressesDeclinedLogWhileCleanupPending()
    {
        var deferred = new DeliveryResult(
            DictationSessionId.Create(),
            Delivered: true,
            ClipboardFallback: false,
            Route: TextDeliveryRoute.ClipboardPaste,
            ClipboardRestored: false,
            ClipboardCleanupPending: true);
        Assert.Null(DeliveryClipboardDiagnostics.EntryFor(deferred, DateTimeOffset.UtcNow));

        var declined = deferred with { ClipboardCleanupPending = false };
        var entry = DeliveryClipboardDiagnostics.EntryFor(declined, DateTimeOffset.UtcNow);
        Assert.NotNull(entry);
        Assert.Equal(AppEventCode.TextDeliveryClipboardRestoreDeclined, entry!.Event);
    }

    [Fact]
    public async Task StartupReplayPreservesExistingRecoveryTextAppliesLanguageAndPersistsSafely()
    {
        // 1. Recovering pill stays open (no fixed auto-dwell) while replay is active so Discard stays reachable.
        var recoveringDef = OverlayPillCatalog.Resolve(DictationStatus.Recovering());
        Assert.False(recoveringDef.AutoDwells);

        using var temp = new TempFolder();
        var spoolStore = new RecoverySpoolStore(temp.Path);
        Assert.False(spoolStore.HasCandidateFiles());

        var orphanId = await WriteOrphanSpoolAsync(spoolStore, sampleCount: 16_000, "fr");
        Assert.True(new RecoverySpoolStore(temp.Path).HasCandidateFiles());

        // 2. Successful History replay does NOT overwrite an unrelated pending Home recovery copy.
        var logger = new TestLogger();
        var existingRecord = new RecoveryTextRecord(DictationSessionId.Create(), DateTimeOffset.UtcNow, "existing home copy");
        var recoveryStore = new InMemoryRecoveryTextStore();
        await recoveryStore.SaveAsync(existingRecord);
        var history = new GatedFakeHistoryStore();
        var persistence = new SessionPersistence(
            recoveryStore,
            history,
            logger,
            TimeProvider.System,
            () => HistoryPreferences.Default,
            new NullPersistenceEffects(),
            audioArchive: null,
            recoverySpoolStore: spoolStore);
        persistence.AdoptStartupRecovery(new RecoveryTextLoadResult(RecoveryTextLoadStatus.Found, existingRecord));

        var seenLanguages = new List<string?>();
        string? activeOverride = null;
        var engine = new CallbackEngine((_, _) =>
        {
            seenLanguages.Add(activeOverride);
            return Task.FromResult("replayed french");
        });
        var finalizer = new TranscriptFinalizer(
            new DeterministicTextPipeline(),
            new PolishExecutor(new NullAdmission(), new NullFinalizationEffects(), () => []),
            new NullFinalizationEffects(),
            new SnippetExpansionStage(new SnippetExpander(), TimeProvider.System, () => System.Globalization.CultureInfo.InvariantCulture, _ => Task.FromResult<string?>(null), TimeSpan.FromSeconds(1)));
        var coordinator = new StartupRecoveryReplayCoordinator(
            new CrossProcessSimSpoolStore(spoolStore.DirectoryPath),
            () => engine,
            finalizer,
            persistence,
            () => new FinalizationOptions([], DeterministicTextOptions.From(DictationPreferences.Default), SnippetVocabulary.Empty, null),
            () => HistoryPreferences.Default,
            () => DictationPreferences.Default with { WhisperLanguage = "es" },
            logger,
            TimeProvider.System,
            RecoveryReplayStatusCallbacks.FromStatusSink(_ => { }),
            () => false,
            RecoverySpoolConstants.MinimumSpokenSamples,
            applyLanguageSnapshot: prefs => activeOverride = prefs?.WhisperLanguage);

        var summary = await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        Assert.Equal(1, summary.SavedCount);
        Assert.Equal(["fr"], seenLanguages);
        Assert.Null(activeOverride);
        Assert.Equal("existing home copy", persistence.PendingRecord?.Text);
        Assert.Equal("existing home copy", (await recoveryStore.LoadAsync()).Record?.Text);
        Assert.Contains(orphanId, new[] { orphanId });

        // 3. When History is disabled and durable recovery-text persistence is refused, spool stays on disk!
        var secondId = await WriteOrphanSpoolAsync(spoolStore, sampleCount: 16_000, "de");
        var disabledHistoryPersistence = new SessionPersistence(
            recoveryStore,
            history,
            logger,
            TimeProvider.System,
            () => HistoryPreferences.Default with { IsEnabled = false },
            new NullPersistenceEffects(),
            audioArchive: null,
            recoverySpoolStore: spoolStore)
        {
            CanPersistRecovery = false,
        };
        var unpersistedCoordinator = new StartupRecoveryReplayCoordinator(
            new CrossProcessSimSpoolStore(spoolStore.DirectoryPath),
            () => engine,
            finalizer,
            disabledHistoryPersistence,
            () => new FinalizationOptions([], DeterministicTextOptions.From(DictationPreferences.Default), SnippetVocabulary.Empty, null),
            () => HistoryPreferences.Default with { IsEnabled = false },
            () => DictationPreferences.Default,
            logger,
            TimeProvider.System,
            RecoveryReplayStatusCallbacks.FromStatusSink(_ => { }),
            () => false,
            RecoverySpoolConstants.MinimumSpokenSamples);
        var unpersistedSummary = await unpersistedCoordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        Assert.Equal(1, unpersistedSummary.FailedCount);
        Assert.Equal(0, unpersistedSummary.SavedCount);
        // Rescued words keep the card's earlier-run wording (#646).
        Assert.False(disabledHistoryPersistence.PendingRecord!.HeldThisRun);
        var kept = Assert.Single(new RecoverySpoolStore(temp.Path).ListOrphanSpools());
        Assert.Equal(secondId, kept.SessionId);
    }

    [Fact]
    public async Task DictationsHeldWhileHistoryWasDamagedArriveOnceAndTheirRecordingsGo()
    {
        using var temp = new TempFolder();
        var database = Path.Combine(temp.Path, "history.db");
        File.WriteAllText(database, "This is a text file, not a database.");
        var spoolStore = new RecoverySpoolStore(Path.Combine(temp.Path, "spools"));
        await WriteOrphanSpoolAsync(spoolStore, sampleCount: 16_000, "en");
        await WriteOrphanSpoolAsync(spoolStore, sampleCount: 16_000, "en");
        using var history = new SqliteHistoryStore(database);
        var logger = new TestLogger();
        var finalizer = new TranscriptFinalizer(
            new DeterministicTextPipeline(),
            new PolishExecutor(new NullAdmission(), new NullFinalizationEffects(), () => []),
            new NullFinalizationEffects(),
            new SnippetExpansionStage(new SnippetExpander(), TimeProvider.System, () => System.Globalization.CultureInfo.InvariantCulture, _ => Task.FromResult<string?>(null), TimeSpan.FromSeconds(1)));
        var coordinator = new StartupRecoveryReplayCoordinator(
            new CrossProcessSimSpoolStore(spoolStore.DirectoryPath),
            () => new CountingEngine("held while damaged"),
            finalizer,
            CreatePersistence(history, logger, temp.Path, spoolStore),
            () => new FinalizationOptions([], DeterministicTextOptions.From(DictationPreferences.Default), SnippetVocabulary.Empty, null),
            () => HistoryPreferences.Default,
            () => DictationPreferences.Default,
            logger,
            TimeProvider.System,
            RecoveryReplayStatusCallbacks.FromStatusSink(_ => { }),
            () => false,
            RecoverySpoolConstants.MinimumSpokenSamples);

        var first = await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        var second = await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);

        Assert.Equal((2, 0), (first.SavedCount, second.SavedCount));
        Assert.Equal(2, (await history.LoadAsync(0, DateTimeOffset.UtcNow)).Entries.Count);
        Assert.Empty(spoolStore.ListOrphanSpools());
    }

    [Fact]
    public async Task Round2P1WriteFailureSettlesCompletionsDiscardRevertsHistoryAndHomeCopySurvives()
    {
        // 1. Failing underlying stream settles FlushAsync & MarkFinalizingAsync without hanging AND FlushAndFinalize catches cleanly.
        using var temp = new TempFolder();
        var spoolDir = Path.Combine(temp.Path, "fail-spools");
        var failingStream = new FailingWriteStream(failOnFlushCount: 1);
        var store = new RecoverySpoolStore(
            spoolDir,
            path => new WrappedFailingFileStream(path, failingStream));
        var sessionId = DictationSessionId.Create();
        var writer = await store.OpenSessionAsync(
            new RecoverySpoolHeader(sessionId, 16_000, 1, "en", AutoLanguageDetection: false, DateTimeOffset.UtcNow),
            canPersistRecovery: true);
        Assert.NotNull(writer);

        writer!.EnqueueSamples(CreateSineSamples(4_000, 0.25f));
        await Assert.ThrowsAsync<IOException>(() => writer.MarkFinalizingAsync().WaitAsync(TestTimeout));
        await Assert.ThrowsAsync<IOException>(() => writer.FlushAsync().WaitAsync(TestTimeout));
        await writer.DisposeAsync().AsTask().WaitAsync(TestTimeout);

        // Verify SessionPersistence.FlushAndFinalizeAudioSpoolAsync isolates write failure without crashing release.
        var logger = new TestLogger();
        var history = new GatedFakeHistoryStore();
        var failPersistence = new SessionPersistence(
            new InMemoryRecoveryTextStore(),
            history,
            logger,
            TimeProvider.System,
            () => HistoryPreferences.Default,
            new NullPersistenceEffects(),
            audioArchive: null,
            recoverySpoolStore: store);
        var id2 = DictationSessionId.Create();
        failingStream.Reset(failOnFlushCount: 1);
        await failPersistence.CommitOrOpenAudioSpoolAsync(id2, DictationPreferences.Default, canPersistRecovery: true);
        await failPersistence.FlushAndFinalizeAudioSpoolAsync(id2).WaitAsync(TestTimeout);
        Assert.Contains(AppEventCode.RecoveryTextUnavailable, logger.Codes);

        // 2. Discard during an in-flight History save reverts/suppresses the committed entry & deletes the spool.
        var replayDir = Path.Combine(temp.Path, "discard-race");
        var replayStore = new RecoverySpoolStore(replayDir);
        var discardId = await WriteOrphanSpoolAsync(replayStore, sampleCount: 16_000, "en");
        var gatedHistory = new GatedFakeHistoryStore();
        var racePersistence = CreatePersistence(gatedHistory, logger, temp.Path, replayStore);
        var fastEngine = new CountingEngine("raced transcript");
        var finalizer = new TranscriptFinalizer(
            new DeterministicTextPipeline(),
            new PolishExecutor(new NullAdmission(), new NullFinalizationEffects(), () => []),
            new NullFinalizationEffects(),
            new SnippetExpansionStage(new SnippetExpander(), TimeProvider.System, () => System.Globalization.CultureInfo.InvariantCulture, _ => Task.FromResult<string?>(null), TimeSpan.FromSeconds(1)));
        var discardCoordinator = new StartupRecoveryReplayCoordinator(
            new CrossProcessSimSpoolStore(replayStore.DirectoryPath),
            () => fastEngine,
            finalizer,
            racePersistence,
            () => new FinalizationOptions([], DeterministicTextOptions.From(DictationPreferences.Default), SnippetVocabulary.Empty, null),
            () => HistoryPreferences.Default,
            () => DictationPreferences.Default,
            logger,
            TimeProvider.System,
            RecoveryReplayStatusCallbacks.FromStatusSink(_ => { }),
            () => false,
            RecoverySpoolConstants.MinimumSpokenSamples);

        gatedHistory.BlockNextAdd();
        var replayTask = discardCoordinator.ReplayPendingSpoolsAsync();
        await gatedHistory.AddEntered.Task.WaitAsync(TestTimeout);
        Assert.True(await discardCoordinator.DiscardActiveAsync().WaitAsync(TestTimeout));
        gatedHistory.ReleaseNextAdd();

        var discardSummary = await replayTask.WaitAsync(TestTimeout);
        Assert.Equal(1, discardSummary.DiscardedCount);
        Assert.Equal(0, discardSummary.SavedCount);
        Assert.Empty(gatedHistory.Added);
        Assert.Empty(new RecoverySpoolStore(replayDir).ListOrphanSpools());
        _ = discardId;

        // 3. When History is disabled AND Home already holds pending recovery, replay preserves BOTH Home copy and orphan spool.
        var homeDir = Path.Combine(temp.Path, "home-preserve");
        var homeStore = new RecoverySpoolStore(homeDir);
        var homeOrphanId = await WriteOrphanSpoolAsync(homeStore, sampleCount: 16_000, "en");
        var recoveryTextStore = new InMemoryRecoveryTextStore();
        var priorHome = new RecoveryTextRecord(DictationSessionId.Create(), DateTimeOffset.UtcNow, "earlier unsaved dictation");
        await recoveryTextStore.SaveAsync(priorHome);
        var disabledHistory = new GatedFakeHistoryStore();
        var homePersistence = new SessionPersistence(
            recoveryTextStore,
            disabledHistory,
            logger,
            TimeProvider.System,
            () => HistoryPreferences.Default with { IsEnabled = false },
            new NullPersistenceEffects(),
            audioArchive: null,
            recoverySpoolStore: homeStore);
        homePersistence.AdoptStartupRecovery(new RecoveryTextLoadResult(RecoveryTextLoadStatus.Found, priorHome));

        var homeCoordinator = new StartupRecoveryReplayCoordinator(
            new CrossProcessSimSpoolStore(homeStore.DirectoryPath),
            () => fastEngine,
            finalizer,
            homePersistence,
            () => new FinalizationOptions([], DeterministicTextOptions.From(DictationPreferences.Default), SnippetVocabulary.Empty, null),
            () => HistoryPreferences.Default with { IsEnabled = false },
            () => DictationPreferences.Default,
            logger,
            TimeProvider.System,
            RecoveryReplayStatusCallbacks.FromStatusSink(_ => { }),
            () => false,
            RecoverySpoolConstants.MinimumSpokenSamples);
        var homeSummary = await homeCoordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        Assert.Equal(0, homeSummary.SavedCount);
        Assert.Equal("earlier unsaved dictation", homePersistence.PendingRecord?.Text);
        Assert.Equal("earlier unsaved dictation", (await recoveryTextStore.LoadAsync()).Record?.Text);
        var untouched = Assert.Single(new RecoverySpoolStore(homeDir).ListOrphanSpools());
        Assert.Equal(homeOrphanId, untouched.SessionId);
    }

    private sealed class FailingWriteStream(int failOnFlushCount) : Stream
    {
        private int _flushCalls;
        private int _failAt = failOnFlushCount;
        public void Reset(int failOnFlushCount)
        {
            _flushCalls = 0;
            _failAt = failOnFlushCount;
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush()
        {
            if (Interlocked.Increment(ref _flushCalls) > _failAt)
            {
                throw new IOException("Simulated spool write failure.");
            }
        }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    private sealed class WrappedFailingFileStream(string path, FailingWriteStream faultOracle) : Stream
    {
        private readonly MemoryStream _inner = new();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => faultOracle.Flush();
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _ = path;
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    // THE END OF THE WAIT (#520). One rule: the old clipboard never comes back while the paste may still
    // be on its way. Times are the injected clock's, so none of these waits for real.

    [Fact]
    public async Task ArrivalWatchEndsAtOnceWhenTheWordsAreThereAndKeepsReadingWhenTheyAreNot()
    {
        var there = await WatchAsync(_ => PasteArrivalStatus.Confirmed, _ => TargetWindowReply.Answers);
        Assert.Equal(PasteArrivalStatus.Confirmed, there.Status);
        Assert.Equal(TimeSpan.Zero, there.Elapsed);

        var late = await WatchAsync(
            at => at < TimeSpan.FromSeconds(1.5) ? PasteArrivalStatus.NotObserved : PasteArrivalStatus.Confirmed,
            _ => TargetWindowReply.Answers);
        Assert.Equal(PasteArrivalStatus.Confirmed, late.Status);
        Assert.False(late.WasSilent);

        var never = await WatchAsync(_ => PasteArrivalStatus.NotObserved, _ => TargetWindowReply.Answers);
        Assert.Equal(PasteArrivalStatus.NotObserved, never.Status);
        Assert.True(never.Elapsed >= WindowsTextTargetAdapter.ArrivalNotThereLimit);
        Assert.True(never.Elapsed < TimeSpan.FromSeconds(2.5));

        // Moving to another window afterwards does not turn "not there" into "can't tell".
        var switched = await WatchAsync(
            at => at < TimeSpan.FromSeconds(1) ? PasteArrivalStatus.NotObserved : PasteArrivalStatus.Unreadable,
            _ => TargetWindowReply.Answers);
        Assert.Equal(PasteArrivalStatus.NotObserved, switched.Status);
    }

    [Fact]
    public async Task ArrivalWatchGivesUpAtOnceOnlyWhileAnUnreadableWindowAnswers()
    {
        var idle = await WatchAsync(_ => PasteArrivalStatus.Unreadable, _ => TargetWindowReply.Answers);
        Assert.Equal(PasteArrivalStatus.Unreadable, idle.Status);
        Assert.Equal(TimeSpan.Zero, idle.Elapsed);

        var frozenThenBack = await WatchAsync(
            _ => PasteArrivalStatus.Unreadable,
            at => at < TimeSpan.FromSeconds(3) ? TargetWindowReply.Silent : TargetWindowReply.Answers);
        Assert.Equal(PasteArrivalStatus.Unreadable, frozenThenBack.Status);
        Assert.True(frozenThenBack.WasSilent);
        Assert.True(frozenThenBack.Elapsed >= TimeSpan.FromSeconds(3) + WindowsTextTargetAdapter.ArrivalRecoveryMargin);

        var frozenThenThere = await WatchAsync(
            _ => PasteArrivalStatus.Confirmed,
            at => at < TimeSpan.FromSeconds(3) ? TargetWindowReply.Silent : TargetWindowReply.Answers);
        Assert.Equal(PasteArrivalStatus.Confirmed, frozenThenThere.Status);
        Assert.True(frozenThenThere.WasSilent);

        var frozen = await WatchAsync(_ => PasteArrivalStatus.Unreadable, _ => TargetWindowReply.Silent);
        Assert.Equal(PasteArrivalStatus.TargetNotResponding, frozen.Status);
        Assert.True(frozen.Elapsed >= WindowsTextTargetAdapter.ArrivalSilentLimit);

        var closed = await WatchAsync(
            _ => PasteArrivalStatus.NotObserved,
            at => at < TimeSpan.FromSeconds(1) ? TargetWindowReply.Answers : TargetWindowReply.Gone);
        Assert.Equal(PasteArrivalStatus.Unreadable, closed.Status);
    }

    [Fact]
    public async Task ArrivalWatchGivesTheMarginToAWindowThatStalledAfterTheRead()
    {
        // Answers, then misses the one ask that follows an unreadable read, then answers again.
        var asks = 0;
        var stalled = await WatchAsync(
            _ => PasteArrivalStatus.Unreadable,
            _ => ++asks == 2 ? TargetWindowReply.Silent : TargetWindowReply.Answers);
        Assert.Equal(PasteArrivalStatus.Unreadable, stalled.Status);
        Assert.True(stalled.WasSilent);
        Assert.True(stalled.Elapsed >= WindowsTextTargetAdapter.ArrivalRecoveryMargin);
    }

    [Fact]
    public async Task ArrivalWatchGivesTheMarginToAStallJustBeforeTheDeadline() =>
        await Task.Run(async () =>
        {
            var clock = new ManualClock(new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero));
            var started = clock.GetTimestamp();
            var readAt = TimeSpan.Zero;
            var asks = 0;
            var watch = WindowsTextTargetAdapter.WatchArrivalAsync(
                () =>
                {
                    // The read itself takes the watch past its two seconds.
                    readAt = WindowsTextTargetAdapter.ArrivalNotThereLimit;
                    return Task.FromResult(PasteArrivalStatus.Unreadable);
                },
                () => ++asks == 2 ? TargetWindowReply.Silent : TargetWindowReply.Answers,
                () => readAt + clock.GetElapsedTime(started),
                clock,
                CancellationToken.None);
            Assert.False(watch.IsCompleted);
            for (var step = 0; step < 200 && !watch.IsCompleted; step++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(10));
            }

            var (status, wasSilent) = await watch.WaitAsync(TestTimeout);
            Assert.Equal(PasteArrivalStatus.Unreadable, status);
            Assert.True(wasSilent);
            Assert.True(clock.GetElapsedTime(started) >= WindowsTextTargetAdapter.ArrivalRecoveryMargin);
        });

    [Fact]
    public async Task ArrivalWatchWaitsOutAReadThatNeverAnswers()
    {
        var stuck = new TaskCompletionSource<PasteArrivalStatus>();
        var hanging = await WatchReadsAsync(_ => stuck.Task, _ => TargetWindowReply.Answers);
        Assert.Equal(PasteArrivalStatus.BudgetExhausted, hanging.Status);
        Assert.True(hanging.Elapsed >= WindowsTextTargetAdapter.ArrivalNotThereLimit);

        var earlierReadStillOut = await WatchReadsAsync(_ => null, _ => TargetWindowReply.Answers);
        Assert.Equal(PasteArrivalStatus.BudgetExhausted, earlierReadStillOut.Status);
    }

    [Fact]
    public async Task ArrivalWatchStopsWhenTheCleanupIsCancelled()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero));
        using var cancel = new CancellationTokenSource();
        var watch = Task.Run(() => WindowsTextTargetAdapter.WatchArrivalAsync(
            () => Task.FromResult(PasteArrivalStatus.NotObserved),
            () => TargetWindowReply.Answers,
            () => TimeSpan.Zero,
            clock,
            cancel.Token));
        await clock.WhenTimerRegisteredAsync().WaitAsync(TestTimeout);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.WaitAsync(TestTimeout));
    }

    [Fact]
    public void TheExitDrainOutlastsTheLongestLookAtAPaste() =>
        Assert.True(
            WindowsTextTargetAdapter.ArrivalSilentLimit + TimeSpan.FromSeconds(1)
                < ApplicationLifetime.MaxDictationPreservationWindow);

    [Fact]
    public async Task AWindowThatNeverAnsweredKeepsTheWordsForEveryKindOfTargetWithoutRewritingThem()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero));
        var tracker = new ClipboardCleanupTracker(new ClipboardBoardOwnership(), clock);
        var touched = 0;
        ClipboardCleanupOutcome? captured = null;

        tracker.SchedulePostPaste(new PendingPostPasteCleanup
        {
            Request = DummyCommitRequest(TextTargetKind.Terminal, isScreenDerived: false),
            EligibleForCheckedMissRetention = false,
            SnapshotPresent = true,
            OwnedSequence = 7,
            FallbackText = "dictated words",
            SettleDelay = TimeSpan.Zero,
            SettleFloor = TimeSpan.Zero,
            ObserveArrivalAsync = _ => Task.FromResult((PasteArrivalStatus.TargetNotResponding, 5_000)),
            IsSequenceStillOurs = () => true,
            RestoreClipboardAsync = () =>
            {
                touched++;
                return Task.FromResult((true, false));
            },
            RewriteUnmarkedFallbackAsync = () =>
            {
                touched++;
                return Task.FromResult((true, true));
            },
            OnCompleted = outcome => captured = outcome,
        });

        Assert.True(await tracker.DrainAsync(TestTimeout));
        Assert.Equal(0, touched);
        Assert.NotNull(captured);
        Assert.True(captured!.RetainedOnClipboard);
        Assert.False(captured.ClipboardRestored);
    }

    private static Task<(PasteArrivalStatus Status, bool WasSilent, TimeSpan Elapsed)> WatchAsync(
        Func<TimeSpan, PasteArrivalStatus> read,
        Func<TimeSpan, TargetWindowReply> window) =>
        WatchReadsAsync(at => Task.FromResult(read(at)), window);

    // Off the test's synchronization context, so each advance of the clock runs the watch to its next wait.
    private static Task<(PasteArrivalStatus Status, bool WasSilent, TimeSpan Elapsed)> WatchReadsAsync(
        Func<TimeSpan, Task<PasteArrivalStatus>?> read,
        Func<TimeSpan, TargetWindowReply> window) =>
        Task.Run(async () =>
        {
            var clock = new ManualClock(new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero));
            var started = clock.GetTimestamp();
            TimeSpan Since() => clock.GetElapsedTime(started);
            var watch = WindowsTextTargetAdapter.WatchArrivalAsync(
                () => read(Since()),
                () => window(Since()),
                Since,
                clock,
                CancellationToken.None);
            for (var step = 0; step < 2_000 && !watch.IsCompleted; step++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(10));
            }

            var (status, wasSilent) = await watch.WaitAsync(TestTimeout);
            return (status, wasSilent, Since());
        });

    private static TextCommitRequest DummyCommitRequest(TextTargetKind targetKind, bool isScreenDerived) => new(
        new ProcessedText(DictationSessionId.Create(), "dictated words"),
        new ProcessedText(DictationSessionId.Create(), "dictated words"),
        new TargetWindowId(100, 200, "test"),
        new CaretContext(
            new TargetWindowId(100, 200, "test"),
            "el1",
            targetKind,
            "before ",
            "",
            "",
            LeftReachedDocumentStart: false,
            RightReachedDocumentEnd: true,
            IsScreenDerived: isScreenDerived),
        targetKind,
        TextDeliveryOptions.Default);

    private static float[] CreateSineSamples(int count, float amplitude)
    {
        var samples = new float[count];
        for (var i = 0; i < count; i++)
        {
            samples[i] = amplitude * MathF.Sin(i * 0.1f);
        }

        return samples;
    }

    /// <summary>A rescue neither draws over a recording nor gives up on it: it says it is waiting and goes on after. Ref: #650.</summary>
    [Fact]
    public async Task ARescueWaitsForTheDictationAndGoesOnAfterIt()
    {
        using var temp = new TempFolder();
        await WriteOrphanSpoolAsync(new RecoverySpoolStore(temp.Path), sampleCount: 16_000, "en");
        var logger = new TestLogger();
        var statuses = new List<DictationStatus>();
        var history = new GatedFakeHistoryStore();
        var store = new RecoverySpoolStore(temp.Path);
        var dictating = true;
        using var coordinator = CreateReplayCoordinator(
            (IRecoverySpoolStore)store, () => new CountingEngine("rescued"), CreatePersistence(history, logger, temp.Path, store), logger, statuses.Add,
            RecoverySpoolConstants.MinimumSpokenSamples, isBusy: () => dictating);

        await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        Assert.Empty(statuses);
        Assert.True(coordinator.IsWaiting);

        dictating = false;
        await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        Assert.Single(history.Added);
        Assert.False(coordinator.IsWaiting);
    }

    [Fact]
    public async Task ARecordingThatKeepsFailingIsKeptSaidOnceAndTriedAgainAfterAnUpdate()
    {
        using var temp = new TempFolder();
        await WriteOrphanSpoolAsync(new RecoverySpoolStore(temp.Path), sampleCount: 16_000, "en");
        var logger = new TestLogger();
        var statuses = new List<DictationStatus>();
        var store = new RecoverySpoolStore(temp.Path);
        var reads = 0;
        var setup = "1.0|Parakeet";
        StartupRecoveryReplayCoordinator? coordinator = null;
        var engine = new CallbackEngine((_, _) =>
        {
            // The first try is cut short by a press of the record key, which is not a failed try.
            if (++reads == 1)
            {
                coordinator!.RequestYieldBetweenItems();
            }

            throw new TranscriptionEngineException(new AppError(AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: true));
        });
        coordinator = CreateReplayCoordinator(
            (IRecoverySpoolStore)store, () => engine, CreatePersistence(new GatedFakeHistoryStore(), logger, temp.Path, store), logger, statuses.Add,
            RecoverySpoolConstants.MinimumSpokenSamples, speechSetup: () => setup);

        for (var start = 0; start < 6; start++)
        {
            await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        }

        Assert.Equal(1 + RecoverySpoolConstants.MaximumFailedReplays, reads);
        Assert.Single(statuses, status => status.State == DictationOverlayState.Advisory);
        Assert.Single(new RecoverySpoolStore(temp.Path).ListOrphanSpools());

        setup = "1.1|Parakeet";
        await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        Assert.Equal(2 + RecoverySpoolConstants.MaximumFailedReplays, reads);
    }

    [Fact]
    public async Task ARecordingThatCannotBeReadBackIsKept()
    {
        using var temp = new TempFolder();
        await WriteOrphanSpoolAsync(new RecoverySpoolStore(temp.Path), sampleCount: 16_000, "en");
        var logger = new TestLogger();
        var store = new CrossProcessSimSpoolStore(temp.Path) { Unreadable = true };
        using var coordinator = CreateReplayCoordinator(
            (IRecoverySpoolStore)store, () => new CountingEngine("rescued"), CreatePersistence(new GatedFakeHistoryStore(), logger, temp.Path, store), logger, _ => { },
            RecoverySpoolConstants.MinimumSpokenSamples);

        Assert.Equal(1, (await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout)).FailedCount);
        Assert.Single(new RecoverySpoolStore(temp.Path).ListOrphanSpools());
    }

    [Fact]
    public async Task WithHistoryOffTheRecordingStaysWhileTheWordsAreOnlyOnTheCard()
    {
        using var temp = new TempFolder();
        await WriteOrphanSpoolAsync(new RecoverySpoolStore(temp.Path), sampleCount: 16_000, "en");
        var logger = new TestLogger();
        var statuses = new List<DictationStatus>();
        var store = new RecoverySpoolStore(temp.Path);
        var off = new HistoryPreferences(IsEnabled: false, RetentionDays: 30);
        var persistence = CreatePersistence(new GatedFakeHistoryStore(), logger, temp.Path, store, off);
        var engine = new CountingEngine("rescued words");
        using var coordinator = CreateReplayCoordinator(
            (IRecoverySpoolStore)store, () => engine, persistence, logger, statuses.Add,
            RecoverySpoolConstants.MinimumSpokenSamples, history: off);

        await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        Assert.Equal("Recovered your last recording. Copy it on the History page.", statuses[^1].Text);
        Assert.Single(new RecoverySpoolStore(temp.Path).ListOrphanSpools());

        // The next recording clears the card; the words return to it without a second read.
        await persistence.ClearRecoveryTextAsync();
        await coordinator.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout);
        Assert.True(persistence.HasPendingRecovery);
        // Put back, they are still words from an earlier run, and the card keeps its wording for them (#646).
        Assert.False(persistence.PendingRecord!.HeldThisRun);
        Assert.Equal(1, engine.Calls);

        // What Copy or Delete on the card does.
        await store.DeleteSessionAsync(persistence.PendingRecord!.SessionId);
        Assert.Empty(new RecoverySpoolStore(temp.Path).ListOrphanSpools());
    }

    [Fact]
    public async Task DiscardWithNothingBeingRescuedDeletesNothing()
    {
        using var temp = new TempFolder();
        await WriteOrphanSpoolAsync(new RecoverySpoolStore(temp.Path), sampleCount: 16_000, "en", TimeSpan.FromDays(-1));
        var logger = new TestLogger();
        var store = new RecoverySpoolStore(temp.Path);
        using var coordinator = CreateReplayCoordinator(
            (IRecoverySpoolStore)store, () => null, CreatePersistence(new GatedFakeHistoryStore(), logger, temp.Path, store), logger, _ => { },
            RecoverySpoolConstants.MinimumSpokenSamples);

        Assert.False(await coordinator.DiscardActiveAsync().WaitAsync(TestTimeout));
        Assert.Single(new RecoverySpoolStore(temp.Path).ListOrphanSpools());
    }

    [Fact]
    public async Task DeleteAllHistoryTakesKeptRecordingsAndCountsButNotTheOneBeingWritten()
    {
        using var temp = new TempFolder();
        await WriteOrphanSpoolAsync(new RecoverySpoolStore(temp.Path), sampleCount: 16_000, "en");
        var store = new RecoverySpoolStore(temp.Path);
        store.NoteFailedReplay(Assert.Single(store.ListOrphanSpools()).FilePath, "1.0|Parakeet");
        var spoken = DictationSessionId.Create();
        var writer = await store.OpenSessionAsync(
            new RecoverySpoolHeader(spoken, 16_000, 1, "en", false, DateTimeOffset.UtcNow), canPersistRecovery: true);

        await store.DeleteAllAsync(takeInHand: null);
        Assert.Equal(writer!.FilePath, Assert.Single(Directory.GetFiles(temp.Path)));

        // Closed, as while its take is transcribed: kept while that take is in hand.
        await writer.MarkFinalizingAsync();
        await writer.DisposeAsync();
        await store.DeleteAllAsync(spoken);
        Assert.Single(Directory.GetFiles(temp.Path));
        await store.DeleteAllAsync(takeInHand: null);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyingHistoryStopsTheWholeRescueFirst(bool asATakeIsPickedUp)
    {
        using var temp = new TempFolder();
        await WriteOrphanSpoolAsync(new RecoverySpoolStore(temp.Path), sampleCount: 16_000, "en");
        await WriteOrphanSpoolAsync(new RecoverySpoolStore(temp.Path), sampleCount: 16_000, "en");
        var store = new RecoverySpoolStore(temp.Path);
        var history = new GatedFakeHistoryStore();
        var logger = new TestLogger();
        var engine = new HeldEngine();
        StartupRecoveryReplayCoordinator? replay = null;
        Task? emptied = null;
        Task Empty() => replay!.WhileStoppedAsync(() => store.DeleteAllAsync(takeInHand: null));
        using var coordinator = CreateReplayCoordinator(
            (IRecoverySpoolStore)store, () => engine, CreatePersistence(history, logger, temp.Path, store), logger, _ => { },
            RecoverySpoolConstants.MinimumSpokenSamples,
            isBusy: () => { if (asATakeIsPickedUp) { emptied ??= Empty(); } return false; });
        replay = coordinator;

        var pass = coordinator.ReplayPendingSpoolsAsync();
        if (!asATakeIsPickedUp)
        {
            await engine.Entered.Task.WaitAsync(TestTimeout);
            emptied = Empty();
        }

        await pass.WaitAsync(TestTimeout);
        await emptied!.WaitAsync(TestTimeout);

        Assert.Empty(history.Added);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    /// <summary>The first press after a crash records at once, and a cancelled take written up behind it is not a second crash. Ref: #650, #635.</summary>
    [Fact]
    public async Task AfterACrashThePressRecordsAtOnceAndACancelledTakeIsNotTakenForTheCrash()
    {
        using var temp = new TempFolder();
        await WriteOrphanSpoolAsync(new RecoverySpoolStore(temp.Path), sampleCount: 16_000, "en");
        var store = new RecoverySpoolStore(temp.Path);
        Action<ReadOnlyMemory<float>>? sink = null;
        var world = ComposedSessionWorld.CreateWithSpool("the cancelled words", store, () => next => sink = next);
        world.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = true };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rescueEngine = new CallbackEngine(async (_, _) =>
        {
            entered.TrySetResult();
            await stuck.Task;
            return "the crashed words";
        });
        using var rescue = CreateReplayCoordinator(
            (IRecoverySpoolStore)store, () => rescueEngine, world.Persistence, new TestLogger(), _ => { },
            RecoverySpoolConstants.MinimumSpokenSamples);

        var first = rescue.ReplayPendingSpoolsAsync();
        await entered.Task.WaitAsync(TestTimeout);
        rescue.RequestYieldBetweenItems();
        world.Engine.Hold = true;
        await world.PressAsync().WaitAsync(TestTimeout);
        sink!.Invoke(FakeAudioCapture.Script((true, 2_000)));
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled).WaitAsync(TestTimeout);
        stuck.SetResult();
        await first.WaitAsync(TestTimeout);

        Assert.Equal(1, (await rescue.ReplayPendingSpoolsAsync().WaitAsync(TestTimeout)).FoundCount);
        world.Engine.Release();
        Assert.True(await world.Coordinator.WaitForInFlightOnExitAsync(TestTimeout));
        Assert.Equal(2, world.HistoryStore.Added.Count);
        Assert.Empty(new RecoverySpoolStore(temp.Path).ListOrphanSpools());
    }

    private static async Task<DictationSessionId> WriteOrphanSpoolAsync(
        RecoverySpoolStore store,
        int sampleCount,
        string languageCode,
        TimeSpan ageOffset = default)
    {
        var id = DictationSessionId.Create();
        var writer = await store.OpenSessionAsync(
            new RecoverySpoolHeader(
                id,
                16_000,
                1,
                languageCode,
                string.Equals(languageCode, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase),
                DateTimeOffset.UtcNow.Add(ageOffset)),
            canPersistRecovery: true);
        Assert.NotNull(writer);
        writer!.EnqueueSamples(CreateSineSamples(sampleCount, 0.35f));
        await writer.MarkFinalizingAsync().WaitAsync(TestTimeout);
        await writer.DisposeAsync().AsTask().WaitAsync(TestTimeout);

        // Simulate another process owning nothing in-process by reading from a fresh store in assertions.
        // Force clearing in-process tracking only for test simulation by recreating store when listing!
        return id;
    }

    private static SessionPersistence CreatePersistence(
        IHistoryStore history,
        TestLogger logger,
        string folder,
        IRecoverySpoolStore spoolStore,
        HistoryPreferences? preferences = null) =>
        new(
            new InMemoryRecoveryTextStore(),
            history,
            logger,
            TimeProvider.System,
            () => preferences ?? HistoryPreferences.Default,
            new NullPersistenceEffects(),
            audioArchive: null,
            recoverySpoolStore: spoolStore);

    private static StartupRecoveryReplayCoordinator CreateReplayCoordinator(
        RecoverySpoolStore spoolStore,
        Func<ITranscriptionEngine?> engineAccessor,
        SessionPersistence persistence,
        TestLogger logger,
        Action<DictationStatus> showStatus,
        int minimumSpokenSamples) =>
        CreateReplayCoordinator(
            (IRecoverySpoolStore)new CrossProcessSimSpoolStore(spoolStore.DirectoryPath),
            engineAccessor,
            persistence,
            logger,
            showStatus,
            minimumSpokenSamples);

    private static StartupRecoveryReplayCoordinator CreateReplayCoordinator(
        IRecoverySpoolStore spoolStore,
        Func<ITranscriptionEngine?> engineAccessor,
        SessionPersistence persistence,
        TestLogger logger,
        Action<DictationStatus> showStatus,
        int minimumSpokenSamples,
        Func<bool>? isBusy = null,
        Func<string>? speechSetup = null,
        HistoryPreferences? history = null)
    {
        var finalizer = new TranscriptFinalizer(
            new DeterministicTextPipeline(),
            new PolishExecutor(new NullAdmission(), new NullFinalizationEffects(), () => []),
            new NullFinalizationEffects(),
            new SnippetExpansionStage(new SnippetExpander(), TimeProvider.System, () => System.Globalization.CultureInfo.InvariantCulture, _ => Task.FromResult<string?>(null), TimeSpan.FromSeconds(1)));

        return new StartupRecoveryReplayCoordinator(
            spoolStore,
            engineAccessor,
            finalizer,
            persistence,
            () => new FinalizationOptions([], DeterministicTextOptions.From(DictationPreferences.Default), SnippetVocabulary.Empty, null),
            () => history ?? HistoryPreferences.Default,
            () => DictationPreferences.Default,
            logger,
            TimeProvider.System,
            RecoveryReplayStatusCallbacks.FromStatusSink(showStatus),
            () => false,
            minimumSpokenSamples,
            isBusy: isBusy,
            speechSetup: speechSetup);
    }

    private static TestHarness BuildHarness(
        RecoverySpoolStore spoolStore,
        TimeProvider clock,
        TestLogger logger,
        HeldEngine engine)
    {
        var history = new GatedFakeHistoryStore();
        var runState = new FakeRunStateStore();
        var runId = Guid.NewGuid();
        var capture = new FakeSpoolAudioCapture();
        var view = new NullSessionView();

        var runtime = RuntimeComposition.Compose(new RuntimeCompositionParts(
            new InMemoryRecoveryTextStore(),
            history,
            new DeterministicTextPipeline(),
            new NullAdmission(),
            logger,
            new RuntimeShell(
                new NullRuntimeView(),
                () => false,
                () => HistoryPreferences.Default,
                () => [],
                () => null,
                () => engine,
                () => null,
                () => null,
                () => null,
                () => null,
                () => false,
                _ => Task.FromResult<string?>(null),
                () => DictationPreferences.Default),
            clock,
            AudioArchive: null,
            LearnedWordCheck: null,
            RecoverySpoolStore: spoolStore,
            RunStateStore: runState,
            RunId: () => runId,
            AttachCaptureSpoolSink: () => capture.AttachRecoverySpoolSink));

        var controller = new PushToTalkSessionController(
            capture,
            new StubTargetProvider(),
            clock,
            TimeSpan.Zero,
            () => TextDeliveryOptions.Default);

        var coordinator = SessionComposition.Compose(new SessionCompositionParts(
            controller,
            capture,
            runtime,
            new HealthyResourceProbe(),
            runState,
            logger,
            new SessionShell(
                view,
                () => controller.CurrentSession,
                () => DictationPreferences.Default,
                () => engine,
                () => null,
                () => new FinalizationOptions([], DeterministicTextOptions.From(DictationPreferences.Default), SnippetVocabulary.Empty, null),
                () => null,
                () => runId,
                _ => { },
                _ => { },
                () => { },
                () => { },
                () => { }),
            clock));

        return new TestHarness(coordinator, controller, runtime, capture, history, engine, logger, runState, spoolStore);
    }

    private static ApplicationLifetime BuildExitLifetime(TestHarness harness, TimeProvider clock)
    {
        var parts = new LifetimeParts(
            CloseAdmission: () => ExitSteps.CloseAdmission(harness.Runtime.Persistence, harness.Coordinator),
            DrainPresentation: () => Task.CompletedTask,
            ShellClosing: () => { },
            AbortPolishRuntime: () => { },
            CancelProcessing: () =>
            {
                harness.Coordinator.Close();
                harness.Coordinator.CancelProcessing();
            },
            ReleaseInputs: [],
            ShutDownSession: harness.Coordinator.ShutdownAsync,
            Quiesce:
            [
                new LifetimeStep("history", () => harness.Runtime.Persistence.DrainPendingHistoryAsync(TimeSpan.FromSeconds(5))),
            ],
            DisposeSessionDependencies: [],
            DisposeShell: [],
            CompleteRun: (_, _) => Task.FromResult(true),
            CloseRunState: () => { },
            DisposeLogger: () => Task.CompletedTask,
            PreserveInFlightDictation: window => ExitSteps.PreserveInFlightDictationAsync(
                harness.Coordinator, _ => Task.CompletedTask, harness.Runtime.Persistence, window));

        return new ApplicationLifetime(parts, harness.Logger, clock, new StubTerminator());
    }

    private sealed record TestHarness(
        DictationSessionCoordinator Coordinator,
        PushToTalkSessionController Controller,
        SessionRuntime Runtime,
        FakeSpoolAudioCapture Capture,
        GatedFakeHistoryStore History,
        HeldEngine HoldEngine,
        TestLogger Logger,
        FakeRunStateStore RunState,
        RecoverySpoolStore SpoolStore);

    private sealed class CrossProcessSimSpoolStore(string dir) : IRecoverySpoolStore
    {
        private readonly RecoverySpoolStore _inner = new(dir);
        public string DirectoryPath => _inner.DirectoryPath;
        public Task<IRecoverySpoolWriter?> OpenSessionAsync(RecoverySpoolHeader header, bool canPersistRecovery, CancellationToken cancellationToken = default) =>
            _inner.OpenSessionAsync(header, canPersistRecovery, cancellationToken);
        public IReadOnlyList<RecoverySpoolMetadata> ListOrphanSpools() => _inner.ListOrphanSpools();
        public bool Unreadable { get; init; }
        public Task<RecoverySpoolReadResult> ReadAsync(string filePath, CancellationToken cancellationToken = default) => Unreadable
            ? Task.FromResult(new RecoverySpoolReadResult(false, null, [], RecoverySpoolStatus.Recording, false, "locked"))
            : _inner.ReadAsync(filePath, cancellationToken);
        public Task<bool> DeleteSessionAsync(DictationSessionId sessionId) => _inner.DeleteSessionAsync(sessionId);
        public Task<bool> DeleteFileAsync(string filePath) => _inner.DeleteFileAsync(filePath);
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ew-wave2b-{Guid.NewGuid():N}");
        public TempFolder() => Directory.CreateDirectory(Path);
        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        private DateTimeOffset _now = start;
        private readonly List<TimerEntry> _timers = [];
        private readonly Queue<TaskCompletionSource> _waiters = new();
        private readonly object _sync = new();

        public override DateTimeOffset GetUtcNow()
        {
            lock (_sync)
            {
                return _now;
            }
        }

        public override long GetTimestamp()
        {
            lock (_sync)
            {
                return _now.Ticks;
            }
        }

        public Task WhenTimerRegisteredAsync()
        {
            lock (_sync)
            {
                if (_timers.Count > 0)
                {
                    return Task.CompletedTask;
                }

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue(tcs);
                return tcs.Task;
            }
        }

        public void Advance(TimeSpan delta)
        {
            List<TimerEntry> due;
            lock (_sync)
            {
                _now = _now.Add(delta);
                due = _timers.Where(t => t.Due <= _now).ToList();
                foreach (var t in due)
                {
                    _timers.Remove(t);
                }
            }

            foreach (var t in due)
            {
                t.Fire();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var entry = new TimerEntry(this, callback, state, GetUtcNow().Add(dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.FromDays(365) : dueTime));
            lock (_sync)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    _timers.Add(entry);
                    while (_waiters.TryDequeue(out var w))
                    {
                        w.TrySetResult();
                    }
                }
            }

            return entry;
        }

        private sealed class TimerEntry(ManualClock owner, TimerCallback callback, object? state, DateTimeOffset due) : ITimer
        {
            public DateTimeOffset Due { get; private set; } = due;
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._sync)
                {
                    Due = owner._now.Add(dueTime);
                    if (dueTime != Timeout.InfiniteTimeSpan && !owner._timers.Contains(this))
                    {
                        owner._timers.Add(this);
                    }
                }

                return true;
            }
            public void Dispose()
            {
                lock (owner._sync)
                {
                    owner._timers.Remove(this);
                }
            }
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeRecorderSession(AudioBufferFormat format) : IAudioRecorderSession
    {
        public AudioBufferFormat Format { get; } = format;
        public event EventHandler<AudioRecorderData>? DataAvailable;
        public event EventHandler<AudioRecorderStopped>? Stopped;
        public bool IsEndpointMuted() => false;
        public void Start() { }
        public void Stop() => Stopped?.Invoke(this, new AudioRecorderStopped(null));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void EmitFloats(float[] samples)
        {
            var bytes = new byte[samples.Length * sizeof(float)];
            Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
            DataAvailable?.Invoke(this, new AudioRecorderData(bytes, IsSilent: false));
        }
    }

    private sealed class SingleRecorderFactory(IAudioRecorderSession session) : IAudioRecorderFactory
    {
        public Task<IAudioRecorderSession> CreateAsync(AudioDeviceId? deviceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(session);
    }

    private sealed class FakeSpoolAudioCapture : IAudioCapture
    {
        private readonly List<float> _samples = [];
        private Action<ReadOnlyMemory<float>>? _sink;
        private DictationSessionId _sessionId;
        public event EventHandler<AudioLevel>? LevelChanged { add { } remove { } }
        public bool IsCapturing { get; private set; }

        public void AttachRecoverySpoolSink(Action<ReadOnlyMemory<float>>? sink) => _sink = sink;

        public void EmitLiveAudio(float[] samples)
        {
            _samples.AddRange(samples);
            _sink?.Invoke(samples);
        }

        public Task<AudioOperationResult> StartAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
        {
            _sessionId = request.SessionId;
            _samples.Clear();
            IsCapturing = true;
            return Task.FromResult(new AudioOperationResult(Succeeded: true));
        }

        public Task<CapturedAudio> StopAsync(CancellationToken cancellationToken = default)
        {
            IsCapturing = false;
            return Task.FromResult(new CapturedAudio(_sessionId, _samples.ToArray(), 16_000, 1));
        }

        public Task<AudioOperationResult> CancelAsync(CancellationToken cancellationToken = default)
        {
            IsCapturing = false;
            _samples.Clear();
            return Task.FromResult(new AudioOperationResult(Succeeded: true));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class GatedFakeHistoryStore : IHistoryStore
    {
        private TaskCompletionSource? _gate;
        public TaskCompletionSource AddEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<DictationHistoryEntry> Added { get; } = [];

        public void BlockNextAdd()
        {
            AddEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseNextAdd() => Interlocked.Exchange(ref _gate, null)?.TrySetResult();

        public Task<HistoryLoadResult> LoadAsync(int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryLoadResult(Added.ToArray(), HistoryLoadStatus.Loaded));

        public async Task<HistoryOperationResult> AddAsync(DictationHistoryEntry entry, int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var gate = Volatile.Read(ref _gate);
            if (gate is not null)
            {
                AddEntered.TrySetResult();
                await gate.Task.ConfigureAwait(false);
            }

            lock (Added)
            {
                Added.Add(entry);
            }

            return new HistoryOperationResult(true);
        }

        public Task<HistoryOperationResult> KeepAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(new HistoryOperationResult(true));
        public Task<HistoryOperationResult> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            lock (Added)
            {
                Added.RemoveAll(e => e.Id == id);
            }

            return Task.FromResult(new HistoryOperationResult(true));
        }
        public Task<HistoryOperationResult> ClearAsync(CancellationToken cancellationToken = default) => Task.FromResult(new HistoryOperationResult(true));
    }

    private sealed class CountingEngine(string text) : ITranscriptionEngine
    {
        public string EngineId => "test-engine";
        public int Calls { get; private set; }
        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new Transcript(audio.SessionId, text, EngineId, []));
        }
    }

    private sealed class CallbackEngine(Func<CapturedAudio, CancellationToken, Task<string>> handler) : ITranscriptionEngine
    {
        public string EngineId => "callback-engine";
        public async Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            new(audio.SessionId, await handler(audio, cancellationToken), EngineId, []);
    }

    private sealed class HeldEngine(string text = "held text") : ITranscriptionEngine
    {
        public string EngineId => "held-engine";
        public bool Hold { get; set; } = true;
        public bool WasCancelled { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate.TrySetResult();

        public async Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            if (Hold)
            {
                using var reg = cancellationToken.Register(() =>
                {
                    WasCancelled = true;
                    _gate.TrySetCanceled(cancellationToken);
                });
                await _gate.Task.ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new Transcript(audio.SessionId, text, EngineId, []);
        }
    }

    private sealed class TestLogger : IAppLogger
    {
        public ConcurrentBag<AppLogEntry> Entries { get; } = [];
        public IEnumerable<AppEventCode> Codes => Entries.Select(e => e.Event);
        public void Write(AppLogEntry entry) => Entries.Add(entry);
    }

    private sealed class InMemoryRecoveryTextStore : IRecoveryTextStore
    {
        private RecoveryTextRecord? _record;
        public Task<RecoveryTextLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_record is null
                ? new RecoveryTextLoadResult(RecoveryTextLoadStatus.Missing)
                : new RecoveryTextLoadResult(RecoveryTextLoadStatus.Found, _record));
        public Task<bool> SaveAsync(RecoveryTextRecord record, CancellationToken cancellationToken = default)
        {
            _record = record;
            return Task.FromResult(true);
        }
        public Task<bool> ClearAsync(CancellationToken cancellationToken = default)
        {
            _record = null;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeRunStateStore : IApplicationRunStateStore
    {
        public Task<ApplicationRunStartResult> BeginRunAsync(DateTimeOffset timestamp, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationRunStartResult(Guid.NewGuid(), RunStateLoadStatus.Started, false));
        public Task<bool> HeartbeatAsync(Guid runId, DateTimeOffset timestamp, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SetDictationActiveAsync(Guid runId, bool active, DateTimeOffset timestamp, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> NoteSystemEndingAsync(Guid runId, DateTimeOffset timestamp, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> CompleteRunAsync(Guid runId, DateTimeOffset timestamp, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> CompleteRunAsync(Guid runId, DateTimeOffset timestamp, PublicationFence fence, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class NullPersistenceEffects : ISessionPersistenceEffects
    {
        public void ShowPendingRecovery(RecoveryTextRecord record, bool undoOffered) { }
        public void ClearRecoveredText() { }
        public void NotifyHistoryChanged() { }
    }

    private sealed class NullFinalizationEffects : ITranscriptFinalizationEffects
    {
        public void RecordDeterministicProcessingStarted() { }
        public void EmitStageReceipts(IReadOnlyList<DeterministicStageReceipt> receipts, bool emojiRestorationOnly) { }
        public Task SaveRecoveryTextAsync(ProcessedText output, CancellationToken cancellationToken) => Task.CompletedTask;
        public void RecordPolishRefused() { }
        public void RecordDeterministicProcessingFinished(bool degraded, long elapsedMilliseconds, bool empty = false) { }
        public void RecordPolishStarted(string providerId) { }
        public void RecordPolishFinished(string providerId, PolishResult result, bool usedLocalRuntime, long elapsedMilliseconds) { }
    }

    private sealed class NullAdmission : IRuntimeResourceAdmission
    {
        public Task<RuntimeResourceAcquireResult> AcquireAsync(
            RuntimeResourceKind resource,
            RuntimeWorkloadKind workload,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeResourceAcquireResult(false));
    }

    private sealed class NullRuntimeView : IRuntimeView
    {
        public void ShowPreview(LivePreviewFrame? frame) { }
        public void ShowRecoveredText(RecoveryTextLoadResult result, bool undoOffered) { }
        public void ClearRecoveredText() { }
        public void NotifyHistoryChanged() { }
        public void ShowMainWindow() { }
        public void ShowSessionBusy(SessionHolder holder) { }
    }

    private sealed class NullSessionView : ISessionView
    {
        public void ShowStatus(DictationStatus status) { }
        public void ShowNotice(string title, string message, bool isError = false) { }
        public void ShowMainWindow() { }
        public void ReportDelivery(DeliveryReport delivered, string? detectedLanguage) { }
    }

    private sealed class StubTargetProvider : IForegroundTargetProvider
    {
        public TargetWindowId? CaptureForegroundTarget() => new TargetWindowId(101, 200, "test");
    }

    private sealed class HealthyResourceProbe : ISystemResourceProbe
    {
        public SystemResourceSnapshot Probe() =>
            new(AvailableDiskBytes: 10L * 1024 * 1024 * 1024, AvailablePhysicalMemoryBytes: 16UL * 1024 * 1024 * 1024, MemoryLoadPercent: 25);
    }

    private sealed class StubTerminator : IHostTerminator
    {
        public void Terminate(ExitReport report) { }
    }

    private sealed class CancellationTrackingHeldEngine : ITranscriptionEngine
    {
        public string EngineId => "held-cancel-engine";
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            try
            {
                await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return new Transcript(audio.SessionId, "unexpected", EngineId, []);
            }
            finally
            {
                Exited.TrySetResult();
            }
        }
    }

    private sealed class SerializedDeleteSpySpoolStore(
        IRecoverySpoolStore inner,
        Func<Task> onBeforeFirstDeleteAsync) : IRecoverySpoolStore
    {
        private int _concurrentDeletes;
        private int _maxConcurrentDeletes;
        private int _deleteCallCount;

        public int DeleteCallCount => Volatile.Read(ref _deleteCallCount);
        public int MaxConcurrentDeletes => Volatile.Read(ref _maxConcurrentDeletes);
        public string DirectoryPath => inner.DirectoryPath;

        public Task<IRecoverySpoolWriter?> OpenSessionAsync(
            RecoverySpoolHeader header,
            bool canPersistRecovery,
            CancellationToken cancellationToken = default) =>
            inner.OpenSessionAsync(header, canPersistRecovery, cancellationToken);

        public IReadOnlyList<RecoverySpoolMetadata> ListOrphanSpools() => inner.ListOrphanSpools();

        public Task<RecoverySpoolReadResult> ReadAsync(string filePath, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(filePath, cancellationToken);

        public Task<bool> DeleteSessionAsync(DictationSessionId sessionId) =>
            inner.DeleteSessionAsync(sessionId);

        public async Task<bool> DeleteFileAsync(string filePath)
        {
            var active = Interlocked.Increment(ref _concurrentDeletes);
            UpdateMax(ref _maxConcurrentDeletes, active);
            try
            {
                if (Interlocked.Increment(ref _deleteCallCount) == 1)
                {
                    await onBeforeFirstDeleteAsync().ConfigureAwait(false);
                    await Task.Yield();
                }

                return await inner.DeleteFileAsync(filePath).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _concurrentDeletes);
            }
        }

        private static void UpdateMax(ref int target, int value)
        {
            int current;
            while (value > (current = Volatile.Read(ref target)))
            {
                if (Interlocked.CompareExchange(ref target, value, current) == current)
                {
                    return;
                }
            }
        }
    }
}
