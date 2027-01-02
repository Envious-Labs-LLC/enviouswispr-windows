using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Preview;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Pipeline.Meetings;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave14DMeetingLiveWordsTrimTests
{
    private const int SampleRate = MeetingAudioFormat.SampleRate;
    private const int MaxWindowSamples = SampleRate * LiveWordsRollingTrim.MaxUnconfirmedWindowSeconds;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly char[] LineBreakChars = ['\r', '\n'];

    public static TheoryData<string, string, string> RepeatedPunctuationCases => new()
    {
        { " Dive in.", " Dive in, I looked.", " Dive in. I looked." },
        { " Dive in", " Dive in, I looked.", " Dive in, I looked." },
        { " Dive in.", " Dive in. \"I looked.", " Dive in. \"I looked." },
        { " \u0646\u0639\u0645\u060C", " \u0646\u0639\u0645\u060C \u0623\u0639\u0631\u0641.", " \u0646\u0639\u0645\u060C \u0623\u0639\u0631\u0641." },
        { "\u6642\u9593\u304C\u306A\u304F\u306A\u308A\u3001", "\u6642\u9593\u304C\u306A\u304F\u306A\u308A\u3001\u8CBB\u7528\u3082\u3002", "\u6642\u9593\u304C\u306A\u304F\u306A\u308A\u3001\u8CBB\u7528\u3082\u3002" },
        { "Done!", "Done? Next step.", "Done! Next step." },
        { "Done;", "Done: next.", "Done; next." },
        { "\u306F\u3044\u3002", "\u306F\u3044\uFF0C\u304A\u9858\u3044\u3002", "\u306F\u3044\u3002\u304A\u9858\u3044\u3002" },
        { "\u0928\u092E\u0938\u094D\u0924\u0947\u0964", "\u0928\u092E\u0938\u094D\u0924\u0947\u0964 \u0905\u092C\u0964", "\u0928\u092E\u0938\u094D\u0924\u0947\u0964 \u0905\u092C\u0964" },
    };

    [Fact]
    public void SelectTrimBoundaryKeepsPriorSentenceWhileDisputedUpTo25SecondsAndReleasesAtPause()
    {
        // With two committed segments ([0..6s], [6..12s]) and words in dispute at 20s,
        // keep [6..12s] inside the window by returning 6s instead of 12s.
        var twoSegments = new[] { 6 * SampleRate, 12 * SampleRate };
        var kept = LiveWordsRollingTrim.SelectTrimBoundary(
            twoSegments,
            bufferStartSample: 0,
            retentionLineSample: 12 * SampleRate,
            latestSample: 20 * SampleRate,
            hasDisputedWords: true,
            maxUnconfirmedWindowSamples: MaxWindowSamples);
        Assert.Equal(6 * SampleRate, kept);

        // In a meeting pause (no words in dispute), release all committed audio at once (12s).
        var pauseBoundary = LiveWordsRollingTrim.SelectTrimBoundary(
            twoSegments,
            bufferStartSample: 0,
            retentionLineSample: 12 * SampleRate,
            latestSample: 20 * SampleRate,
            hasDisputedWords: false,
            maxUnconfirmedWindowSamples: MaxWindowSamples);
        Assert.Equal(12 * SampleRate, pauseBoundary);

        // With a single committed segment and disputed words, wait up to 25 s, then release at > 25 s.
        var singleSegment = new[] { 11 * SampleRate };
        Assert.Null(LiveWordsRollingTrim.SelectTrimBoundary(
            singleSegment,
            bufferStartSample: 0,
            retentionLineSample: 11 * SampleRate,
            latestSample: 20 * SampleRate,
            hasDisputedWords: true,
            maxUnconfirmedWindowSamples: MaxWindowSamples));
        Assert.Null(LiveWordsRollingTrim.SelectTrimBoundary(
            singleSegment,
            bufferStartSample: 0,
            retentionLineSample: 11 * SampleRate,
            latestSample: 25 * SampleRate,
            hasDisputedWords: true,
            maxUnconfirmedWindowSamples: MaxWindowSamples));
        Assert.Equal(11 * SampleRate, LiveWordsRollingTrim.SelectTrimBoundary(
            singleSegment,
            bufferStartSample: 0,
            retentionLineSample: 11 * SampleRate,
            latestSample: (25 * SampleRate) + 1,
            hasDisputedWords: true,
            maxUnconfirmedWindowSamples: MaxWindowSamples));

        // Without disputed words, a single committed segment releases immediately (no wait).
        Assert.Equal(11 * SampleRate, LiveWordsRollingTrim.SelectTrimBoundary(
            singleSegment,
            bufferStartSample: 0,
            retentionLineSample: 11 * SampleRate,
            latestSample: 19 * SampleRate,
            hasDisputedWords: false,
            maxUnconfirmedWindowSamples: MaxWindowSamples));

        // Never keep an older segment if holding it would exceed 25 s ([1..27s] = 26s > 25s -> advance to 14s).
        var longSegmentPair = new[] { 1 * SampleRate, 14 * SampleRate };
        Assert.Equal(14 * SampleRate, LiveWordsRollingTrim.SelectTrimBoundary(
            longSegmentPair,
            bufferStartSample: 0,
            retentionLineSample: 14 * SampleRate,
            latestSample: 27 * SampleRate,
            hasDisputedWords: true,
            maxUnconfirmedWindowSamples: MaxWindowSamples));
    }

    [Theory]
    [MemberData(nameof(RepeatedPunctuationCases))]
    public void RepeatedPunctuationSuppressionCoversLatinQuotesArabicAndCjk(
        string committed,
        string candidate,
        string expected)
    {
        var stitched = LiveWordsRollingTrim.StitchCommittedAndCandidate(committed, candidate);
        Assert.Equal(expected, stitched);
    }

    [Fact]
    public void ComputeCutIndexDoesNotCropUnrelatedFreshPhrases()
    {
        var committed = LiveWordsRollingTrim.TokenizeWords("Alpha beta.");
        var candidate = LiveWordsRollingTrim.TokenizeWords("Gamma delta.");
        Assert.Equal(0, LiveWordsRollingTrim.ComputeCutIndex(committed, candidate));
    }

    [Fact]
    public void SplitSettledAndDisputedKeepsTrailingPunctuationOnSettledPrefix()
    {
        var latinUnits = LiveWordsRollingTrim.TokenizeWords("Dive in. alpha");
        var (latinSettled, latinDisputed) = LiveWordsRollingTrim.SplitSettledAndDisputed(latinUnits, 2);
        Assert.Equal("Dive in.", LiveWordsRollingTrim.FormatFreshLine(latinSettled));
        Assert.Equal("alpha", LiveWordsRollingTrim.FormatFreshLine(latinDisputed));
        Assert.True(LiveWordsRollingTrim.EndsWithBoundaryPunctuation(LiveWordsRollingTrim.FormatFreshLine(latinSettled)));

        var japaneseUnits = LiveWordsRollingTrim.TokenizeWords("\u6642\u9593\u304C\u306A\u304F\u306A\u308A\u3001\u4EEE");
        var (jpSettled, jpDisputed) = LiveWordsRollingTrim.SplitSettledAndDisputed(japaneseUnits, 7);
        Assert.Equal("\u6642\u9593\u304C\u306A\u304F\u306A\u308A\u3001", LiveWordsRollingTrim.FormatFreshLine(jpSettled));
        Assert.Equal("\u4EEE", LiveWordsRollingTrim.FormatFreshLine(jpDisputed));
    }

    [Fact]
    public async Task FailedOrPreemptedDecodeDoesNotEraseUndecodedTailOnSubsequentPause()
    {
        var updateGate = new SemaphoreSlim(0, 16);
        var failedPassGate = new SemaphoreSlim(0, 4);
        var attempt = 0;
        await using var controller = new MeetingLiveWordsController(
            createEngine: () => new CallbackLivePreviewEngine(_ =>
            {
                var step = Interlocked.Increment(ref attempt);
                if (step == 2)
                {
                    failedPassGate.Release();
                    return null;
                }

                return step == 1 ? "First part." : "First part. Tail survived.";
            }),
            isEnabled: () => true,
            isDictationActive: () => false,
            getBackgroundPreemptionToken: () => CancellationToken.None);

        controller.LiveWordsUpdated += () => updateGate.Release();
        controller.BeginSession(Guid.NewGuid());
        await updateGate.WaitAsync(Patience); // BeginSession

        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(0, 2), elapsedMs: 2_000);
        await updateGate.WaitAsync(Patience); // Step 1 partial updated

        // Push 3s of new speech; Step 2 returns null, then silence arrives (>= 1200ms).
        // Because Step 2 did not mark the 3s tail decoded, pause must let Step 3 recover it.
        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(2, 3), elapsedMs: 5_000);
        await failedPassGate.WaitAsync(Patience);
        controller.PushSamples(MeetingTrackKind.Microphone, new float[SampleRate * 3 / 2], elapsedMs: 6_500);
        await updateGate.WaitAsync(Patience); // Step 3 recovered tail

        await controller.StopSessionAsync();
        var transcript = controller.CurrentTranscript;
        var firstIndex = transcript.IndexOf("First part.", StringComparison.Ordinal);
        var tailIndex = transcript.IndexOf("Tail survived.", StringComparison.Ordinal);
        Assert.True(firstIndex >= 0, $"Missing first part in: {transcript}");
        Assert.True(tailIndex > firstIndex, $"Missing or out-of-order recovered tail in: {transcript}");
    }

    [Fact]
    public async Task AModelThatIsReadyDuringTheCallShowsTheNextWords()
    {
        var model = "first";
        var heard = new SemaphoreSlim(0, 16);
        var shownBy = new List<string>();
        await using var controller = new MeetingLiveWordsController(
            createEngine: () =>
            {
                var mine = model;
                return new CallbackLivePreviewEngine(_ =>
                {
                    shownBy.Add(mine);
                    heard.Release();
                    return "Hello.";
                });
            },
            isEnabled: () => true,
            isDictationActive: () => false,
            getBackgroundPreemptionToken: () => CancellationToken.None,
            currentModel: () => model);
        controller.BeginSession(Guid.NewGuid());

        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(0, 2), elapsedMs: 2_000);
        Assert.True(await heard.WaitAsync(Patience));
        model = "second";
        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(2, 2), elapsedMs: 4_000);
        Assert.True(await heard.WaitAsync(Patience));

        await controller.StopSessionAsync();
        Assert.Equal("first", shownBy[0]);
        Assert.Equal("second", shownBy[^1]);
    }

    [Fact]
    public async Task MeetingLiveWordsControllerRetainsOverlapForDisputedWordsPreventingCutWordSplit()
    {
        var updateGate = new SemaphoreSlim(0, 16);
        var sawDisputedCutWindow = false;
        await using var controller = new MeetingLiveWordsController(
            createEngine: () => new CallbackLivePreviewEngine(samples =>
            {
                var (startSec, endSec) = DecodeRange(samples);

                // If the window opened right at 6s without keeping the prior overlap sentence,
                // simulate leftover "-ly" decoding as the phantom word "Lastly, the west coast.".
                if (startSec >= 6)
                {
                    sawDisputedCutWindow = true;
                    return "Lastly, the west coast.";
                }

                return (startSec, endSec) switch
                {
                    (0, <= 2) => "We forecasted.",
                    (0, <= 4) => "We forecasted. Exact",
                    (0, <= 6) => "We forecasted. Exactly.",
                    _ => "We forecasted. Exactly, the west coast.",
                };
            }),
            isEnabled: () => true,
            isDictationActive: () => false,
            getBackgroundPreemptionToken: () => CancellationToken.None);

        controller.LiveWordsUpdated += () => updateGate.Release();
        controller.BeginSession(Guid.NewGuid());
        await updateGate.WaitAsync(Patience); // BeginSession notification

        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(0, 2), elapsedMs: 2_000);
        await updateGate.WaitAsync(Patience);

        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(2, 2), elapsedMs: 4_000);
        await updateGate.WaitAsync(Patience);

        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(4, 2), elapsedMs: 6_000);
        await updateGate.WaitAsync(Patience);

        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(6, 2), elapsedMs: 8_000);
        await updateGate.WaitAsync(Patience);

        await controller.StopSessionAsync();

        var transcript = controller.CurrentTranscript;
        Assert.False(sawDisputedCutWindow);
        Assert.Contains("We forecasted.", transcript, StringComparison.Ordinal);
        Assert.Contains("Exactly, the west coast.", transcript, StringComparison.Ordinal);
        Assert.DoesNotContain("Lastly", transcript, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MeetingLiveWordsControllerRespects25SecondDisputedCapAndQuietPauseRelease()
    {
        // 1. Quiet pause must flush settled/retained overlap and never re-decode finished speech on subsequent silence.
        var pauseUpdateGate = new SemaphoreSlim(0, 16);
        var pauseDecodeCount = 0;
        await using (var pauseController = new MeetingLiveWordsController(
            createEngine: () => new CallbackLivePreviewEngine(samples =>
            {
                var count = Interlocked.Increment(ref pauseDecodeCount);
                var (_, endSec) = DecodeRange(samples);
                return count switch
                {
                    1 => "Settle now.",
                    2 => "Settle now. trailing",
                    _ => endSec >= 6 ? "Settle now. finish" : "Settle now.",
                };
            }),
            isEnabled: () => true,
            isDictationActive: () => false,
            getBackgroundPreemptionToken: () => CancellationToken.None))
        {
            pauseController.LiveWordsUpdated += () => pauseUpdateGate.Release();
            pauseController.BeginSession(Guid.NewGuid());
            await pauseUpdateGate.WaitAsync(Patience); // BeginSession

            pauseController.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(0, 2), elapsedMs: 2_000);
            await pauseUpdateGate.WaitAsync(Patience);

            pauseController.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(2, 2), elapsedMs: 4_000);
            await pauseUpdateGate.WaitAsync(Patience);

            pauseController.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(4, 2), elapsedMs: 6_000);
            await pauseUpdateGate.WaitAsync(Patience);

            // Feed 1.5s of silence (>= SilenceCommitGapMs = 1200ms); silence flush commits partial and drops overlap.
            pauseController.PushSamples(MeetingTrackKind.Microphone, new float[SampleRate * 3 / 2], elapsedMs: 7_500);
            await pauseUpdateGate.WaitAsync(Patience);
            Assert.Contains("finish", pauseController.CurrentTranscript, StringComparison.Ordinal);

            var callsAtPause = Volatile.Read(ref pauseDecodeCount);
            pauseController.PushSamples(MeetingTrackKind.Microphone, new float[SampleRate * 2], elapsedMs: 9_500);
            pauseController.PushSamples(MeetingTrackKind.Microphone, new float[SampleRate * 2], elapsedMs: 11_500);
            await Task.Delay(150);

            Assert.Equal(callsAtPause, Volatile.Read(ref pauseDecodeCount));
            await pauseController.StopSessionAsync();
        }

        // 2. Continuous changing words must never cause rolling decode window to exceed 25 s (400,000 samples).
        var capUpdateGate = new SemaphoreSlim(0, 64);
        var capCall = 0;
        var observedLengths = new List<int>();
        await using var capController = new MeetingLiveWordsController(
            createEngine: () => new CallbackLivePreviewEngine(samples =>
            {
                lock (observedLengths)
                {
                    observedLengths.Add(samples.Length);
                }

                var idx = Interlocked.Increment(ref capCall);
                return $"Anchor line. disputed{idx}";
            }),
            isEnabled: () => true,
            isDictationActive: () => false,
            getBackgroundPreemptionToken: () => CancellationToken.None);

        capController.LiveWordsUpdated += () => capUpdateGate.Release();
        capController.BeginSession(Guid.NewGuid());
        await capUpdateGate.WaitAsync(Patience); // BeginSession

        for (var sec = 0; sec < 28; sec += 2)
        {
            capController.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(sec, 2), elapsedMs: (sec + 2) * 1_000L);
            await capUpdateGate.WaitAsync(Patience);
        }

        await capController.StopSessionAsync();
        Assert.NotEmpty(observedLengths);
        Assert.All(observedLengths, length => Assert.True(
            length <= MaxWindowSamples,
            $"Snapshot window exceeded 25 s cap: {length} > {MaxWindowSamples}."));
    }

    [Fact]
    public async Task MeetingLiveWordsControllerSuppressesRepeatedPunctuationAcrossCommittedLineSeam()
    {
        // Latin seam: "Dive in." + overlap decode "Dive in, I looked." -> second line starts cleanly with "I looked."
        await AssertNoRepeatedPunctuationInControllerAsync(
            firstText: "Dive in.",
            secondDisputedPrefix: "Dive in. alpha",
            thirdDisputedPrefix: "Dive in. beta",
            fourthWindowOverlap: "Dive in, I looked.",
            expectedFirstLineFragment: "Dive in.",
            expectedSecondLineFragment: "I looked.",
            forbiddenFragment: ", I looked.");

        // Japanese seam: "時間がなくなり、" + "時間がなくなり、費用も。" -> second line starts cleanly with "費用も。"
        await AssertNoRepeatedPunctuationInControllerAsync(
            firstText: "\u6642\u9593\u304C\u306A\u304F\u306A\u308A\u3001",
            secondDisputedPrefix: "\u6642\u9593\u304C\u306A\u304F\u306A\u308A\u3001\u4EEE",
            thirdDisputedPrefix: "\u6642\u9593\u304C\u306A\u304F\u306A\u308A\u3001\u898B",
            fourthWindowOverlap: "\u6642\u9593\u304C\u306A\u304F\u306A\u308A\u3001\u8CBB\u7528\u3082\u3002",
            expectedFirstLineFragment: "\u6642\u9593\u304C\u306A\u304F\u306A\u308A\u3001",
            expectedSecondLineFragment: "\u8CBB\u7528\u3082\u3002",
            forbiddenFragment: "\u3001\u8CBB\u7528\u3082\u3002");
    }

    private static async Task AssertNoRepeatedPunctuationInControllerAsync(
        string firstText,
        string secondDisputedPrefix,
        string thirdDisputedPrefix,
        string fourthWindowOverlap,
        string expectedFirstLineFragment,
        string expectedSecondLineFragment,
        string forbiddenFragment)
    {
        var updateGate = new SemaphoreSlim(0, 16);
        var call = 0;
        await using var controller = new MeetingLiveWordsController(
            createEngine: () => new CallbackLivePreviewEngine(_ =>
            {
                var step = Interlocked.Increment(ref call);
                return step switch
                {
                    1 => firstText,
                    2 => secondDisputedPrefix,
                    3 => thirdDisputedPrefix,
                    _ => fourthWindowOverlap,
                };
            }),
            isEnabled: () => true,
            isDictationActive: () => false,
            getBackgroundPreemptionToken: () => CancellationToken.None);

        controller.LiveWordsUpdated += () => updateGate.Release();
        controller.BeginSession(Guid.NewGuid());
        await updateGate.WaitAsync(Patience); // BeginSession

        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(0, 2), elapsedMs: 2_000);
        await updateGate.WaitAsync(Patience);
        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(2, 2), elapsedMs: 4_000);
        await updateGate.WaitAsync(Patience);
        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(4, 2), elapsedMs: 6_000);
        await updateGate.WaitAsync(Patience);
        controller.PushSamples(MeetingTrackKind.Microphone, BuildEncodedSpeech(6, 2), elapsedMs: 8_000);
        await updateGate.WaitAsync(Patience);

        await controller.StopSessionAsync();
        var lines = controller.CurrentTranscript.Split(LineBreakChars, StringSplitOptions.RemoveEmptyEntries);
        Assert.True(lines.Length >= 2, $"Expected >= 2 committed lines, got: {controller.CurrentTranscript}");
        Assert.Contains(expectedFirstLineFragment, lines[0], StringComparison.Ordinal);
        Assert.Contains(expectedSecondLineFragment, lines[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(forbiddenFragment, lines[^1], StringComparison.Ordinal);
    }

    private static float[] BuildEncodedSpeech(int startSecond, int durationSeconds)
    {
        var totalSamples = durationSeconds * SampleRate;
        var samples = new float[totalSamples];
        for (var i = 0; i < totalSamples; i++)
        {
            var sec = startSecond + (i / SampleRate);
            var amp = 0.1f + (sec * 0.002f);
            samples[i] = i % 2 == 0 ? amp : -amp;
        }

        return samples;
    }

    private static (int StartSecond, int EndSecond) DecodeRange(float[] samples)
    {
        if (samples.Length == 0)
        {
            return (0, 0);
        }

        var firstAmp = Math.Abs(samples[0]);
        var startSec = (int)Math.Round((firstAmp - 0.1f) / 0.002f);
        var durationSec = (int)Math.Round((double)samples.Length / SampleRate);
        return (startSec, startSec + durationSec);
    }

    private sealed class CallbackLivePreviewEngine(Func<float[], string?> recognizer)
        : ILivePreviewEngine, IAbortableLivePreviewEngine, IAsyncDisposable
    {
        public string EngineId => "test-live-preview";

        public Task<RuntimeWorkerResult> StartAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeWorkerResult(true, RuntimeWorkerState.Ready));

        public Task<LivePreviewUpdate> PreviewAsync(
            AudioSnapshot snapshot,
            long sequence,
            CancellationToken cancellationToken = default)
        {
            var text = recognizer(snapshot.Samples.ToArray());
            return Task.FromResult(text is null
                ? new LivePreviewUpdate(snapshot.SessionId.Value, sequence, Succeeded: false, string.Empty)
                : new LivePreviewUpdate(snapshot.SessionId.Value, sequence, Succeeded: true, text));
        }

        public Task<RuntimeWorkerResult> StopAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeWorkerResult(true, RuntimeWorkerState.Stopped));

        public Task<RuntimeWorkerAbortResult> AbortAsync(TimeSpan deadline) =>
            Task.FromResult(new RuntimeWorkerAbortResult(RuntimeWorkerAbortOutcome.Exited, WorkerProcessId: null));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
