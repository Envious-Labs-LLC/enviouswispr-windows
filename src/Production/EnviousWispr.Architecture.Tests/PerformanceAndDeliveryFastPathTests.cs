using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Preview;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Services.Credentials;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Input;
using EnviousWispr.Services.Runtime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

[Collection("SystemClipboard")]
public sealed class PerformanceAndDeliveryFastPathTests
{
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ColdStartGateWaitCompletesBeforeFinalizationTranscribes()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var capture = new FakeAudioCapture([0.1f, 0.2f, 0.1f]);
        var controller = new PushToTalkSessionController(
            capture,
            new FixedTargetProvider(101),
            minimumHoldDuration: TimeSpan.Zero);
        var started = await controller.PressAsync();
        var released = await controller.ReleaseAsync();
        Assert.Equal(SessionTransitionKind.FinalizeReady, released.Kind);

        var orderingEngine = new OrderingEngine(order);
        var effects = new ColdStartEffects(
            waitGate: async ct =>
            {
                order.Add("WaitEntered");
                await gate.Task.WaitAsync(ct);
                order.Add("WaitExited");
            });
        var persistence = new SessionPersistence(
            new InMemoryRecoveryStore(),
            new InMemoryHistoryStore(),
            new NullLogger(),
            new FrozenClock(FixedNow),
            () => HistoryPreferences.Default,
            effects);
        effects.Persistence = persistence;

        var finalizer = new TranscriptFinalizer(
            PatientPipeline.Create(),
            new PolishExecutor(new NoOpAdmission(), effects, () => []),
            effects,
            new SnippetExpansionStage(
                new SnippetExpander(),
                new FrozenClock(FixedNow),
                () => System.Globalization.CultureInfo.InvariantCulture,
                _ => Task.FromResult<string?>(null),
                TimeSpan.FromSeconds(10)));
        var streaming = new StreamingTranscriptionController(
            new NoStreamingEffects(),
            new NullLogger(),
            new FrozenClock(FixedNow));
        var runner = new SessionFinalizationRunner(
            controller,
            finalizer,
            persistence,
            streaming,
            effects,
            new FrozenClock(FixedNow));

        var runTask = runner.RunAsync(started.Session!.Id, released.Audio!, recoveryOnly: false, CancellationToken.None);

        // Give RunAsync a tick to block on WaitUntilEngineReadyAsync before releasing the startup gate.
        await Task.Delay(50);
        Assert.False(runTask.IsCompleted);
        Assert.DoesNotContain("Transcribe", order);

        effects.ReadyEngine = orderingEngine;
        gate.SetResult();
        var report = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        Assert.Equal(["WaitEntered", "WaitExited", "Transcribe"], order);
    }

    [Fact]
    public async Task CompletedColdStartGateWaitStillReReadsEngineBeforeFinalizing()
    {
        var order = new List<string>();
        var capture = new FakeAudioCapture([0.1f, 0.2f, 0.1f]);
        var controller = new PushToTalkSessionController(
            capture,
            new FixedTargetProvider(101),
            minimumHoldDuration: TimeSpan.Zero);
        var started = await controller.PressAsync();
        var released = await controller.ReleaseAsync();
        Assert.Equal(SessionTransitionKind.FinalizeReady, released.Kind);

        var orderingEngine = new OrderingEngine(order);
        ColdStartEffects? effects = null;
        effects = new ColdStartEffects(
            waitGate: _ =>
            {
                order.Add("WaitCompletedSync");
                effects!.ReadyEngine = orderingEngine;
                return Task.CompletedTask;
            });
        var persistence = new SessionPersistence(
            new InMemoryRecoveryStore(),
            new InMemoryHistoryStore(),
            new NullLogger(),
            new FrozenClock(FixedNow),
            () => HistoryPreferences.Default,
            effects);
        effects.Persistence = persistence;

        var finalizer = new TranscriptFinalizer(
            PatientPipeline.Create(),
            new PolishExecutor(new NoOpAdmission(), effects, () => []),
            effects,
            new SnippetExpansionStage(
                new SnippetExpander(),
                new FrozenClock(FixedNow),
                () => System.Globalization.CultureInfo.InvariantCulture,
                _ => Task.FromResult<string?>(null),
                TimeSpan.FromSeconds(10)));
        var streaming = new StreamingTranscriptionController(
            new NoStreamingEffects(),
            new NullLogger(),
            new FrozenClock(FixedNow));
        var runner = new SessionFinalizationRunner(
            controller,
            finalizer,
            persistence,
            streaming,
            effects,
            new FrozenClock(FixedNow));

        var report = await runner.RunAsync(started.Session!.Id, released.Audio!, recoveryOnly: false, CancellationToken.None);

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        Assert.Equal(["WaitCompletedSync", "Transcribe"], order);
    }

    [Fact]
    public async Task ColdStartWaitAwaitsGateEvenWhenInitialEngineIsNonNullAndUsesPostWaitFallbackEngine()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var capture = new FakeAudioCapture([0.1f, 0.2f, 0.1f]);
        var controller = new PushToTalkSessionController(
            capture,
            new FixedTargetProvider(101),
            minimumHoldDuration: TimeSpan.Zero);
        var started = await controller.PressAsync();
        var released = await controller.ReleaseAsync();
        Assert.Equal(SessionTransitionKind.FinalizeReady, released.Kind);

        var initialWarmingEngine = new ThrowingIfCalledEngine("cuda-warming");
        var fallbackCpuEngine = new OrderingEngine(order, engineName: "FallbackTranscribe");
        var effects = new ColdStartEffects(
            waitGate: async ct =>
            {
                order.Add("WaitEntered");
                await gate.Task.WaitAsync(ct);
                order.Add("WaitExited");
            })
        {
            ReadyEngine = initialWarmingEngine,
        };
        var persistence = new SessionPersistence(
            new InMemoryRecoveryStore(),
            new InMemoryHistoryStore(),
            new NullLogger(),
            new FrozenClock(FixedNow),
            () => HistoryPreferences.Default,
            effects);
        effects.Persistence = persistence;

        var finalizer = new TranscriptFinalizer(
            PatientPipeline.Create(),
            new PolishExecutor(new NoOpAdmission(), effects, () => []),
            effects,
            new SnippetExpansionStage(
                new SnippetExpander(),
                new FrozenClock(FixedNow),
                () => System.Globalization.CultureInfo.InvariantCulture,
                _ => Task.FromResult<string?>(null),
                TimeSpan.FromSeconds(10)));
        var streaming = new StreamingTranscriptionController(
            new NoStreamingEffects(),
            new NullLogger(),
            new FrozenClock(FixedNow));
        var runner = new SessionFinalizationRunner(
            controller,
            finalizer,
            persistence,
            streaming,
            effects,
            new FrozenClock(FixedNow));

        var runTask = runner.RunAsync(started.Session!.Id, released.Audio!, recoveryOnly: false, CancellationToken.None);

        await Task.Delay(50);
        Assert.False(runTask.IsCompleted);
        Assert.False(initialWarmingEngine.Called);

        effects.ReadyEngine = fallbackCpuEngine;
        gate.SetResult();
        var report = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        Assert.False(initialWarmingEngine.Called);
        Assert.Equal(["WaitEntered", "WaitExited", "FallbackTranscribe"], order);
    }

    [Fact]
    public async Task HardwareDiscoveryRunsAndStartupWaterfallWiresConcurrentLaunchTasks()
    {
        var discovery = new WindowsHardwareDiscovery();
        var snapshot = await discovery.ProbeAsync();
        Assert.True(snapshot.LogicalProcessorCount >= 1);

        var repoRoot = FindRepoRoot();
        var appXamlCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.App", "App.xaml.cs"));
        var appTranscriptionCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.App", "App.Transcription.cs"));
        var discoveryCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.Runtime", "WindowsHardwareDiscovery.cs"));

        var appTree = CSharpSyntaxTree.ParseText(appXamlCs);
        var startupMethod = appTree.GetRoot()
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "CompleteStartupCoreAsync");
        var startupText = startupMethod.ToFullString();

        var adoptRecoveryPos = startupText.IndexOf("AdoptStartupRecovery(", StringComparison.Ordinal);
        var configureHotkeysPos = startupText.IndexOf("ConfigurePushToTalk(", StringComparison.Ordinal);
        var orphanAwaitPos = startupText.IndexOf("await orphanHoldsTask", StringComparison.Ordinal);
        var productDataAwaitPos = startupText.IndexOf("await productDataTask", StringComparison.Ordinal);
        var transcriptionAwaitPos = startupText.IndexOf("await transcriptionTask", StringComparison.Ordinal);
        Assert.True(adoptRecoveryPos >= 0, "AdoptStartupRecovery must be invoked in CompleteStartupCoreAsync.");
        Assert.True(configureHotkeysPos > adoptRecoveryPos, "Hotkeys/runtime must register AFTER AdoptStartupRecovery settles recovery state.");
        Assert.True(orphanAwaitPos > configureHotkeysPos && productDataAwaitPos > configureHotkeysPos && transcriptionAwaitPos > configureHotkeysPos,
            "Hotkeys/runtime must register BEFORE awaiting orphan holds, product data, or ASR warmup.");
        Assert.Contains("RequestPolishWarmup()", startupText, StringComparison.Ordinal);
        Assert.Contains("var transcriptionTask = ConfigureTranscriptionAsync", startupText, StringComparison.Ordinal);

        Assert.Contains("Task.WhenAll(", appTranscriptionCs, StringComparison.Ordinal);
        Assert.Contains("_coldStartTranscriptionGate", appTranscriptionCs, StringComparison.Ordinal);
        Assert.Contains("WaitForColdStartTranscriptionAsync", appTranscriptionCs, StringComparison.Ordinal);

        Assert.Contains("Task.Run(", discoveryCs, StringComparison.Ordinal);
        Assert.Contains("ProbeParallelAsync", discoveryCs, StringComparison.Ordinal);
    }

    [Fact]
    public void StartupTranscriptionStatusRoutesThroughActiveDictationGuard()
    {
        var repoRoot = FindRepoRoot();
        var appTranscriptionCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.App", "App.Transcription.cs"));
        var tree = CSharpSyntaxTree.ParseText(appTranscriptionCs);
        var root = tree.GetRoot();

        var configureMethod = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "ConfigureTranscriptionCoreAsync");
        var configureBody = configureMethod.ToFullString();
        Assert.DoesNotContain("SetSessionStatus(", configureBody, StringComparison.Ordinal);
        Assert.Contains("SetStartupTranscriptionStatus(", configureBody, StringComparison.Ordinal);
        Assert.Contains("HasActiveOrStartingDictation()", configureBody, StringComparison.Ordinal);

        var startupGuardMethod = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "SetStartupTranscriptionStatus");
        Assert.Contains("HasActiveOrStartingDictation()", startupGuardMethod.ToFullString(), StringComparison.Ordinal);

        var activeCheckMethod = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "HasActiveOrStartingDictation");
        var activeBody = activeCheckMethod.ToFullString();
        Assert.Contains("IsStartingOrRecording", activeBody, StringComparison.Ordinal);
        Assert.Contains("CurrentSession", activeBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LivePreviewAndStreamingWaitForColdStartEngineAndBeginMidTakeWhenReady()
    {
        // 1a. LivePreviewController waits for cold-start gate and starts previewing once Engine becomes ready.
        var sessionId = DictationSessionId.Create();
        var previewGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previewShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previewEngine = new ColdStartPreviewEngine("cold start preview");
        var previewEffects = new ColdStartPreviewEffects(
            sessionId,
            new FixedSnapshotSource(sessionId, 16_000),
            waitGate: async ct => await previewGate.Task.WaitAsync(ct),
            onShown: () => previewShown.TrySetResult())
        {
            IsEngineInitializing = true,
        };
        await using var previewController = new LivePreviewController(previewEffects, new NullLogger(), new FrozenClock(FixedNow));

        await previewController.StartAsync(sessionId);
        Assert.True(previewController.IsRunning);
        Assert.Equal(0, previewEngine.Starts);

        previewEffects.Engine = previewEngine;
        previewEffects.IsEngineInitializing = false;
        previewGate.SetResult();

        await previewShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("cold start preview", previewEffects.Texts);
        Assert.Equal(StopOutcome.Completed, await previewController.StopAsync(TimeSpan.FromSeconds(2)));

        // 1b. Early StopAsync while LivePreviewController is still waiting on cold start cancels cleanly with zero errors.
        var cancelledGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledPreviewEngine = new ColdStartPreviewEngine("never shown");
        var cancelledEffects = new ColdStartPreviewEffects(
            sessionId,
            new FixedSnapshotSource(sessionId, 16_000),
            waitGate: async ct => await cancelledGate.Task.WaitAsync(ct))
        {
            IsEngineInitializing = true,
        };
        await using var cancelledController = new LivePreviewController(cancelledEffects, new NullLogger(), new FrozenClock(FixedNow));
        await cancelledController.StartAsync(sessionId);
        Assert.True(cancelledController.IsRunning);

        Assert.Equal(StopOutcome.Completed, await cancelledController.StopAsync(TimeSpan.FromSeconds(2)));
        Assert.False(cancelledController.IsRunning);
        Assert.Equal(0, cancelledPreviewEngine.Starts);

        // 2a. StreamingTranscriptionController waits for cold-start gate and commits once Engine becomes ready.
        var streamSession = DictationSessionId.Create();
        var streamSamples = new float[64_000];
        Array.Fill(streamSamples, 0.25f, 0, 48_000);
        // Trailing 0f samples form a 1000ms silence tail past 3000ms speech so StreamingCommitPlanner commits a chunk.
        var streamClock = new Deterministic.ManualClock();
        var streamGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transcribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamEngine = new CountingStreamEngine(() => transcribed.TrySetResult());
        var streamEffects = new ColdStartStreamingEffects(
            new FixedBufferSnapshotSource(streamSession, streamSamples),
            waitGate: async ct => await streamGate.Task.WaitAsync(ct))
        {
            IsEngineInitializing = true,
        };
        var streamController = new StreamingTranscriptionController(streamEffects, new NullLogger(), streamClock);

        streamController.Start(streamSession);
        Assert.True(streamController.IsRunning);
        Assert.Equal(0, streamEngine.Calls);

        streamEffects.Engine = streamEngine;
        streamEffects.IsEngineInitializing = false;
        streamGate.SetResult();

        await streamClock.WhenRegistered(1).WaitAsync(TimeSpan.FromSeconds(5));
        streamClock.Advance(TimeSpan.FromMilliseconds(500));
        await transcribed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(streamEngine.Calls >= 1);
        Assert.Equal(StopOutcome.Completed, await streamController.StopAsync(TimeSpan.FromSeconds(2)));

        // 2b. Early StopAsync while StreamingTranscriptionController waits on cold start completes cleanly.
        var cancelledStreamGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledStreamEffects = new ColdStartStreamingEffects(
            new FixedBufferSnapshotSource(streamSession, streamSamples),
            waitGate: async ct => await cancelledStreamGate.Task.WaitAsync(ct))
        {
            IsEngineInitializing = true,
        };
        var cancelledStreamController = new StreamingTranscriptionController(cancelledStreamEffects, new NullLogger(), new Deterministic.ManualClock());
        cancelledStreamController.Start(streamSession);
        Assert.True(cancelledStreamController.IsRunning);
        Assert.Equal(StopOutcome.Completed, await cancelledStreamController.StopAsync(TimeSpan.FromSeconds(2)));
        Assert.False(cancelledStreamController.IsRunning);
    }

    [Fact]
    public void WasapiDeviceCatalogFiltersRenderPropertyEventsAndUsesCachedBluetoothLookup()
    {
        try
        {
            var micId = new AudioDeviceId("capture-usb-mic");
            var btId = new AudioDeviceId("capture-bt-headset");
            var btDevice = new AudioDeviceInfo(
                btId,
                "WH-1000XM5 Hands-Free",
                IsDefault: false,
                IsActive: true,
                Transport: AudioDeviceTransport.Bluetooth);
            var usbDevice = new AudioDeviceInfo(
                micId,
                "USB Condenser",
                IsDefault: true,
                IsActive: true,
                Transport: AudioDeviceTransport.Usb);

            WasapiDeviceCatalog.SeedLatestSnapshotForTesting([usbDevice, btDevice]);
            Assert.True(WasapiDeviceCatalog.IsBluetoothDevice(btId));
            Assert.False(WasapiDeviceCatalog.IsBluetoothDevice(micId));

            using var catalog = new WasapiDeviceCatalog();
            catalog.SeedCacheForTesting([usbDevice, btDevice], renderDeviceIds: ["render-speakers-1"]);
            Assert.True(catalog.HasCachedDevices);

            // Render-endpoint property events must NOT wipe the microphone cache.
            Assert.False(catalog.ShouldInvalidateForPropertyChange("render-speakers-1"));
            Assert.True(catalog.HasCachedDevices);

            // Known capture endpoint events DO require invalidation.
            Assert.True(catalog.ShouldInvalidateForPropertyChange("capture-usb-mic"));
        }
        finally
        {
            WasapiDeviceCatalog.SeedLatestSnapshotForTesting(null);
        }
    }

    [Fact]
    public void BoundedUiaFocusCaptureReturnsWin32FallbackWhenComCallHangs()
    {
        using var releaseHungCall = new ManualResetEventSlim(false);
        try
        {
            var sw = Stopwatch.StartNew();
            var result = WindowsForegroundTargetProvider.TryCaptureFocusedElementIdCore(
                win32ChildFocusId: "hwnd:12345",
                readUiaFocusId: () =>
                {
                    releaseHungCall.Wait(TimeSpan.FromSeconds(5));
                    return "uia:should-time-out";
                },
                timeout: TimeSpan.FromMilliseconds(50));
            sw.Stop();

            Assert.Equal("hwnd:12345", result);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Expected bounded fallback under 1s, took {sw.Elapsed}.");
        }
        finally
        {
            releaseHungCall.Set();
        }
    }

    [Fact]
    public void OwnProcessNonEditableControlRefusesCtrlVPasteWhileEditableSelfBoxStaysAllowed()
    {
        const uint ownPid = 4242;
        var target = new TargetWindowId(101, ownPid, FocusedElementId: "btn-1", ProcessName: "EnviousWispr");
        var standardRule = new WindowsPasteRule(
            TextTargetKind.StandardEdit,
            SkipDirectValueWrite: false,
            DirectWriteSkipReason.None,
            PasteKeystrokeKind.CtrlV,
            AllowsWindowFallbackWithoutFocusedElement: true);

        var buttonFocus = new WindowsTextTargetAdapter.FocusedElementFacts(
            ProcessId: ownPid,
            RuntimeId: "btn-1",
            HasKeyboardFocus: true,
            IsPassword: false,
            IsEnabled: true,
            IsKeyboardFocusable: true,
            IsControlEdit: false,
            ClassName: "Button",
            IsControlDocument: false);

        var buttonDecision = WindowsTextDeliveryPolicy.EvaluateFocusedElement(
            target,
            buttonFocus,
            win32ChildFocusId: null,
            isExplicitHistoryPaste: false,
            resolvePolicy: (_, _) => standardRule,
            ownProcessId: ownPid);

        Assert.NotNull(buttonDecision.Failure);
        Assert.Equal(TargetContextStatus.AccessibilityUnavailable, buttonDecision.Failure!.Status);
        Assert.Equal(TextDeliveryRefusalReason.UnsupportedTarget, buttonDecision.Failure.RefusalReason);

        var practiceBoxFocus = buttonFocus with
        {
            RuntimeId = "practice-edit-1",
            ClassName = "RichEditBox",
            IsControlEdit = true,
        };
        var practiceDecision = WindowsTextDeliveryPolicy.EvaluateFocusedElement(
            target with { FocusedElementId = "practice-edit-1" },
            practiceBoxFocus,
            win32ChildFocusId: null,
            isExplicitHistoryPaste: false,
            resolvePolicy: (_, _) => standardRule,
            ownProcessId: ownPid);

        Assert.Null(practiceDecision.Failure);
    }

    [Fact]
    public void ClipboardSnapshotEnforcesByteCapOnLargeManagedPayloadsAndStreams()
    {
        Assert.True(WindowsClipboardPaste.DefaultMaximumSnapshotBytes >= 256 * 1024 * 1024);

        var largeData = new System.Windows.Forms.DataObject();
        largeData.SetData("SmallText", false, "hello");
        largeData.SetData("HugeBlob", false, new byte[4096]);

        // Fail-closed: if any user format exceeds budget, snapshot returns null rather than
        // dropping formats or proceeding without intact clipboard restoration guarantees.
        Assert.Null(WindowsClipboardPaste.TrySnapshotDataObject(largeData, maximumBytes: 1024));

        var smallData = new System.Windows.Forms.DataObject();
        smallData.SetData("SmallText", false, "hello");
        var smallSnap = WindowsClipboardPaste.TrySnapshotDataObject(smallData, maximumBytes: 1024);
        Assert.NotNull(smallSnap);
        Assert.False(smallSnap!.IsEmpty);
        Assert.NotNull(smallSnap.Data);
        Assert.Contains("SmallText", smallSnap.Data!.GetFormats());

        using var tooLargeStream = new MemoryStream(new byte[2048]);
        Assert.Null(WindowsClipboardPaste.CloneStream(tooLargeStream, maxBytes: 1024));

        using var smallStream = new MemoryStream([1, 2, 3, 4]);
        using var cloned = WindowsClipboardPaste.CloneStream(smallStream, maxBytes: 1024);
        Assert.NotNull(cloned);
        Assert.Equal(4, cloned!.Length);
    }

    [Fact]
    public void EvaluateFocusedElementAndPreflightRefusalCatchFocusShiftPasswordAndCaretMove()
    {
        var target = new TargetWindowId(101, 4242, FocusedElementId: "42.1.10", ProcessName: "msedge");
        var expected = new CaretContext(
            target,
            "42.1.10",
            TextTargetKind.Browser,
            Left: "hello",
            Selection: string.Empty,
            Right: " world",
            LeftReachedDocumentStart: false,
            RightReachedDocumentEnd: false,
            HasTextContext: true,
            SupportsDirectValueWrite: false,
            DirectValueWriteAtEnd: false);
        var browserRule = new WindowsPasteRule(
            TextTargetKind.Browser,
            SkipDirectValueWrite: true,
            DirectWriteSkipReason.Browser,
            PasteKeystrokeKind.CtrlV,
            AllowsWindowFallbackWithoutFocusedElement: false);

        var sameFocus = new WindowsTextTargetAdapter.FocusedElementFacts(
            ProcessId: 4242,
            RuntimeId: "42.1.10",
            HasKeyboardFocus: true,
            IsPassword: false,
            IsEnabled: true,
            IsKeyboardFocusable: true,
            IsControlEdit: true,
            ClassName: "Chrome_RenderWidgetHostHWND");
        Assert.Null(
            WindowsTextDeliveryPolicy.EvaluateFocusedElement(
                target,
                sameFocus,
                win32ChildFocusId: null,
                isExplicitHistoryPaste: false,
                resolvePolicy: (_, _) => browserRule).Failure);

        var movedFocus = sameFocus with { RuntimeId = "42.1.25" };
        var movedEvaluation = WindowsTextDeliveryPolicy.EvaluateFocusedElement(
            target,
            movedFocus,
            win32ChildFocusId: null,
            isExplicitHistoryPaste: false,
            resolvePolicy: (_, _) => browserRule,
            allowSameWindowEditableReplacement: false);
        Assert.Equal(TextDeliveryRefusalReason.TargetChanged, movedEvaluation.Failure?.RefusalReason);

        var passwordFocus = sameFocus with { RuntimeId = "42.1.99", IsPassword = true };
        var passwordEvaluation = WindowsTextDeliveryPolicy.EvaluateFocusedElement(
            target,
            passwordFocus,
            win32ChildFocusId: null,
            isExplicitHistoryPaste: false,
            resolvePolicy: (_, _) => browserRule);
        Assert.Equal(TextDeliveryRefusalReason.ProtectedField, passwordEvaluation.Failure?.RefusalReason);

        var unchangedContext = new TargetContextResult(TargetContextStatus.Available, expected);
        Assert.Equal(
            TextDeliveryRefusalReason.None,
            WindowsTextDeliveryPolicy.PreflightRefusal(unchangedContext, expected, checkCaretTextUnchanged: true));

        var movedCaret = new TargetContextResult(
            TargetContextStatus.Available,
            expected with { Left = "hello ", Right = "world" });
        Assert.Equal(
            TextDeliveryRefusalReason.TargetChanged,
            WindowsTextDeliveryPolicy.PreflightRefusal(movedCaret, expected, checkCaretTextUnchanged: true));
    }

    [Fact]
    public async Task PersistentClipboardStaWorkerReusesSingleThreadAcrossCallsAndRecoversAfterShutdown()
    {
        WindowsClipboardPaste.ShutdownStaWorker();
        try
        {
            var baselineStarts = WindowsClipboardPaste.StaWorkerStartCount;

            var first = await WindowsClipboardPaste.RunOnStaForTestingAsync(
                () => (Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState()));
            var firstWorkerId = WindowsClipboardPaste.StaWorkerThreadId;
            var startsAfterFirst = WindowsClipboardPaste.StaWorkerStartCount;

            var second = await WindowsClipboardPaste.RunOnStaForTestingAsync(
                () => (Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState()));
            var startsAfterSecond = WindowsClipboardPaste.StaWorkerStartCount;

            Assert.Equal(ApartmentState.STA, first.Item2);
            Assert.Equal(ApartmentState.STA, second.Item2);
            Assert.Equal(first.Item1, second.Item1);
            Assert.Equal(firstWorkerId, second.Item1);
            Assert.Equal(baselineStarts + 1, startsAfterFirst);
            Assert.Equal(startsAfterFirst, startsAfterSecond);

            WindowsClipboardPaste.ShutdownStaWorker();
            Assert.Equal(-1, WindowsClipboardPaste.StaWorkerThreadId);

            var third = await WindowsClipboardPaste.RunOnStaForTestingAsync(
                () => (Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState()));
            Assert.Equal(ApartmentState.STA, third.Item2);
            Assert.Equal(startsAfterSecond + 1, WindowsClipboardPaste.StaWorkerStartCount);
        }
        finally
        {
            WindowsClipboardPaste.ShutdownStaWorker();
        }
    }

    [ClipboardFact]
    public async Task RestoreSnapshotOnStaAsyncRestoresDesktopClipboardViaPersistentStaWorker()
    {
        var originalSnapshot = await WindowsClipboardPaste.RunOnStaForTestingAsync(WindowsClipboardPaste.TrySnapshotClipboard);
        Assert.NotNull(originalSnapshot);
        try
        {
            var ourSequence = await WindowsClipboardPaste.RunOnStaForTestingAsync(() =>
            {
                WindowsClipboardPaste.SetClipboardTextOrThrow("temporary dictated payload");
                return GetClipboardSequenceNumber();
            });

            const string expectedRestored = "restored via persistent STA NativeEntries";
            var nativeSnapshot = new WindowsClipboardPaste.ClipboardSnapshot(
                IsEmpty: false,
                Data: null,
                NativeEntries:
                [
                    new WindowsClipboardPaste.NativeClipboardEntry(
                        FormatId: 13u, // CF_UNICODETEXT
                        FormatName: null,
                        WindowsClipboardPaste.NativeClipboardEntryKind.HGlobal,
                        Encoding.Unicode.GetBytes(expectedRestored + "\0")),
                ]);

            var (restored, uncertain) = await WindowsClipboardPaste.RestoreSnapshotOnStaAsync(nativeSnapshot, ourSequence);
            var observed = await WindowsClipboardPaste.TryReadTextAsync(CancellationToken.None);

            Assert.True(restored);
            Assert.False(uncertain);
            Assert.Equal(expectedRestored, observed);
        }
        finally
        {
            await WindowsClipboardPaste.RunOnStaForTestingAsync(() => WindowsClipboardPaste.TryRestoreClipboard(originalSnapshot!));
        }
    }

    [Fact]
    public void UiaCacheRequestAndSinglePassAdapterShapeArePreservedInSource()
    {
        var repoRoot = FindRepoRoot();
        var identityCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.Services", "Input", "WindowsWindowIdentity.cs"));
        var adapterCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.Services", "Input", "WindowsTextTargetAdapter.cs"));

        Assert.Contains("ActivateFocusCache", identityCs, StringComparison.Ordinal);
        Assert.Contains("CacheRequest", identityCs, StringComparison.Ordinal);
        Assert.Contains("cached.ControlType", adapterCs, StringComparison.Ordinal);

        var adapterTree = CSharpSyntaxTree.ParseText(adapterCs);
        var commitMethod = adapterTree.GetRoot()
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "CommitAsync");
        var commitBody = commitMethod.ToFullString();
        Assert.Contains("CaptureContextWithFocusAsync", commitBody, StringComparison.Ordinal);
        Assert.Contains("CaretUnchanged", commitBody, StringComparison.Ordinal);

        var preflightMethod = adapterTree.GetRoot()
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "PreflightInput");
        var preflightBody = preflightMethod.ToFullString();
        Assert.Contains("PreflightRefusal(CaptureContext(", preflightBody, StringComparison.Ordinal);
        Assert.Contains("ActivateFocusCache", adapterCs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LivePreviewKeepsItsWorkerBetweenTakesOnEitherHardwareAndStopsCleanlyOnAbort()
    {
        var cardOptions = new RuntimeWorkerTranscriptionOptions(
            WorkerExecutable: "worker.exe",
            ModelDirectory: "models",
            Provider: RuntimeProviderKind.Vulkan,
            ModelPack: ParakeetModelPack.Quantized,
            IntraOpThreads: 4,
            Engine: FinalAsrEngine.Whisper,
            WhisperPack: WhisperModelPack.PreviewSmall,
            Language: "en");
        using var arbiter = new RuntimeResourceArbiter();

        // Stopping a card worker at the release held the final text up for 0.6 to 0.8 seconds (#557).
        await using var cardPreview = new RuntimeWorkerLivePreviewEngine(cardOptions, arbiter);
        Assert.True(cardPreview.KeepsWarmBetweenTakes);

        await using var cpuPreview = new RuntimeWorkerLivePreviewEngine(
            cardOptions with
            {
                Provider = RuntimeProviderKind.Cpu,
                Engine = FinalAsrEngine.Parakeet,
                ModelPack = ParakeetModelPack.Quantized,
            },
            arbiter);
        Assert.True(cpuPreview.KeepsWarmBetweenTakes);

        var fakeWorker = new TrackingPreviewRuntime();
        await using var warmEngine = new RuntimeWorkerLivePreviewEngine(
            fakeWorker,
            arbiter,
            RuntimeResourceKind.Accelerator,
            keepWarmBetweenTakes: true);

        Assert.True((await warmEngine.StartAsync()).Succeeded);
        await warmEngine.StopAsync();

        // Worker stays warm (Spawned once, NOT stopped) while releasing the card before Final ASR.
        Assert.Equal(1, fakeWorker.SpawnCount);
        Assert.False(fakeWorker.Stopped);
        var finalLease = await arbiter.AcquireAsync(RuntimeResourceKind.Accelerator, RuntimeWorkloadKind.FinalAsr, TimeSpan.Zero);
        Assert.True(finalLease.Succeeded);
        await finalLease.Lease!.DisposeAsync();

        // Second take reuses the already-warm worker without re-spawning a process.
        Assert.True((await warmEngine.StartAsync()).Succeeded);
        Assert.Equal(1, fakeWorker.SpawnCount);
        Assert.Equal(2, fakeWorker.Starts);
        Assert.False(fakeWorker.Stopped);

        var abortResult = await warmEngine.AbortAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(RuntimeWorkerAbortOutcome.Exited, abortResult.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(1), fakeWorker.AbortDeadline);
    }

    // A finished piece of a long take waits two seconds for a lease before it runs. A card preview that took one
    // made the text up to two seconds late when the key was let go inside that wait (#557).
    [Fact]
    public async Task APreviewOnTheCardHoldsNoCardLease()
    {
        var cardOptions = new RuntimeWorkerTranscriptionOptions(
            WorkerExecutable: "worker.exe",
            ModelDirectory: "models",
            Provider: RuntimeProviderKind.Vulkan,
            ModelPack: ParakeetModelPack.Quantized,
            IntraOpThreads: 4,
            Engine: FinalAsrEngine.Whisper,
            WhisperPack: WhisperModelPack.PreviewSmall,
            Language: "en");
        using var arbiter = new RuntimeResourceArbiter();
        await using var cardPreview = new RuntimeWorkerLivePreviewEngine(cardOptions, arbiter);
        Assert.False(cardPreview.TakesALease);

        // Holding nothing, it still starts and previews.
        await using var preview = new RuntimeWorkerLivePreviewEngine(
            new TrackingPreviewRuntime(),
            resourceArbiter: null,
            RuntimeResourceKind.Accelerator,
            keepWarmBetweenTakes: true);
        Assert.True((await preview.StartAsync()).Succeeded);
        var update = await preview.PreviewAsync(
            new AudioSnapshot(DictationSessionId.Create(), new float[1_600], 16_000, 1),
            sequence: 0);
        Assert.True(update.Succeeded);
    }

    [Fact]
    public void OverlayUsesAtomicSetWindowPosSixtyFpsScaleTransformAndCachedLookups()
    {
        var repoRoot = FindRepoRoot();
        var win32HostCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.App", "Overlay", "OverlayWin32Host.cs"));
        var surfaceCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.App", "Overlay", "OverlayRecordingSurface.cs"));
        var overlayXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.App", "DictationOverlayWindow.xaml"));
        var overlayCode = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.App", "DictationOverlayWindow.xaml.cs"));
        var themeLookupCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.App", "Theme", "ThemeResourceLookup.cs"));
        var rainbowLipsCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Production", "EnviousWispr.App", "Controls", "RainbowLipsControl.xaml.cs"));

        Assert.Contains("MoveAndResize", win32HostCs, StringComparison.Ordinal);
        Assert.Contains("SwpNoActivate | SwpNoZOrder", win32HostCs, StringComparison.Ordinal);
        Assert.Contains("bRedraw: false", win32HostCs, StringComparison.Ordinal);
        Assert.Contains("NeedsWindowGeometryUpdate", win32HostCs, StringComparison.Ordinal);
        Assert.Contains("NeedsRegionClipUpdate", win32HostCs, StringComparison.Ordinal);
        var hostTree = CSharpSyntaxTree.ParseText(win32HostCs);
        foreach (var dragMethodName in new[] { "ResetDrag", "TryMoveDrag" })
        {
            var dragMethod = hostTree.GetRoot()
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == dragMethodName);
            Assert.Contains("_hasWindowPosition = false;", dragMethod.ToFullString(), StringComparison.Ordinal);
        }

        Assert.Contains("ScaleTransform", surfaceCs, StringComparison.Ordinal);
        Assert.Contains("MeterBarScale", surfaceCs, StringComparison.Ordinal);
        Assert.Contains("SmoothStep", surfaceCs, StringComparison.Ordinal);
        Assert.Contains("AdvanceFrame60Fps", surfaceCs, StringComparison.Ordinal);

        var surfaceTree = CSharpSyntaxTree.ParseText(surfaceCs);
        var setBarHeightUsage = surfaceTree.GetRoot()
            .DescendantNodes()
            .OfType<AssignmentExpressionSyntax>()
            .Where(a => a.Left is MemberAccessExpressionSyntax m && m.Name.Identifier.ValueText == "Height")
            .Where(a => a.Ancestors().OfType<MethodDeclarationSyntax>().Any(m => m.Identifier.ValueText == "AdvanceFrame60Fps"))
            .ToArray();
        Assert.Empty(setBarHeightUsage);

        var overlayDoc = XDocument.Parse(overlayXaml);
        var overlayRoot = overlayDoc.Descendants().First(e => (string?)e.Attribute(XName.Get("Name", XamlNamespace)) == "OverlayRoot");
        Assert.Equal("0", (string?)overlayRoot.Attribute("CornerRadius"));
        var elapsedText = overlayDoc.Descendants().First(e => (string?)e.Attribute(XName.Get("Name", XamlNamespace)) == "ElapsedText");
        Assert.Equal("38", (string?)elapsedText.Attribute("MinWidth"));

        Assert.DoesNotContain("UpdateLayout()", overlayCode, StringComparison.Ordinal);
        Assert.Contains("FromMilliseconds(16)", overlayCode, StringComparison.Ordinal);

        Assert.Contains("HighContrastChanged", themeLookupCs, StringComparison.Ordinal);
        var themeTree = CSharpSyntaxTree.ParseText(themeLookupCs);
        var highContrastMethod = themeTree.GetRoot()
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "IsHighContrastActive");
        Assert.DoesNotContain("new AccessibilitySettings", highContrastMethod.ToFullString(), StringComparison.Ordinal);

        Assert.Contains("AttachVisibilityWatchers", rainbowLipsCs, StringComparison.Ordinal);
        var rainbowTree = CSharpSyntaxTree.ParseText(rainbowLipsCs);
        foreach (var frameMethodName in new[] { "IsEffectivelyVisible", "OnCompositionTargetRendering", "RenderCurrentFrame" })
        {
            var frameMethod = rainbowTree.GetRoot()
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == frameMethodName);
            Assert.DoesNotContain("GetParent", frameMethod.ToFullString(), StringComparison.Ordinal);
        }
    }

    [CredentialManagerFact]
    public void CredentialStoreCachesGetStatusAcrossReadsAndInvalidatesOnWrite()
    {
        var prefix = $"EnviousLabs.EnviousWispr.Tests.{Guid.NewGuid():N}";
        var cleanupStore = new WindowsCredentialApiKeyStore(prefix);
        try
        {
            var store = new WindowsCredentialApiKeyStore(prefix);
            Assert.Equal(0, store.SystemStatusReadCount);

            Assert.Equal(ApiKeyReadStatus.Missing, store.GetStatus(PolishProvider.OpenAI));
            Assert.Equal(1, store.SystemStatusReadCount);

            // Second read uses the cache without hitting CredReadW again.
            Assert.Equal(ApiKeyReadStatus.Missing, store.GetStatus(PolishProvider.OpenAI));
            Assert.Equal(1, store.SystemStatusReadCount);

            // Store updates cache directly so immediate status read stays cached without extra syscall.
            store.Store(PolishProvider.OpenAI, "sk-test-fastpath-123456");
            Assert.Equal(ApiKeyReadStatus.Found, store.GetStatus(PolishProvider.OpenAI));
            Assert.Equal(1, store.SystemStatusReadCount);

            // A fresh store sees Found once from CredReadW and caches subsequent lookups.
            var coldReader = new WindowsCredentialApiKeyStore(prefix);
            Assert.Equal(ApiKeyReadStatus.Found, coldReader.GetStatus(PolishProvider.OpenAI));
            Assert.Equal(ApiKeyReadStatus.Found, coldReader.GetStatus(PolishProvider.OpenAI));
            Assert.Equal(1, coldReader.SystemStatusReadCount);

            store.Delete(PolishProvider.OpenAI);
            Assert.Equal(ApiKeyReadStatus.Missing, store.GetStatus(PolishProvider.OpenAI));
        }
        finally
        {
            cleanupStore.Delete(PolishProvider.OpenAI);
        }
    }

    [Fact]
    public async Task LocalDictationAudioArchiveComputesStorageSnapshotAsynchronously()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ew-archive-snap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var archive = new LocalDictationAudioArchive(tempDir);
            var savedOne = archive.SaveForEntry(
                Guid.NewGuid(),
                new CapturedAudio(DictationSessionId.Create(), new float[1_600], SampleRate: 16_000, Channels: 1));
            var savedTwo = archive.SaveForEntry(
                Guid.NewGuid(),
                new CapturedAudio(DictationSessionId.Create(), new float[3_200], SampleRate: 16_000, Channels: 1));
            await File.WriteAllTextAsync(Path.Combine(tempDir, "ignore.txt"), "not audio");

            Assert.NotNull(savedOne);
            Assert.NotNull(savedTwo);
            var snapshot = await archive.GetStorageSnapshotAsync();

            Assert.Equal(2, snapshot.RecordingCount);
            Assert.Equal(
                (1_600 * sizeof(short) + 44) + (3_200 * sizeof(short) + 44),
                snapshot.TotalBytes);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SqliteHistoryStoreSkipsRedundantPrunePassesAndFiltersPagesCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ew-history-fast-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var store = new SqliteHistoryStore(Path.Combine(tempDir, "history.db"));
            await store.AddAsync(
                DictationHistoryEntry.Create(FixedNow.AddMinutes(-10), "alpha beta gamma", "whisper", false, true),
                retentionDays: 30,
                now: FixedNow);
            await store.AddAsync(
                DictationHistoryEntry.Create(FixedNow.AddMinutes(-5), "second match alpha", "whisper", false, true),
                retentionDays: 30,
                now: FixedNow);
            await store.AddAsync(
                DictationHistoryEntry.Create(FixedNow, "unrelated note", "whisper", false, true),
                retentionDays: 30,
                now: FixedNow);

            var page = await store.QueryPageAsync(new HistoryPageQuery(RetentionDays: 30, Now: FixedNow, Limit: 1, SearchQuery: "alpha"));
            Assert.Equal(HistoryLoadStatus.Loaded, page.Status);
            Assert.Equal(3, page.TotalStoredCount);
            Assert.Equal(2, page.TotalMatchingCount);
            Assert.Single(page.Entries);
            Assert.Equal("second match alpha", page.Entries[0].Text);

            var pruneAfterFirstQuery = store.PrunePassCountForTesting;

            // Repeating reads under unchanged retention skips redundant prune scans.
            var fullPage = await store.QueryPageAsync(new HistoryPageQuery(RetentionDays: 30, Now: FixedNow, Limit: 10, SearchQuery: "alpha"));
            var ids = await store.QueryMatchingIdsAsync(new HistoryPageQuery(RetentionDays: 30, Now: FixedNow, Limit: 10, SearchQuery: "alpha"));
            Assert.Equal(2, fullPage.TotalMatchingCount);
            Assert.Equal(["second match alpha", "alpha beta gamma"], fullPage.Entries.Select(e => e.Text));
            Assert.Equal(2, ids.Count);
            Assert.Equal(pruneAfterFirstQuery, store.PrunePassCountForTesting);

            // Advancing clock past retention and querying again triggers prune cleanly.
            var afterExpiry = await store.QueryPageAsync(new HistoryPageQuery(RetentionDays: 30, Now: FixedNow.AddDays(40), Limit: 10, SearchQuery: "alpha"));
            Assert.Empty(afterExpiry.Entries);
            Assert.True(store.PrunePassCountForTesting > pruneAfterFirstQuery);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SqliteHistoryStoreRecoversStagedAudioOnceOnFirstQueryWithoutScanningEveryRead()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ew-history-deltmp-{Guid.NewGuid():N}");
        var recordingsDir = Path.Combine(tempDir, "recordings");
        Directory.CreateDirectory(recordingsDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "history.db");
            var archive = new LocalDictationAudioArchive(recordingsDir);
            var entryId = Guid.NewGuid();
            var saved = archive.SaveForEntry(
                entryId,
                new CapturedAudio(DictationSessionId.Create(), new float[1_600], SampleRate: 16_000, Channels: 1));
            Assert.NotNull(saved);
            var originalPath = Path.Combine(recordingsDir, saved!.FileName);

            using (var writer = new SqliteHistoryStore(dbPath, recordingsDirectory: recordingsDir))
            {
                await writer.AddAsync(
                    DictationHistoryEntry.Create(
                        FixedNow,
                        "recording with audio",
                        "whisper",
                        wasPolished: false,
                        wasDelivered: true,
                        audioFileName: saved.FileName,
                        audioDurationMs: saved.DurationMs),
                    retentionDays: 30,
                    now: FixedNow);
            }

            // Simulate an interrupted staged audio deletion left on disk before startup.
            var crashedStagedPath = $"{originalPath}.{Guid.NewGuid():N}.deltmp";
            File.Move(originalPath, crashedStagedPath);
            Assert.False(File.Exists(originalPath));

            using var reader = new SqliteHistoryStore(dbPath, recordingsDirectory: recordingsDir);
            var firstPage = await reader.QueryPageAsync(new HistoryPageQuery(RetentionDays: 30, Now: FixedNow, Limit: 10));
            Assert.Single(firstPage.Entries);
            Assert.True(File.Exists(originalPath), "First query must recover interrupted .deltmp audio for live rows.");
            Assert.Empty(Directory.GetFiles(recordingsDir, "*.deltmp"));

            // Create a synthetic .deltmp marker after first query: subsequent reads skip scanning disk.
            var laterMarker = Path.Combine(recordingsDir, $"orphan.wav.{Guid.NewGuid():N}.deltmp");
            await File.WriteAllBytesAsync(laterMarker, [1, 2, 3]);
            _ = await reader.QueryPageAsync(new HistoryPageQuery(RetentionDays: 30, Now: FixedNow, Limit: 10));
            Assert.True(File.Exists(laterMarker), "Subsequent queries must not re-scan directory for .deltmp files.");
            File.Delete(laterMarker);

            // After rollback/invalidation resets the query recovery flag, the next query recovers newly stranded .deltmp files.
            reader.InvalidateQueryStagedRecovery();
            var secondCrashStagedPath = $"{originalPath}.{Guid.NewGuid():N}.deltmp";
            File.Move(originalPath, secondCrashStagedPath);
            Assert.False(File.Exists(originalPath));
            _ = await reader.QueryPageAsync(new HistoryPageQuery(RetentionDays: 30, Now: FixedNow, Limit: 10));
            Assert.True(File.Exists(originalPath), "Post-invalidation query must recover newly stranded .deltmp audio.");
            Assert.Empty(Directory.GetFiles(recordingsDir, "*.deltmp"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private static string FindRepoRoot([CallerFilePath] string callerPath = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(callerPath), AppContext.BaseDirectory })
        {
            var dir = start;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "src", "Production")) &&
                    (File.Exists(Path.Combine(dir, ".git")) || Directory.Exists(Path.Combine(dir, ".git"))))
                {
                    return dir;
                }

                dir = Path.GetDirectoryName(dir);
            }
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private sealed class FixedTargetProvider(nint windowId) : IForegroundTargetProvider
    {
        public TargetWindowId? CaptureForegroundTarget() =>
            new TargetWindowId(windowId, 100, ProcessName: "notepad");
    }

    private sealed class FakeAudioCapture(float[] samples) : IAudioCapture
    {
        private readonly float[] _samples = samples;
        private DictationSessionId _sessionId;

        public event EventHandler<AudioLevel>? LevelChanged
        {
            add { }
            remove { }
        }

        public bool IsCapturing { get; private set; }

        public Task<AudioOperationResult> StartAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
        {
            _sessionId = request.SessionId;
            IsCapturing = true;
            return Task.FromResult(new AudioOperationResult(Succeeded: true));
        }

        public Task<CapturedAudio> StopAsync(CancellationToken cancellationToken = default)
        {
            IsCapturing = false;
            return Task.FromResult(new CapturedAudio(_sessionId, _samples, SampleRate: 16_000, Channels: 1));
        }

        public Task<AudioOperationResult> CancelAsync(CancellationToken cancellationToken = default)
        {
            IsCapturing = false;
            return Task.FromResult(new AudioOperationResult(Succeeded: true));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class OrderingEngine(List<string> order, string engineName = "Transcribe") : ITranscriptionEngine
    {
        public string EngineId => "whisper";

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            order.Add(engineName);
            return Task.FromResult(new Transcript(audio.SessionId, "ready", EngineId, DetectedLanguage: "en"));
        }
    }

    private sealed class ThrowingIfCalledEngine(string engineId) : ITranscriptionEngine
    {
        public string EngineId => engineId;
        public bool Called { get; private set; }

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Called = true;
            throw new InvalidOperationException("Initial pre-wait engine must not be called before WaitUntilEngineReadyAsync resolves.");
        }
    }

    private sealed class NoStreamingEffects : IStreamingTranscriptionEffects
    {
        public bool LivePreviewEnabled => false;
        public ITranscriptionEngine? Engine => null;
        public IAudioSnapshotSource? Audio => null;
    }

    private sealed class NoOpAdmission : IRuntimeResourceAdmission
    {
        public Task<RuntimeResourceAcquireResult> AcquireAsync(RuntimeResourceKind resource, RuntimeWorkloadKind workload, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeResourceAcquireResult(Succeeded: true, new NoLease()));

        private sealed class NoLease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class InMemoryRecoveryStore : IRecoveryTextStore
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

    private sealed class InMemoryHistoryStore : IHistoryStore
    {
        public List<DictationHistoryEntry> Added { get; } = [];

        public Task<HistoryLoadResult> LoadAsync(int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryLoadResult(Added, HistoryLoadStatus.Loaded));

        public Task<HistoryOperationResult> AddAsync(DictationHistoryEntry entry, int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Added.Add(entry);
            return Task.FromResult(new HistoryOperationResult(true));
        }

        public Task<HistoryOperationResult> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryOperationResult(true));

        public Task<HistoryOperationResult> KeepAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryOperationResult(true));

        public Task<HistoryOperationResult> ClearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryOperationResult(true));
    }

    private sealed class ColdStartEffects(
        Func<CancellationToken, Task> waitGate)
        : ISessionFinalizationEffects, ITranscriptFinalizationEffects, ISessionPersistenceEffects
    {
        public SessionPersistence? Persistence { get; set; }
        public ITranscriptionEngine? ReadyEngine { get; set; }
        public ITranscriptionEngine? Engine => ReadyEngine;
        public ITextDelivery? Delivery { get; } = new ImmediateDelivery();

        public Task WaitUntilEngineReadyAsync(CancellationToken cancellationToken) => waitGate(cancellationToken);
        public FinalizationOptions CurrentOptions() => new([], new DeterministicTextOptions(false, false, false, false), SnippetVocabulary.Empty, null);
        public void ArchiveAudio(CapturedAudio audio) { }
        public void RecordTranscriptionUnavailable() { }
        public void ShowTranscriptionUnavailable() { }
        public void ShowTranscribing() { }
        public void RecordTranscriptionStarted(long? sinceRecordingEndedMilliseconds = null) { }
        public void RecordTranscriptionFinished(Transcript transcript, long elapsedMilliseconds) { }
        public void RecordTranscriptionFailed(AppError? failure, long elapsedMilliseconds) { }
        public void ShowTranscriptionFailed(bool recordingKept) { }
        public void ShowDelivering(TextDeliveryOptions options) { }
        public void RecordDeliveryStarted() { }
        public void RecordDelivery(DeliveryResult delivery, long elapsedMilliseconds) { }
        public void ReportDelivery(DeliveryResult delivery, string? language) { }
        public void ShowEscapeRecoveryFinished(bool undoOffered, bool saved) { }
        public void ReportHistoryNotSaved(DictationSessionId sessionId, AppErrorCode reason) { }
        public void ReportCutShort(DictationSessionId sessionId, AppErrorCode reason) { }
        public void ShowHeldStatus(FinalizationReport report) { }
        public void RecordDictationCompleted(long waitMilliseconds, DictationTakeOutcome? accepted) { }
        public void RecordDeterministicProcessingStarted() { }
        public void EmitStageReceipts(IReadOnlyList<DeterministicStageReceipt> receipts, bool emojiRestorationOnly) { }
        public Task SaveRecoveryTextAsync(ProcessedText output, CancellationToken cancellationToken) =>
            Persistence!.SaveRecoveryTextAsync(output, cancellationToken);
        public void RecordPolishStarted(string providerId) { }
        public void RecordPolishFinished(string providerId, PolishResult result, bool usedLocalRuntime, long elapsedMilliseconds) { }
        public void RecordPolishRefused() { }
        public void RecordDeterministicProcessingFinished(bool degraded, long elapsedMilliseconds, bool empty = false) { }
        public void ShowPendingRecovery(RecoveryTextRecord record, bool undoOffered) { }
        public void ClearRecoveredText() { }
        public void NotifyHistoryChanged() { }
    }

    private sealed class ImmediateDelivery : ITextDelivery
    {
        public Task<DeliveryResult> DeliverAsync(TextDeliveryRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DeliveryResult(request.Text.SessionId, Delivered: true, ClipboardFallback: false, TextDeliveryRoute.ClipboardPaste));
    }

    private sealed class TrackingPreviewRuntime : IWorkerTranscriptionRuntime
    {
        public string EngineId => "whisper-small:cpu:isolated";
        public int? WorkerProcessId => SpawnCount > 0 && !Stopped ? 5150 : null;
        public int Starts { get; private set; }
        public int SpawnCount { get; private set; }
        public bool Stopped { get; private set; }
        public TimeSpan? AbortDeadline { get; private set; }

        public Task<RuntimeWorkerResult> StartAsync(CancellationToken cancellationToken = default)
        {
            if (WorkerProcessId is null)
            {
                SpawnCount++;
            }

            Starts++;
            return Task.FromResult(new RuntimeWorkerResult(true, RuntimeWorkerState.Ready));
        }

        public Task<RuntimeWorkerResult> StopAsync(CancellationToken cancellationToken = default)
        {
            Stopped = true;
            return Task.FromResult(new RuntimeWorkerResult(true, RuntimeWorkerState.Stopped));
        }

        public Task<RuntimeWorkerAbortResult> AbortAsync(TimeSpan deadline)
        {
            AbortDeadline = deadline;
            return Task.FromResult(new RuntimeWorkerAbortResult(RuntimeWorkerAbortOutcome.Exited, 5150));
        }

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Transcript(audio.SessionId, "preview", EngineId, DetectedLanguage: "en"));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FrozenClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class NullLogger : IAppLogger
    {
        public void Write(AppLogEntry entry) { }
    }

    private sealed class FixedSnapshotSource(DictationSessionId sessionId, int sampleCount) : IAudioSnapshotSource
    {
        private readonly float[] _samples = Enumerable.Repeat(0.2f, sampleCount).ToArray();
        public AudioSnapshot? GetSnapshot(TimeSpan maximumDuration) => new(sessionId, _samples, 16_000, 1);
    }

    private sealed class FixedBufferSnapshotSource(DictationSessionId sessionId, float[] samples) : IAudioSnapshotSource
    {
        public AudioSnapshot? GetSnapshot(TimeSpan maximumDuration) => new(sessionId, samples, 16_000, 1);
    }

    private sealed class ColdStartPreviewEngine(string previewText) : ILivePreviewEngine
    {
        public string EngineId => "whisper-small:cpu:isolated";
        public int Starts { get; private set; }

        public Task<RuntimeWorkerResult> StartAsync(CancellationToken cancellationToken = default)
        {
            Starts++;
            return Task.FromResult(new RuntimeWorkerResult(true, RuntimeWorkerState.Ready));
        }

        public Task<LivePreviewUpdate> PreviewAsync(AudioSnapshot snapshot, long sequence, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LivePreviewUpdate(snapshot.SessionId.Value, sequence, Succeeded: true, previewText));

        public Task<RuntimeWorkerResult> StopAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeWorkerResult(true, RuntimeWorkerState.Stopped));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ColdStartPreviewEffects(
        DictationSessionId sessionId,
        IAudioSnapshotSource? audio,
        Func<CancellationToken, Task> waitGate,
        Action? onShown = null) : ILivePreviewEffects
    {
        private readonly List<string> _texts = [];

        public bool Enabled => true;
        public ILivePreviewEngine? Engine { get; set; }
        public AppErrorCode? EngineUnavailableReason => null;
        public IAudioSnapshotSource? Audio => audio;
        public DictationSessionId? RecordingSessionId => sessionId;
        public bool IsEngineInitializing { get; set; }
        public IReadOnlyList<string> Texts => _texts;

        public Task WaitUntilEngineReadyAsync(CancellationToken cancellationToken) => waitGate(cancellationToken);

        public void ShowPreview(LivePreviewFrame frame)
        {
            _texts.Add(frame.Text);
            onShown?.Invoke();
        }

        public void ClearPreview() { }
    }

    private sealed class CountingStreamEngine(Action onCall) : ITranscriptionEngine
    {
        public string EngineId => "parakeet-tdt:cpu";
        public int Calls { get; private set; }

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Calls++;
            onCall();
            return Task.FromResult(new Transcript(audio.SessionId, "streamed", EngineId, DetectedLanguage: "en"));
        }
    }

    private sealed class ColdStartStreamingEffects(
        IAudioSnapshotSource audio,
        Func<CancellationToken, Task> waitGate) : IStreamingTranscriptionEffects
    {
        public bool LivePreviewEnabled => false;
        public ITranscriptionEngine? Engine { get; set; }
        public IAudioSnapshotSource? Audio => audio;
        public bool IsEngineInitializing { get; set; }
        public Task WaitUntilEngineReadyAsync(CancellationToken cancellationToken) => waitGate(cancellationToken);
    }
}
