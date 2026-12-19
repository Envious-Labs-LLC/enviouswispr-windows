using System.Text.RegularExpressions;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Wave 14E: Calm Setup lips + consumed-take ReduceMotion tracking (#5457/#5467) and
/// monotonic overlay meter smooth drain across UI dispatch gaps (#5383).
/// </summary>
public sealed class Wave14ESetupLipsAndMeterDrainTests
{
    [Fact]
    public void CalmSetupLipsRestOnIdleAcrossPagesExceptPracticeListening()
    {
        foreach (OnboardingStep step in Enum.GetValues<OnboardingStep>())
        {
            foreach (OnboardingPracticeState practiceState in Enum.GetValues<OnboardingPracticeState>())
            {
                var expected = step == OnboardingStep.Practice &&
                    practiceState == OnboardingPracticeState.Listening
                    ? RainbowLipsMood.Equalizer
                    : RainbowLipsMood.Idle;

                Assert.Equal(expected, SetupLipsStateTracker.ResolveMood(step, practiceState));
            }
        }
    }

    [Fact]
    public void SetupLipsStateTrackerFiresOnlyOnLanguageMatchSelectionAndWorkedNeverOnArrival()
    {
        var tracker = new SetupLipsStateTracker();
        tracker.SyncBaselines(
            LanguageCatalog.AutomaticCode,
            FinalAsrEngine.Parakeet,
            ParakeetModelIds.Final,
            OnboardingPolishChoiceKind.EgOne,
            EgOneModelCatalog.MiniId,
            cloudModelId: null,
            OnboardingPracticeState.Waiting);

        Assert.Equal(0, tracker.Take);

        // Arriving on any Setup step keeps Take == 0 cleanly (no distracting page-arrival bursts).
        foreach (OnboardingStep step in Enum.GetValues<OnboardingStep>())
        {
            tracker.SyncScreenArrival(
                step,
                LanguageCatalog.AutomaticCode,
                FinalAsrEngine.Parakeet,
                ParakeetModelIds.Final,
                OnboardingPolishChoiceKind.EgOne,
                EgOneModelCatalog.MiniId,
                cloudModelId: null,
                OnboardingPracticeState.Waiting);
        }

        Assert.Equal(0, tracker.Take);

        // Language page: matching baseline stays calm; matching a different language fires one-shot Speaking once.
        Assert.False(tracker.ObserveLanguageMatched(LanguageCatalog.AutomaticCode));
        Assert.Equal(0, tracker.Take);

        Assert.True(tracker.ObserveLanguageMatched("es"));
        Assert.Equal(1, tracker.Take);
        Assert.Equal(RainbowLipsMood.Speaking, tracker.BurstMood);
        Assert.Equal(RainbowLipsMotion.GreetingBurstDurationSeconds, tracker.BurstDurationSeconds);

        Assert.False(tracker.ObserveLanguageMatched("es"));
        Assert.Equal(1, tracker.Take);

        Assert.True(tracker.ObserveLanguageMatched("fr-FR"));
        Assert.Equal(2, tracker.Take);

        // Speech model selection: same choice stays calm, picking another model ripples once.
        Assert.False(tracker.ObserveSpeechSelected(FinalAsrEngine.Parakeet, ParakeetModelIds.Final));
        Assert.Equal(2, tracker.Take);

        Assert.True(tracker.ObserveSpeechSelected(FinalAsrEngine.Whisper, WhisperModelIds.Final));
        Assert.Equal(3, tracker.Take);
        Assert.Equal(RainbowLipsMood.Happy, tracker.BurstMood);
        Assert.Equal(RainbowLipsMotion.BurstDurationSeconds, tracker.BurstDurationSeconds);

        Assert.False(tracker.ObserveSpeechSelected(FinalAsrEngine.Whisper, WhisperModelIds.Final));
        Assert.Equal(3, tracker.Take);

        // AI polish selection: changing EG-1 size or Cloud provider/model ripples once; redundant selection stays calm.
        Assert.False(tracker.ObservePolishSelected(OnboardingPolishChoiceKind.EgOne, EgOneModelCatalog.MiniId, null));
        Assert.Equal(3, tracker.Take);

        Assert.True(tracker.ObservePolishSelected(OnboardingPolishChoiceKind.EgOne, EgOneModelCatalog.FullId, null));
        Assert.Equal(4, tracker.Take);
        Assert.Equal(RainbowLipsMood.Happy, tracker.BurstMood);

        Assert.True(tracker.ObservePolishSelected(OnboardingPolishChoiceKind.OpenAI, EgOneModelCatalog.FullId, "gpt-5-mini"));
        Assert.Equal(5, tracker.Take);

        Assert.False(tracker.ObservePolishSelected(OnboardingPolishChoiceKind.OpenAI, EgOneModelCatalog.FullId, "gpt-5-mini"));
        Assert.Equal(5, tracker.Take);

        Assert.True(tracker.ObservePolishSelected(OnboardingPolishChoiceKind.OpenAI, EgOneModelCatalog.FullId, "gpt-5"));
        Assert.Equal(6, tracker.Take);

        // Practice: Listening stays live voice; reaching Worked fires one Triumph grin and does not repeat on re-render.
        Assert.False(tracker.ObservePracticeState(OnboardingPracticeState.Listening));
        Assert.Equal(6, tracker.Take);

        Assert.True(tracker.ObservePracticeState(OnboardingPracticeState.Worked));
        Assert.Equal(7, tracker.Take);
        Assert.Equal(RainbowLipsMood.Triumph, tracker.BurstMood);
        Assert.Equal(RainbowLipsMotion.GrinBurstDurationSeconds, tracker.BurstDurationSeconds);

        Assert.False(tracker.ObservePracticeState(OnboardingPracticeState.Worked));
        Assert.Equal(7, tracker.Take);

        // A second attempt reaching Worked fires again, whereas re-entering Practice already Worked stays calm.
        Assert.False(tracker.ObservePracticeState(OnboardingPracticeState.Listening));
        Assert.True(tracker.ObservePracticeState(OnboardingPracticeState.Worked));
        Assert.Equal(8, tracker.Take);

        tracker.SyncScreenArrival(
            OnboardingStep.Practice,
            "fr-FR",
            FinalAsrEngine.Whisper,
            WhisperModelIds.Final,
            OnboardingPolishChoiceKind.OpenAI,
            EgOneModelCatalog.FullId,
            "gpt-5",
            OnboardingPracticeState.Worked);
        Assert.False(tracker.ObservePracticeState(OnboardingPracticeState.Worked));
        Assert.Equal(8, tracker.Take);
    }

    [Fact]
    public void BurstTrackerTracksConsumedTakesAcrossReduceMotionToggles()
    {
        var burstTracker = new RainbowLipsBurstTracker();

        // 1. Fresh take 1 arms smoothly when ReduceMotion is false and settles back to Idle once expired.
        Assert.True(burstTracker.TryArmTake(
            take: 1,
            RainbowLipsMood.Happy,
            RainbowLipsMotion.BurstDurationSeconds,
            nowSeconds: 1.0,
            reduceMotion: false,
            externalClock: false));
        Assert.Equal(1, burstTracker.ConsumedTake);
        Assert.True(burstTracker.HasActiveBurst);

        var mid = burstTracker.SampleActiveBurst(nowSeconds: 1.25, externalClock: false);
        Assert.Equal(RainbowLipsMood.Happy, mid.BurstMood);
        Assert.Equal(0.25, mid.SinceBurstSeconds!.Value, precision: 6);

        var burstFrame = RainbowLipsMotion.EvaluateFrame(
            RainbowLipsMood.Idle,
            wallSeconds: 1.25,
            sinceStateChangeSeconds: 1.25,
            sinceBurstSeconds: mid.SinceBurstSeconds,
            burstMood: mid.BurstMood,
            burstDurationSeconds: mid.DurationSeconds);
        Assert.Equal(RainbowLipsMood.Happy, burstFrame.EffectiveMood);

        // 2. Toggle ReduceMotion off -> on -> off mid-burst / post-burst on consumed take 1: resumes calm Idle without replay.
        burstTracker.ClearActiveBurst();
        Assert.False(burstTracker.HasActiveBurst);
        Assert.Equal(1, burstTracker.ConsumedTake);

        Assert.False(burstTracker.TryArmTake(
            take: 1,
            RainbowLipsMood.Happy,
            RainbowLipsMotion.BurstDurationSeconds,
            nowSeconds: 2.0,
            reduceMotion: false,
            externalClock: false));
        Assert.False(burstTracker.HasActiveBurst);

        var resumedFrame = RainbowLipsMotion.EvaluateFrame(
            RainbowLipsMood.Idle,
            wallSeconds: 2.0,
            sinceStateChangeSeconds: 2.0,
            sinceBurstSeconds: burstTracker.SampleActiveBurst(2.0, externalClock: false).SinceBurstSeconds);
        Assert.Equal(RainbowLipsMood.Idle, resumedFrame.EffectiveMood);

        // 3. Take 2 arriving while ReduceMotion is true is still consumed and never plays retroactively on toggle off.
        Assert.False(burstTracker.TryArmTake(
            take: 2,
            RainbowLipsMood.Triumph,
            RainbowLipsMotion.GrinBurstDurationSeconds,
            nowSeconds: 3.0,
            reduceMotion: true,
            externalClock: false));
        Assert.Equal(2, burstTracker.ConsumedTake);
        Assert.False(burstTracker.HasActiveBurst);

        Assert.False(burstTracker.TryArmTake(
            take: 2,
            RainbowLipsMood.Triumph,
            RainbowLipsMotion.GrinBurstDurationSeconds,
            nowSeconds: 3.5,
            reduceMotion: false,
            externalClock: false));
        Assert.False(burstTracker.HasActiveBurst);

        // 4. Fresh take 3 after ReduceMotion is off plays cleanly and finishes smoothly at DurationSeconds.
        Assert.True(burstTracker.TryArmTake(
            take: 3,
            RainbowLipsMood.Triumph,
            RainbowLipsMotion.GrinBurstDurationSeconds,
            nowSeconds: 4.0,
            reduceMotion: false,
            externalClock: false));
        Assert.Equal(3, burstTracker.ConsumedTake);
        Assert.Equal(
            RainbowLipsMood.Triumph,
            RainbowLipsMotion.EvaluateFrame(
                RainbowLipsMood.Idle,
                wallSeconds: 4.4,
                sinceStateChangeSeconds: 4.4,
                sinceBurstSeconds: 0.4,
                burstMood: RainbowLipsMood.Triumph,
                burstDurationSeconds: RainbowLipsMotion.GrinBurstDurationSeconds).EffectiveMood);

        var expired = burstTracker.SampleActiveBurst(nowSeconds: 5.3, externalClock: false);
        Assert.Null(expired.SinceBurstSeconds);
        Assert.False(burstTracker.HasActiveBurst);

        // 5. Manual tap bursts do not alter ConsumedTake so subsequent tracker takes still arm cleanly.
        Assert.True(burstTracker.ArmManualBurst(
            RainbowLipsMood.Happy,
            RainbowLipsMotion.BurstDurationSeconds,
            nowSeconds: 6.0,
            reduceMotion: false,
            externalClock: false));
        Assert.Equal(3, burstTracker.ConsumedTake);
        Assert.True(burstTracker.TryArmTake(
            take: 4,
            RainbowLipsMood.Speaking,
            RainbowLipsMotion.GreetingBurstDurationSeconds,
            nowSeconds: 6.1,
            reduceMotion: false,
            externalClock: false));
        Assert.Equal(4, burstTracker.ConsumedTake);
    }

    [Fact]
    public void RecordingLevelHistoryAdvancesAcrossSkippedDispatchIntervals()
    {
        var history = new RecordingLevelHistory();
        Assert.True(history.Sample(0.8f, TimeSpan.FromMilliseconds(0)));
        Assert.True(history.Sample(0.9f, TimeSpan.FromMilliseconds(50)));
        Assert.True(history.Sample(1.0f, TimeSpan.FromMilliseconds(100)));

        // Stall of 250 ms = 5 intervals (4 skipped slots + 1 current sample).
        Assert.True(history.Sample(0.05f, TimeSpan.FromMilliseconds(350)));

        // Previous peaks shifted 5 positions left instead of lingering 1 slot from the right edge.
        Assert.Equal(0.05f, history.Levels[^1]);
        Assert.Equal(0f, history.Levels[^2]);
        Assert.Equal(0f, history.Levels[^3]);
        Assert.Equal(0f, history.Levels[^4]);
        Assert.Equal(0f, history.Levels[^5]);
        Assert.Equal(1.0f, history.Levels[^6]);
        Assert.Equal(0.9f, history.Levels[^7]);
        Assert.Equal(0.8f, history.Levels[^8]);

        // Extended >= 1200 ms stall drains all prior slots to silence floor, keeping only the fresh sample.
        Assert.True(history.Sample(0.3f, TimeSpan.FromMilliseconds(2000)));
        Assert.Equal(0.3f, history.Levels[^1]);
        for (var i = 0; i < RecordingLevelHistory.Capacity - 1; i++)
        {
            Assert.Equal(0f, history.Levels[i]);
        }
    }

    [Fact]
    public void RecordingMeterDrainDecaysSmoothlyAcrossGapsAndNeverJumpsBackOnCatchup()
    {
        var drain = new RecordingMeterDrain();
        var frozenPeaks = new float[RecordingLevelHistory.Capacity];
        frozenPeaks[^3] = 0.6f;
        frozenPeaks[^2] = 0.8f;
        frozenPeaks[^1] = 1.0f;

        // Initial render adopts source peaks directly.
        Assert.True(drain.Advance(frozenPeaks, TimeSpan.Zero));
        Assert.Equal(1.0f, drain.DisplayedLevels[^1]);

        // Within the 100 ms grace interval, unchanged history does not prematurely flatten bars.
        Assert.False(drain.Advance(frozenPeaks, TimeSpan.FromMilliseconds(60)));
        Assert.Equal(1.0f, drain.DisplayedLevels[^1]);

        // Once dispatch stalls past DrainGraceInterval, bars advance left and decay monotonically toward floor (0).
        Assert.True(drain.Advance(frozenPeaks, TimeSpan.FromMilliseconds(150)));
        var firstDrainPeak = drain.DisplayedLevels.Max();
        Assert.True(firstDrainPeak is > 0f and < 1.0f, $"Expected smooth partial drain, got {firstDrainPeak}.");

        Assert.True(drain.AdvanceIfStalled(TimeSpan.FromMilliseconds(250)));
        var secondDrainPeak = drain.DisplayedLevels.Max();
        Assert.True(secondDrainPeak < firstDrainPeak, "Subsequent stalled interval should continue decaying.");

        // Prolonged stall settles completely to rest floor (0f) and then stops dirtying frames.
        Assert.True(drain.AdvanceIfStalled(TimeSpan.FromMilliseconds(1600)));
        Assert.All(drain.DisplayedLevels, level => Assert.Equal(0f, level));
        Assert.False(drain.AdvanceIfStalled(TimeSpan.FromMilliseconds(1800)));

        // Catching up with a lagging source array after drain keeps drained slots low instead of snapping back to 1.0f.
        var laggedCatchUp = new float[RecordingLevelHistory.Capacity];
        laggedCatchUp[^3] = 0.8f;
        laggedCatchUp[^2] = 1.0f;
        laggedCatchUp[^1] = 0.15f;
        Assert.True(drain.Advance(laggedCatchUp, TimeSpan.FromMilliseconds(1850)));
        Assert.Equal(0f, drain.DisplayedLevels[^2]);
        Assert.Equal(0.15f, drain.DisplayedLevels[^1]);

        // Flatten immediately zeros all displayed bars and Reset clears state cleanly.
        drain.Flatten();
        Assert.All(drain.DisplayedLevels, level => Assert.Equal(0f, level));
        drain.Reset();
        Assert.All(drain.DisplayedLevels, level => Assert.Equal(0f, level));
    }

    [Fact]
    public void AppWiringAndHotPathsRespectCalmSetupLipsZeroAllocationDrainAndDisjointFiles()
    {
        var root = FindRepositoryRoot();
        var appDir = Path.Combine(root, "src", "Production", "EnviousWispr.App");

        var lipsControlSource = File.ReadAllText(Path.Combine(appDir, "Controls", "RainbowLipsControl.xaml.cs"));
        var timersSource = File.ReadAllText(Path.Combine(appDir, "MainWindow.Onboarding.TimersAndFocus.cs"));
        var renderingSource = File.ReadAllText(Path.Combine(appDir, "MainWindow.Onboarding.Rendering.cs"));
        var onboardingSource = File.ReadAllText(Path.Combine(appDir, "MainWindow.Onboarding.cs"));
        var stepsSource = File.ReadAllText(Path.Combine(appDir, "MainWindow.Onboarding.Steps.cs"));
        var surfaceSource = File.ReadAllText(Path.Combine(appDir, "Overlay", "OverlayRecordingSurface.cs"));
        var overlayWindowSource = File.ReadAllText(Path.Combine(appDir, "DictationOverlayWindow.xaml.cs"));

        // RainbowLipsControl wires consumed-take tracking and clears active bursts on ReduceMotion and visibility drop.
        Assert.Contains("RainbowLipsBurstTracker", lipsControlSource, StringComparison.Ordinal);
        Assert.Contains("BurstTakeProperty", lipsControlSource, StringComparison.Ordinal);
        Assert.Contains("ApplyTake(", lipsControlSource, StringComparison.Ordinal);
        Assert.Contains("_burstTracker.ClearActiveBurst()", lipsControlSource, StringComparison.Ordinal);

        // Setup lips rest calmly without page-arrival, mic-permission, or key-rehearsal TriggerBurst distractions.
        Assert.Contains("SetupLipsStateTracker.ResolveMood", timersSource, StringComparison.Ordinal);
        Assert.Contains("OnboardingRainbowLips.ApplyTake(", timersSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_onboardingLanguageSpeakingActive", onboardingSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_onboardingLanguageSpeakingActive", renderingSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_drawnMicAllowed", renderingSource, StringComparison.Ordinal);
        Assert.DoesNotContain("TriggerBurst()", timersSource, StringComparison.Ordinal);
        Assert.DoesNotContain("TriggerBurst()", renderingSource, StringComparison.Ordinal);
        Assert.DoesNotContain("TriggerBurst()", onboardingSource, StringComparison.Ordinal);
        Assert.DoesNotContain("TriggerBurst()", stepsSource, StringComparison.Ordinal);

        // OverlayRecordingSurface keeps pre-allocated drain trackers and zero heap allocations in hot-path methods.
        Assert.Contains("RecordingMeterDrain", surfaceSource, StringComparison.Ordinal);
        Assert.Contains("AdvanceMeterDrainIfStalled", surfaceSource, StringComparison.Ordinal);
        Assert.Contains("Stopwatch.GetElapsedTime", surfaceSource, StringComparison.Ordinal);
        Assert.Contains("AdvanceMeterDrainIfStalled(_activeDesign, now)", overlayWindowSource, StringComparison.Ordinal);

        var drawMethod = Regex.Match(
            surfaceSource,
            @"public void DrawLevelHistory\(\s*RecordingPillDesign activeDesign,\s*RecordingLevelHistory history,\s*TimeSpan monotonicTimestamp\).*?public void ResetLevelVisuals",
            RegexOptions.Singleline);
        Assert.True(drawMethod.Success);
        Assert.DoesNotContain("new ", drawMethod.Value, StringComparison.Ordinal);

        var drawMeterMethod = Regex.Match(
            surfaceSource,
            @"private static void DrawMeter\(.*?private static Windows\.UI\.Color Blend",
            RegexOptions.Singleline);
        Assert.True(drawMeterMethod.Success);
        Assert.DoesNotContain("new ", drawMeterMethod.Value, StringComparison.Ordinal);

        // Verify zero typographic em/en dashes across all edited production files.
        string[] editedFiles =
        [
            Path.Combine(root, "src", "Production", "EnviousWispr.Core", "Presentation", "RainbowLipsMotion.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Core", "Presentation", "RecordingLevelHistory.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Presentation", "SetupLipsStateTracker.cs"),
            Path.Combine(appDir, "Controls", "RainbowLipsControl.xaml.cs"),
            Path.Combine(appDir, "MainWindow.Onboarding.cs"),
            Path.Combine(appDir, "MainWindow.Onboarding.Steps.cs"),
            Path.Combine(appDir, "MainWindow.Onboarding.Rendering.cs"),
            Path.Combine(appDir, "MainWindow.Onboarding.TimersAndFocus.cs"),
            Path.Combine(appDir, "Overlay", "OverlayRecordingSurface.cs"),
            Path.Combine(appDir, "DictationOverlayWindow.xaml.cs"),
        ];
        foreach (var path in editedFiles)
        {
            var content = File.ReadAllText(path);
            Assert.DoesNotContain("\u2014", content, StringComparison.Ordinal);
            Assert.DoesNotContain("\u2013", content, StringComparison.Ordinal);
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
