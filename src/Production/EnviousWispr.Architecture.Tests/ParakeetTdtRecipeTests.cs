using EnviousWispr.ASR;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Architecture.Tests;

public sealed partial class ParakeetTdtRecipeTests
{
    private static readonly string[] TestTokens =
    [
        " the",     // 0
        " The",     // 1
        " cat",     // 2
        "s",        // 3
        ".",        // 4
        " sat",     // 5
        " on",      // 6
        " mat",     // 7
        "?",        // 8
        " le",      // 9
        " chat",    // 10
        " привет",  // 11
        "<unk>",    // 12
        "<blk>",    // 13
    ];

    private const int BlankIndex = 13;

    private static ParakeetVocabulary CreateVocab() =>
        ParakeetVocabulary.FromTokens(TestTokens, BlankIndex);

    private static ParakeetTdtRecipe CreateRecipe(
        ScriptedRecipeBackend backend,
        ParakeetVocabulary? vocabulary = null,
        int maxSymbolsPerStep = ParakeetTdtRecipe.MaxSymbolsPerStep) =>
        new(backend, vocabulary ?? CreateVocab(), maxSymbolsPerStep);

    private static float[] Silence(double seconds) =>
        new float[(int)(seconds * ParakeetTdtRecipe.SampleRate)];

    private static float[] Loud(double seconds)
    {
        var samples = new float[(int)(seconds * ParakeetTdtRecipe.SampleRate)];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = i % 2 == 0 ? 0.1f : -0.1f;
        }

        return samples;
    }

    private static float[] Concat(params float[][] parts)
    {
        var total = parts.Sum(part => part.Length);
        var result = new float[total];
        var offset = 0;
        foreach (var part in parts)
        {
            Array.Copy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }

        return result;
    }

    [Fact]
    public void ShortTakeUpToFifteenSecondsRunsOneUnpaddedFrameAlignedPass()
    {
        var backend = new ScriptedRecipeBackend();
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        // 3.0s (48,000) + 100 samples = 48,100 -> rounds up to 38 whole frames = 48,640 samples.
        var samples = new float[48_100];
        Array.Fill(samples, 0.05f);
        var result = recipe.Transcribe(samples, null, null, runContext, CancellationToken.None);

        Assert.Equal([(48_640, 48_640)], backend.PreprocessCalls);
        Assert.Equal(1, result.WindowCount);
        Assert.Equal(0, result.RepairCount);
    }

    [Fact]
    public void FifteenSecondBoundaryIsOnePassAndOverFifteenSecondsSwitchesToPaddedWindows()
    {
        var onePassBackend = new ScriptedRecipeBackend();
        using var onePassContext = onePassBackend.CreateRunContext(CancellationToken.None);
        var onePassResult = CreateRecipe(onePassBackend).Transcribe(
            Loud(15.0), null, null, onePassContext, CancellationToken.None);

        // 15.0s = 240,000 samples (187.5 frames -> frame-aligned 188 frames = 240,640 samples) stays single-pass.
        Assert.Equal([(240_640, 240_640)], onePassBackend.PreprocessCalls);
        Assert.Equal(1, onePassResult.WindowCount);

        var windowedBackend = new ScriptedRecipeBackend();
        using var windowedContext = windowedBackend.CreateRunContext(CancellationToken.None);
        var windowedResult = CreateRecipe(windowedBackend).Transcribe(
            Concat(Loud(15.0), Loud(0.08)), null, null, windowedContext, CancellationToken.None);

        Assert.True(windowedResult.WindowCount >= 2);
        Assert.All(windowedBackend.PreprocessCalls, call => Assert.Equal(ParakeetTdtRecipe.WindowSamples, call.BufferLength));
    }

    [Fact]
    public void LongFortySecondTakeUsesFixedStrideWithBackfilledLastChunkAndFreshStates()
    {
        var backend = new ScriptedRecipeBackend();
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var result = recipe.Transcribe(Loud(40.0), null, null, runContext, CancellationToken.None);

        Assert.Equal(3, result.WindowCount);
        Assert.Equal(
            [
                (240_000, 238_080),
                (240_000, 238_080 + 1_280),
                (240_000, 238_080),
            ],
            backend.PreprocessCalls.Take(3));
        // Nothing answered, so repair decodes follow the three windows; each decode starts fresh too.
        Assert.Equal(backend.PreprocessCalls.Count, backend.FirstStepStates.Count);
        Assert.All(backend.FirstStepStates, state =>
        {
            Assert.All(state.State1, v => Assert.Equal(0f, v));
            Assert.All(state.State2, v => Assert.Equal(0f, v));
        });
    }

    [Fact]
    public void FortyPointFiveSecondRecordingRecoversAllTokensPastSinglePassCollapse()
    {
        // Gate 0 scenario: 40.50s (648,000 samples) emitting 1 token every 2 frames (~253 tokens total),
        // well past the 150-token single-pass limit / 28.36s collapse.
        var backend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            frame % 2 == 0 ? (2, 1) : (BlankIndex, 1));
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var result = recipe.Transcribe(Loud(40.5), null, null, runContext, CancellationToken.None);

        Assert.True(result.WindowCount >= 3);
        Assert.True(result.Tokens.Count > 200, $"Expected >200 tokens across 40.5s, got {result.Tokens.Count}.");
        var lastTime = result.Tokens[^1].Frame * ParakeetTdtRecipe.SecondsPerFrame;
        Assert.True(lastTime > 38.0, $"Expected final token past 38s, got {lastTime:F2}s.");
    }

    [Fact]
    public void TrailingSilenceTrimsFinalChunkAtSpeechEnd()
    {
        var lastChunkFinalSeen = false;
        var backend = new ScriptedRecipeBackend((window, frame, previous, _, _) =>
        {
            if (window == 1 && frame == 172)
            {
                return (2, 1); // " cat" within <1.5s of end so seam-gap repair stays idle
            }

            if (window == 1 && previous == 2 && frame >= 184)
            {
                lastChunkFinalSeen = true;
                return (4, 1); // terminal punctuation only emitted when final chunk runs isLast=true
            }

            return (BlankIndex, 1);
        });
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        // 25s of speech + 10s of trailing silence = 35s total; chunk 1 is last speech-bearing chunk -> backfilled & final.
        var samples = Concat(Loud(25.0), Silence(10.0));
        var result = recipe.Transcribe(samples, null, null, runContext, CancellationToken.None);

        Assert.Equal(2, result.WindowCount);
        // The calls after the two windows are repair decodes for the speech this script leaves wordless.
        Assert.Equal([(240_000, 238_080), (240_000, 237_440)], backend.PreprocessCalls.Take(2));
        Assert.True(lastChunkFinalSeen);
        Assert.Equal("cat.", recipe.TokensToText(result.Tokens));

        // 25s speech + 2s trailing silence = 27s total; final chunk 1 trims its tail at 25s (400,000) and backfills cleanly.
        var tailBackend = new ScriptedRecipeBackend();
        using var tailCtx = tailBackend.CreateRunContext(CancellationToken.None);
        var tailResult = CreateRecipe(tailBackend).Transcribe(
            Concat(Loud(25.0), Silence(2.0)), null, null, tailCtx, CancellationToken.None);
        Assert.Equal(2, tailResult.WindowCount);
        Assert.Equal((240_000, 237_440), tailBackend.PreprocessCalls[1]);
    }

    [Fact]
    public async Task ChunkedCpuTakeRescuesBlankOutputViaFullPrecisionFallbackAndTrimmedRetry()
    {
        var vocab = CreateVocab();
        var options = new ParakeetEngineOptions(
            ModelDirectory: "synthetic",
            RuntimeProviderKind.Cpu,
            ParakeetModelPack.Quantized,
            IntraOpThreads: 4);

        // 1) Chunked quantized pass returns blanks across windows; FP32 fallback recovers tokens.
        var fp32Backend = new ScriptedRecipeBackend(
            (_, frame, _, _, _) => frame == 10 ? (2, 1) : (BlankIndex, 1),
            enableFullPrecisionFallback: true);
        using (var fp32Engine = new ParakeetTranscriptionEngine(options, fp32Backend, vocab))
        {
            var fp32Audio = new CapturedAudio(DictationSessionId.Create(), Loud(20.0), 16_000, Channels: 1);
            var fp32Result = await fp32Engine.TranscribeAsync(fp32Audio);
            Assert.Equal("cat", fp32Result.Text);
            Assert.True(fp32Backend.FullPrecisionFallbackCalls > 0);
        }

        // 2) Without FP32 sidecar, silence-framed >15s take that blanks in chunked mode retries trimmed voiced audio.
        var encodeCall = 0;
        var trimBackend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            encodeCall > 2 && frame == 5 ? (5, 1) : (BlankIndex, 1));
        trimBackend.OnEncode += () => encodeCall++;
        using (var trimEngine = new ParakeetTranscriptionEngine(options, trimBackend, vocab))
        {
            var framed = Concat(Silence(6.0), Loud(10.0), Silence(4.0));
            var trimAudio = new CapturedAudio(DictationSessionId.Create(), framed, 16_000, Channels: 1);
            var trimResult = await trimEngine.TranscribeAsync(trimAudio);
            Assert.Equal("sat", trimResult.Text);
            Assert.NotNull(trimResult.TokenTimings);
            Assert.Single(trimResult.TokenTimings!);
            Assert.True(trimResult.TokenTimings![0].Start > TimeSpan.FromSeconds(5.0));
        }
    }

    [Fact]
    public void TokenLimitScalesAndAppliesToKeptEndToken()
    {
        Assert.Equal(150, ParakeetTdtRecipe.TokenLimit(150));
        Assert.Equal(150, ParakeetTdtRecipe.TokenLimit(187));
        Assert.Equal(150, ParakeetTdtRecipe.TokenLimit(188));
        Assert.Equal(300, ParakeetTdtRecipe.TokenLimit(375));

        const int limit = ParakeetTdtRecipe.MaxTokensPerWindow;
        var frames = (int)(14.0 * ParakeetTdtRecipe.SampleRate / ParakeetTdtRecipe.FrameSamples); // 175 frames
        var overLimitBackend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            frame < limit ? (0, 1) : (frame == frames - 1 ? (2, 4) : (BlankIndex, 1)));
        using var overCtx = overLimitBackend.CreateRunContext(CancellationToken.None);
        var overRecipe = CreateRecipe(overLimitBackend);
        var overResult = overRecipe.Transcribe(Loud(14.0), null, null, overCtx, CancellationToken.None);
        Assert.Equal(limit, overResult.Tokens.Count);
        Assert.DoesNotContain(overResult.Tokens, t => t.Id == 2);

        var underLimitBackend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            frame < limit - 1 ? (0, 1) : (frame == frames - 1 ? (2, 4) : (BlankIndex, 1)));
        using var underCtx = underLimitBackend.CreateRunContext(CancellationToken.None);
        var underRecipe = CreateRecipe(underLimitBackend);
        var underResult = underRecipe.Transcribe(Loud(14.0), null, null, underCtx, CancellationToken.None);
        Assert.Equal(limit, underResult.Tokens.Count);
        Assert.Equal(2, underResult.Tokens[^1].Id);
    }

    [Fact]
    public void LastWindowKeepsBoundaryTokenWhoseDurationLeavesAudioWhileEarlierWindowDropsIt()
    {
        // Single-window 1.0s take: 13 frames, " cat" at frame 12 with duration 4 leaves bounds -> kept on last window.
        var lastWindowBackend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            frame == 12 ? (2, 4) : (BlankIndex, 1));
        using var lastCtx = lastWindowBackend.CreateRunContext(CancellationToken.None);
        var lastRecipe = CreateRecipe(lastWindowBackend);
        var lastResult = lastRecipe.Transcribe(Loud(1.0), null, null, lastCtx, CancellationToken.None);
        Assert.Equal("cat", lastRecipe.TokensToText(lastResult.Tokens));

        // Window 0 of a 40s take has 186 frames; token at frame 185 with duration 4 on window 0 is NOT last -> dropped.
        var earlierBackend = new ScriptedRecipeBackend((window, frame, _, _, _) =>
            window == 0 && frame == 185 ? (2, 4) : (BlankIndex, 1));
        using var earlierCtx = earlierBackend.CreateRunContext(CancellationToken.None);
        var earlierRecipe = CreateRecipe(earlierBackend);
        var earlierResult = earlierRecipe.Transcribe(Loud(40.0), null, null, earlierCtx, CancellationToken.None);
        Assert.Equal(string.Empty, earlierRecipe.TokensToText(earlierResult.Tokens));
    }

    [Fact]
    public void LastWindowFinalizationEmitsOnlyPunctuationWithoutCorruptingStateOnRejectedWords()
    {
        var backend = new ScriptedRecipeBackend((_, frame, previous, _, _) =>
        {
            if (frame == 3) return (2, 1);
            if (frame == 9) return (BlankIndex, 4);
            if (previous == 2 && frame >= 12) return (4, 1); // "."
            return (BlankIndex, 1);
        });
        using var ctx = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);
        Assert.Equal("cat.", recipe.TokensToText(recipe.Transcribe(Loud(1.0), null, null, ctx, CancellationToken.None).Tokens));

        var wordBackend = new ScriptedRecipeBackend((_, frame, previous, _, _) =>
        {
            if (frame == 3) return (2, 1);
            if (frame == 9) return (BlankIndex, 4);
            if (previous == 2 && frame >= 12) return (5, 1); // " sat" — lexical, must be suppressed
            return (BlankIndex, 1);
        });
        using var wordCtx = wordBackend.CreateRunContext(CancellationToken.None);
        var wordRecipe = CreateRecipe(wordBackend);
        Assert.Equal("cat", wordRecipe.TokensToText(wordRecipe.Transcribe(Loud(1.0), null, null, wordCtx, CancellationToken.None).Tokens));

        // Verify consecutive blank limit (5) stops finalization even if maxSymbolsPerStep is 10.
        var stepCount = 0;
        var limitBackend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
        {
            stepCount++;
            return (BlankIndex, 4);
        });
        using var limitCtx = limitBackend.CreateRunContext(CancellationToken.None);
        var limitRecipe = CreateRecipe(limitBackend);
        limitRecipe.Transcribe(Loud(1.0), null, null, limitCtx, CancellationToken.None);
        // 13 frames / 4 = 4 main steps (0, 4, 8, 12) + 5 finalization blanks = 9 steps total.
        Assert.Equal(9, stepCount);
    }

    [Fact]
    public void DurationZeroLoopGuardsPreventInfiniteDecodingAndRespectMaxSymbolsPerStep()
    {
        var sameFrameEmissions = 0;
        var backend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
        {
            if (frame == 1)
            {
                sameFrameEmissions++;
                return sameFrameEmissions switch
                {
                    1 => (2, 0), // duration=0 allowed once at frame 1
                    2 => (3, 0), // second emit at frame 1 with duration=0 forced to 1
                    _ => (BlankIndex, 0),
                };
            }

            return (BlankIndex, 0); // blank with duration=0 forced to 1
        });
        using var ctx = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var result = recipe.Transcribe(Loud(0.5), null, null, ctx, CancellationToken.None);
        Assert.Equal("cats", recipe.TokensToText(result.Tokens));

        // Repeated positive-duration or 0-duration emissions hit maxSymbolsPerStep=2 guard cleanly.
        var capBackend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            frame == 0 ? (2, 0) : (BlankIndex, 1));
        using var capCtx = capBackend.CreateRunContext(CancellationToken.None);
        var capRecipe = CreateRecipe(capBackend, maxSymbolsPerStep: 2);
        var capResult = capRecipe.Transcribe(Loud(0.5), null, null, capCtx, CancellationToken.None);
        Assert.Equal(2, capResult.Tokens.Count);
    }

    [Fact]
    public void MergeHandlesContiguousCaseVariantMidpointMonotonicAndDuplicateCollapse()
    {
        var recipe = CreateRecipe(new ScriptedRecipeBackend());

        // Contiguous overlap match drops right duplicate copy.
        var left = new List<ParakeetTdtRecipe.DecodedToken>
        {
            new(0, 100, 1), new(2, 104, 1), new(5, 108, 1), new(6, 112, 1),
        };
        var right = new List<ParakeetTdtRecipe.DecodedToken>
        {
            new(5, 108, 1), new(6, 112, 1), new(0, 116, 1), new(7, 120, 1),
        };
        Assert.Equal("the cat sat on the mat", recipe.TokensToText(recipe.Merge(left, right)));

        // Case-variant overlap match (" The" vs " the") anchors cleanly.
        var leftVar = new List<ParakeetTdtRecipe.DecodedToken>
        {
            new(2, 100, 1), new(1, 104, 1), new(5, 108, 1),
        };
        var rightVar = new List<ParakeetTdtRecipe.DecodedToken>
        {
            new(0, 104, 1), new(5, 108, 1), new(7, 112, 1),
        };
        Assert.Equal("cat The sat mat", recipe.TokensToText(recipe.Merge(leftVar, rightVar)));

        // Disjoint overlap falls back to midpoint split on splice-safe boundaries.
        var leftDisjoint = new List<ParakeetTdtRecipe.DecodedToken>
        {
            new(2, 100, 1), new(5, 110, 1), new(6, 120, 1),
        };
        var rightDisjoint = new List<ParakeetTdtRecipe.DecodedToken>
        {
            new(0, 105, 1), new(7, 115, 1), new(8, 125, 1),
        };
        Assert.Equal("cat sat mat?", recipe.TokensToText(recipe.Merge(leftDisjoint, rightDisjoint)));

        // Monotonic clamps backwards frames without reordering token IDs.
        var clamped = ParakeetTdtRecipe.EnforceMonotonic(
        [
            new(2, 10, 1), new(3, 8, 1), new(5, 12, 1),
        ]);
        Assert.Equal([2, 3, 5], clamped.Select(t => t.Id));
        Assert.Equal([10, 10, 12], clamped.Select(t => t.Frame));

        // Case-only seam duplicate collapse preserves lowercase and respects sentence boundaries.
        Assert.Equal("the cat", recipe.TokensToText(recipe.CollapseSeamDuplicates([new(0, 10, 1), new(1, 12, 1), new(2, 14, 1)])));
        Assert.Equal("the cat", recipe.TokensToText(recipe.CollapseSeamDuplicates([new(1, 10, 1), new(0, 12, 1), new(2, 14, 1)])));
        Assert.Equal("the. The", recipe.TokensToText(recipe.CollapseSeamDuplicates([new(0, 10, 1), new(4, 11, 1), new(1, 12, 1)])));
    }

    [Fact]
    public void MiddleWindowWithContextAlignsFramesAndDecodesFinalRealFrame()
    {
        // StrideSamples (206,080 = frame 161) + ChunkSamples (238,080 = 186 frames) = 444,160 (27.76s).
        // Window 1 has warmup=0, context=1,280 (contextStart = frame 160), 187 frames [0..186], and isLast=true.
        var exactTwoWindow = new float[ParakeetTdtRecipe.StrideSamples + ParakeetTdtRecipe.ChunkSamples];
        for (var i = 0; i < exactTwoWindow.Length; i++)
        {
            exactTwoWindow[i] = i % 2 == 0 ? 0.1f : -0.1f;
        }

        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) =>
        {
            if (window == 1 && frame == 1) return (2, 1);   // " cat" at first real frame -> global 161
            if (window == 1 && frame == 186) return (5, 4); // " sat" at final real frame -> global 346
            return (BlankIndex, 1);
        });
        using var ctx = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var result = recipe.Transcribe(exactTwoWindow, null, null, ctx, CancellationToken.None);
        Assert.Equal(2, result.WindowCount);
        Assert.Equal("cat sat", recipe.TokensToText(result.Tokens));
        Assert.Equal([161, 346], result.Tokens.Select(t => t.Frame));
    }

    [Fact]
    public void MultiWindowSeamDuplicateCollapsePreservesNonSeamRepeatsAndCollapsesSeamDuplicates()
    {
        var recipe = CreateRecipe(new ScriptedRecipeBackend());

        // With seam bounds [(155, 192)], non-seam repeat ("The" @ 10 + "the" @ 14) stays, seam duplicate collapses.
        var bounded = recipe.CollapseSeamDuplicates(
            [new(1, 10, 1), new(0, 14, 1), new(1, 170, 1), new(0, 174, 1), new(2, 195, 1)],
            [(155, 192)]);
        Assert.Equal("The the the cat", recipe.TokensToText(bounded));

        // End-to-end multi-window Transcribe on Loud(20.0): seam is [155, 192], non-seam frames 10+14 keep "The the".
        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) =>
        {
            if (window == 0 && frame == 10) return (1, 1);   // " The" @ 10
            if (window == 0 && frame == 14) return (0, 1);   // " the" @ 14
            if (window == 1 && frame == 131) return (7, 1);  // " mat" @ global 64 + 131 = 195
            return (BlankIndex, 1);
        });
        using var ctx = backend.CreateRunContext(CancellationToken.None);
        var multiWindow = CreateRecipe(backend).Transcribe(Loud(20.0), null, null, ctx, CancellationToken.None);
        Assert.Equal(2, multiWindow.WindowCount);
        Assert.Equal("The the mat", recipe.TokensToText(multiWindow.Tokens));
    }

    [Fact]
    public void SeamGapRepairSplicesSpeechGapsPreservesLanguageMasksAndSkipsSilence()
    {
        var vocab = CreateVocab();
        var repairBackend = new ScriptedRecipeBackend((_, frame, _, allowed, blocked) =>
        {
            if (frame == 17)
            {
                // Joint proposes " the" (0) at top1, " le" (9) as French-allowed non-blocked fallback,
                // and " привет" (11) even higher when unpinned — forcing both masks to be respected.
                float[] logits = new float[TestTokens.Length];
                logits[0] = 10f;  // " the" (blocked in fr)
                logits[9] = 6f;   // " le" (allowed Latin non-blocked)
                logits[11] = 20f; // " привет" (Cyrillic)
                return (ParakeetVocabulary.SelectToken(logits, BlankIndex, allowed, blocked), 1);
            }

            return (BlankIndex, 1);
        });
        using var runContext = repairBackend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(repairBackend, vocab);

        var gapTokens = new List<ParakeetTdtRecipe.DecodedToken> { new(2, 0, 1), new(7, 35, 1) };
        var frenchRepaired = recipe.RepairSeamGaps(
            Loud(3.0),
            gapTokens,
            vocab.MaskFor(ParakeetScript.Latin),
            vocab.FrenchBlocklistMaskFor("fr"),
            runContext,
            CancellationToken.None);

        Assert.Equal("cat le mat", recipe.TokensToText(frenchRepaired));
        Assert.All(repairBackend.PreprocessCalls, call => Assert.Equal(ParakeetTdtRecipe.WindowSamples, call.BufferLength));

        // Non-French Latin still keeps " the" when repaired.
        var germanBackend = new ScriptedRecipeBackend((_, frame, _, allowed, blocked) =>
        {
            if (frame == 17)
            {
                float[] logits = new float[TestTokens.Length];
                logits[0] = 10f;
                logits[9] = 6f;
                logits[11] = 20f;
                return (ParakeetVocabulary.SelectToken(logits, BlankIndex, allowed, blocked), 1);
            }

            return (BlankIndex, 1);
        });
        using var deCtx = germanBackend.CreateRunContext(CancellationToken.None);
        var germanRepaired = CreateRecipe(germanBackend, vocab).RepairSeamGaps(
            Loud(3.0),
            gapTokens,
            vocab.MaskFor(ParakeetScript.Latin),
            vocab.FrenchBlocklistMaskFor("de"),
            deCtx,
            CancellationToken.None);
        Assert.Equal("cat the mat", CreateRecipe(germanBackend, vocab).TokensToText(germanRepaired));

        // Silent gap receives zero repair encodes.
        var silentBackend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            frame == 17 ? (5, 1) : (BlankIndex, 1));
        using var silentCtx = silentBackend.CreateRunContext(CancellationToken.None);
        var untouched = CreateRecipe(silentBackend, vocab).RepairSeamGaps(
            Silence(3.0),
            gapTokens,
            null,
            null,
            silentCtx,
            CancellationToken.None);
        Assert.Equal("cat mat", CreateRecipe(silentBackend, vocab).TokensToText(untouched));
        Assert.Empty(silentBackend.PreprocessCalls);
    }

    // #545: the model can return nothing for a whole slice of clear speech, and which slice is
    // empty depends on its exact cut. A repair that only ever cuts at one length can fail twice.
    [Fact]
    public void SeamGapRepairRecoversSpeechWhenEveryFullLengthSliceComesBackEmpty()
    {
        ScriptedRecipeBackend? backend = null;
        var heard = false;
        backend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            !heard && frame == 20 && backend!.PreprocessCalls[^1].ValidLength < ParakeetTdtRecipe.RepairWindowSamples && (heard = true)
                ? (5, 1) // " sat", heard only by a shorter slice
                : (BlankIndex, 1));
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var repaired = recipe.RepairSeamGaps(
            Loud(15.0),
            [new(2, 5, 1), new(7, 170, 1)],
            null,
            null,
            runContext,
            CancellationToken.None);

        Assert.Equal("cat sat mat", recipe.TokensToText(repaired));
    }

    // #545: the same blank slice at the start of a recording has no word before it, so it is no
    // "gap between two words" and is never looked at.
    [Fact]
    public void SeamGapRepairRecoversSpeechBeforeTheFirstWord()
    {
        ScriptedRecipeBackend? backend = null;
        var heard = false;
        backend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            !heard && frame == 20 && backend!.PreprocessCalls[^1].ValidLength < ParakeetTdtRecipe.RepairWindowSamples && (heard = true)
                ? (5, 1) // " sat", heard only by a shorter slice
                : (BlankIndex, 1));
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var repaired = recipe.RepairSeamGaps(
            Loud(15.0),
            [new(2, 150, 1), new(7, 151, 1)],
            null,
            null,
            runContext,
            CancellationToken.None);

        Assert.Equal("sat cat mat", recipe.TokensToText(repaired));
    }

    // #545: and after the last word, where there is no word on the right.
    [Fact]
    public void SeamGapRepairRecoversSpeechAfterTheLastWord()
    {
        ScriptedRecipeBackend? backend = null;
        var heard = false;
        backend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            !heard && frame == 20 && backend!.PreprocessCalls[^1].ValidLength < ParakeetTdtRecipe.RepairWindowSamples && (heard = true)
                ? (5, 1)
                : (BlankIndex, 1));
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var repaired = recipe.RepairSeamGaps(
            Loud(15.0),
            [new(2, 2, 1), new(7, 20, 1)],
            null,
            null,
            runContext,
            CancellationToken.None);

        Assert.Equal("cat mat sat", recipe.TokensToText(repaired));
    }

    [Fact]
    public void SeamGapRepairRecoversARecordingThatCameBackWithNoWordsAtAll()
    {
        ScriptedRecipeBackend? backend = null;
        var heard = false;
        backend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            !heard && frame == 20 && backend!.PreprocessCalls[^1].ValidLength < ParakeetTdtRecipe.RepairWindowSamples && (heard = true)
                ? (5, 1)
                : (BlankIndex, 1));
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var repaired = recipe.RepairSeamGaps(Loud(15.0), [], null, null, runContext, CancellationToken.None);

        Assert.Equal("sat", recipe.TokensToText(repaired));
    }

    [Fact]
    public void SeamGapRepairStopsAtItsRunLimitWhenNothingAnswers()
    {
        var backend = new ScriptedRecipeBackend();
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        // A word every 20 frames leaves a gap between each pair: far more gaps than the limit allows.
        var tokens = Enumerable.Range(0, 100)
            .Select(i => new ParakeetTdtRecipe.DecodedToken(2, i * 20, 1))
            .ToList();

        var repaired = CreateRecipe(backend).RepairSeamGaps(
            Loud(160.0),
            tokens,
            null,
            null,
            runContext,
            CancellationToken.None);

        Assert.Equal(tokens, repaired);
        Assert.Equal(ParakeetTdtRecipe.MaxRepairRuns, backend.PreprocessCalls.Count);
    }

    [Fact]
    public void ALongTakeWhoseEveryWindowIsEmptyIsStillRetried()
    {
        var encodes = 0;
        var heard = false;
        var backend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            !heard && encodes > 2 && frame == 20 && (heard = true) ? (5, 1) : (BlankIndex, 1));
        backend.OnEncode += () => encodes++;
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        // 20 s is two windows; both answer nothing, and only the third decode hears the word.
        var result = recipe.Transcribe(Loud(20.0), null, null, runContext, CancellationToken.None);

        Assert.Equal("sat", recipe.TokensToText(result.Tokens));
        Assert.Equal(1, result.RepairCount);
    }

    [Fact]
    public void SeamGapRepairFillsAGapWhoseWordIsFinishedByThePieceAfterIt()
    {
        // The main decode kept only the last piece, "s", of a word; the slice hears all of it.
        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) =>
            window > 0 ? (BlankIndex, 1) : frame == 17 ? (5, 1) : frame == 34 ? (3, 1) : (BlankIndex, 1));
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var repaired = recipe.RepairSeamGaps(
            Loud(3.0), [new(2, 0, 1), new(3, 35, 1)], null, null, runContext, CancellationToken.None);

        Assert.Equal("cat sats", recipe.TokensToText(repaired));
    }

    // Each case at a retry's two edges. Words before the gap sit at frames 0 and 1, words after it at 35
    // and 36; `heard` is what the slice answers, as pairs of token and frame.
    [Theory]
    // The edge after the word before the gap.
    [InlineData(new[] { 2 }, new[] { 7 }, new[] { 2, 0, 3, 3, 5, 17 }, "cat sat mat")] // starts before the gap, ends in it
    [InlineData(new[] { 2 }, new[] { 7 }, new[] { 2, 2, 5, 17 }, "cat sat mat")] // the same word again
    [InlineData(new[] { 2 }, new[] { 7 }, new[] { 2, 2, 3, 3, 5, 17 }, "cat sat mat")] // the same word with one more piece
    [InlineData(new[] { 2, 3 }, new[] { 7 }, new[] { 2, 4, 3, 5, 5, 17 }, "cats sat mat")] // a word of two pieces again
    [InlineData(new[] { 0 }, new[] { 7 }, new[] { 1, 3, 5, 17 }, "the sat mat")] // only the capital differs
    [InlineData(new[] { 2, 4 }, new[] { 7 }, new[] { 4, 4, 5, 17 }, "cat. sat mat")] // its full stop again
    [InlineData(new[] { 2 }, new[] { 7 }, new[] { 2, 12, 5, 17 }, "cat cat sat mat")] // really said twice
    // The edge before what follows the gap.
    [InlineData(new[] { 2 }, new[] { 7 }, new[] { 5, 17, 7, 31 }, "cat sat mat")] // the next word already
    [InlineData(new[] { 7 }, new[] { 2, 3 }, new[] { 5, 17, 2, 31 }, "mat sat cats")] // the next word, one piece short
    [InlineData(new[] { 2 }, new[] { 7 }, new[] { 5, 17, 7, 30, 4, 31 }, "cat sat mat")] // the next word with a full stop
    [InlineData(new[] { 2 }, new[] { 4, 7 }, new[] { 5, 17, 4, 31 }, "cat sat. mat")] // the full stop that follows
    [InlineData(new[] { 2 }, new[] { 4 }, new[] { 5, 17, 4, 33 }, "cat sat.")] // the closing full stop
    [InlineData(new[] { 2 }, new[] { 3 }, new[] { 5, 17, 3, 33 }, "cat sats")] // the last piece of a split word
    [InlineData(new[] { 2 }, new[] { 7 }, new[] { 7, 17 }, "cat mat mat")] // really said twice
    // A word really said twice in quick succession, its first copy heard with one more piece.
    [InlineData(new[] { 2 }, new[] { 7 }, new[] { 2, 2, 3, 3, 2, 6, 5, 17 }, "cat cat sat mat")]
    [InlineData(new[] { 7 }, new[] { 2, 3 }, new[] { 5, 17, 2, 29, 2, 31, 3, 32 }, "mat sat cat cats")]
    // The start and the end of the recording.
    [InlineData(new int[0], new[] { 7 }, new[] { 5, 10, 7, 31 }, "sat mat")]
    [InlineData(new[] { 2 }, new int[0], new[] { 2, 3, 5, 17 }, "cat sat")]
    public void SeamGapRepairWritesEachWordAtARetrysEdgeOnce(int[] before, int[] after, int[] heard, string expected)
    {
        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) =>
        {
            for (var k = 0; window == 0 && k < heard.Length; k += 2)
            {
                if (heard[k + 1] == frame)
                {
                    return (heard[k], 1);
                }
            }

            return (BlankIndex, 1);
        });
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);
        ParakeetTdtRecipe.DecodedToken[] tokens =
        [
            .. before.Select((id, k) => new ParakeetTdtRecipe.DecodedToken(id, k, 1)),
            .. after.Select((id, k) => new ParakeetTdtRecipe.DecodedToken(id, 35 + k, 1)),
        ];

        var repaired = recipe.RepairSeamGaps(Loud(3.0), tokens, null, null, runContext, CancellationToken.None);

        Assert.Equal(expected, recipe.TokensToText(repaired));
    }

    [Fact]
    public void SeamGapRepairsBesideEachOtherTakeOnlyTheirOwnWords()
    {
        // Both slices hear both gaps: " sat" at frame 17 and " the" at frame 52.
        var backend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
            frame == 17 ? (5, 1) : frame == 52 ? (0, 1) : (BlankIndex, 1));
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var repaired = recipe.RepairSeamGaps(
            Loud(6.0), [new(2, 0, 1), new(6, 35, 1), new(7, 70, 1)], null, null, runContext, CancellationToken.None);

        Assert.Equal("cat sat on the mat", recipe.TokensToText(repaired));
        Assert.Equal(repaired.Select(token => token.Frame).Order(), repaired.Select(token => token.Frame));
    }

    [Fact]
    public void SeamGapRepairDoesNotTakeAWordFromTheFirstFrameOfTheGap()
    {
        // " cat" covers frame 0, so the gap starts at frame 1: a " the" there is that word's end heard again.
        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) =>
            window > 0 ? (BlankIndex, 1) : frame == 1 ? (1, 1) : frame == 17 ? (5, 1) : (BlankIndex, 1));
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var repaired = recipe.RepairSeamGaps(
            Loud(3.0), [new(2, 0, 1), new(7, 35, 1)], null, null, runContext, CancellationToken.None);

        Assert.Equal("cat sat mat", recipe.TokensToText(repaired));
    }

    [Fact]
    public void SeamGapRepairLeavesOutAWordTheGapEndCutsThrough()
    {
        // The first slice hears " sat" inside the gap, then its continuation "s" at the gap's last frame.
        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) =>
            window > 0 ? (BlankIndex, 1) : frame == 17 ? (5, 1) : frame == 34 ? (3, 1) : (BlankIndex, 1));
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var repaired = recipe.RepairSeamGaps(
            Loud(3.0), [new(2, 0, 1), new(7, 35, 1)], null, null, runContext, CancellationToken.None);

        Assert.Equal("cat mat", recipe.TokensToText(repaired));
    }

    [Fact]
    public void SeamGapRepairLeavesOutASecondCopyOfTheWordsBesideTheGap()
    {
        // The slice hears "cats" again just after the first "cats", and again just before the second.
        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) => (window, frame) switch
        {
            (0, 3) or (0, 30) => (2, 1),
            (0, 4) or (0, 31) => (3, 1),
            (0, 10) => (5, 1),
            _ => (BlankIndex, 1),
        });
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var repaired = recipe.RepairSeamGaps(
            Loud(3.0), [new(2, 0, 1), new(3, 1, 1), new(2, 35, 1), new(3, 36, 1)], null, null, runContext, CancellationToken.None);

        Assert.Equal("cats sat cats", recipe.TokensToText(repaired));
    }

    // A retry can be the only hearing that caught the unknown piece after a word, Greek's final sigma. The
    // words kept from the main decode sit at frames 0 and 35; `heard` is what the slice answers, as pairs of
    // token and frame.
    [Theory]
    [InlineData(1, 5, new[] { 1, 2, 0, 3, 2, 17, 3, 18 }, "της και the")] // its copy of the word before the gap
    [InlineData(1, 5, new[] { 1, 0, 0, 1, 2, 17, 3, 18 }, "της και the")] // the same copy, outside the gap
    [InlineData(5, 1, new[] { 2, 17, 3, 18, 1, 30, 0, 31 }, "the και της")] // its copy of the word after the gap
    [InlineData(5, 1, new[] { 2, 17, 3, 18, 1, 34, 0, 35 }, "the και της")] // the same copy, outside the gap
    [InlineData(5, 5, new[] { 1, 17, 0, 18 }, "the της the")] // a word the retry adds
    public void SeamGapRepairKeepsTheFinalSigmaARetryHeard(int before, int after, int[] heard, string expected)
    {
        var vocab = CreateGreekVocab();
        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) =>
        {
            for (var k = 0; window == 0 && k < heard.Length; k += 2)
            {
                if (heard[k + 1] == frame)
                {
                    return (heard[k], 1);
                }
            }

            return (GreekBlank, 1);
        });
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend, vocab);

        var repaired = recipe.RepairSeamGaps(
            Loud(3.0), [new(before, 0, 1), new(after, 35, 1)], null, null, runContext, CancellationToken.None);

        Assert.Equal(expected, recipe.TokensToText(repaired));
    }

    [Fact]
    public void SeamGapRepairPassesOverAnAnswerTheModelWasUnsureOf()
    {
        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) => (window, frame) switch
        {
            (0, 17) => (6, 1),
            (1, 2) => (5, 1),
            _ => (BlankIndex, 1),
        })
        {
            ConfidenceForWindow = window => window == 0 ? 0.6f : 0.9f,
        };
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var repaired = recipe.RepairSeamGaps(
            Loud(3.0), [new(2, 0, 1), new(7, 35, 1)], null, null, runContext, CancellationToken.None);

        Assert.Equal("cat sat mat", recipe.TokensToText(repaired));
    }

    [Fact]
    public void ALongTakeThatTrimsToOneWindowIsStillRepaired()
    {
        var encodes = 0;
        var heard = false;
        var backend = new ScriptedRecipeBackend((_, frame, _, _, _) =>
        {
            if (encodes == 1 && frame == 10)
            {
                return (2, 1);
            }

            return !heard && encodes > 1 && frame == 40 && (heard = true) ? (5, 1) : (BlankIndex, 1);
        });
        backend.OnEncode += () => encodes++;
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        // 16 s take, 10 s of speech: one window, and everything after " cat" came back empty.
        var result = recipe.Transcribe(
            Concat(Loud(10.0), Silence(6.0)), null, null, runContext, CancellationToken.None);

        Assert.Equal(1, result.WindowCount);
        Assert.Equal("cat sat", recipe.TokensToText(result.Tokens));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepairSlicesReachTheEndOfAGapLongerThanOneSlice(bool hasWordBefore)
    {
        const int Window = ParakeetTdtRecipe.RepairWindowSamples;
        var gapStart = hasWordBefore ? 100 * ParakeetTdtRecipe.FrameSamples : 0;
        var gapEnd = gapStart + (3 * Window);

        var slices = ParakeetTdtRecipe.RepairSlices(gapStart, gapEnd, gapEnd + Window, hasWordBefore).ToList();

        var covered = gapStart;
        foreach (var (start, length) in slices.OrderBy(slice => slice.Start))
        {
            Assert.InRange(length, 1, Window);
            if (start <= covered)
            {
                covered = Math.Max(covered, start + length);
            }
        }

        Assert.True(covered >= gapEnd, $"slices stop at sample {covered}, gap ends at {gapEnd}");
    }

    [Fact]
    public void SeamGapRepairReachesSpeechThatFollowsALongQuietStart()
    {
        // Only the third cut reads past 18 seconds of quiet.
        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) =>
            window == 2 && frame == 50 ? (5, 1) : (BlankIndex, 1));
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = CreateRecipe(backend);

        var repaired = recipe.RepairSeamGaps(
            Concat(Silence(18.0), Loud(10.0)), [new(2, 320, 1)], null, null, runContext, CancellationToken.None);

        Assert.Equal("sat cat", recipe.TokensToText(repaired));
    }

    [Fact]
    public void RepairSlicesDifferInWhereTheyStartAndStayInsideTheAudio()
    {
        const int frame = ParakeetTdtRecipe.FrameSamples;
        const int full = ParakeetTdtRecipe.RepairWindowSamples;

        // A gap from frame 500 to 600 in a long recording: both full slices, then around and inside the gap.
        Assert.Equal(
            new[] { (500, full / frame), (456, full / frame), (490, 120), (520, 90) },
            ParakeetTdtRecipe.RepairSlices(500 * frame, 600 * frame, 2_000 * frame, hasWordBefore: true)
                .Select(slice => (slice.Start / frame, slice.Length / frame)));

        // The start of a recording begins with the slice that ends at the first surviving word.
        Assert.Equal(
            new[] { (0, 160), (20, 140) },
            ParakeetTdtRecipe.RepairSlices(0, 150 * frame, 2_000 * frame, hasWordBefore: false)
                .Select(slice => (slice.Start / frame, slice.Length / frame)));

        // The end of a recording never reads past it.
        Assert.All(
            ParakeetTdtRecipe.RepairSlices(900 * frame, 1_000 * frame, 1_000 * frame, hasWordBefore: true),
            slice => Assert.True(slice.Start + slice.Length <= 1_000 * frame));
    }

    [Fact]
    public async Task ParakeetTranscriptionEngineRunsChunkedRecipeWithMonotonicTimingsAndFrenchBlocklist()
    {
        var vocab = CreateVocab();
        var backend = new ScriptedRecipeBackend((window, frame, _, allowed, blocked) =>
        {
            // Window 0: frame 10 -> global 10.
            // Window 1 (backfilled for 20s take, contextStart=81,920 / frame 64): frame 130 -> global 194 (past 161 warmup & overlap).
            if ((window == 0 && frame == 10) || (window == 1 && frame == 130))
            {
                float[] logits = new float[TestTokens.Length];
                logits[0] = 12f; // " the"
                logits[9] = 8f;  // " le"
                logits[11] = 25f; // " привет"
                return (ParakeetVocabulary.SelectToken(logits, BlankIndex, allowed, blocked), 2);
            }

            return (BlankIndex, 1);
        });
        var options = new ParakeetEngineOptions(
            ModelDirectory: "synthetic",
            RuntimeProviderKind.Cpu,
            ParakeetModelPack.Quantized,
            IntraOpThreads: 4);
        using var engine = new ParakeetTranscriptionEngine(options, backend, vocab);

        // Keep speech at the start and end with silence between so seam-gap repair skips the silent middle pause.
        var samples = Concat(Loud(2.0), Silence(12.5), Loud(5.5));
        var audio = new CapturedAudio(DictationSessionId.Create(), samples, 16_000, Channels: 1);

        var french = await engine.TranscribeAsync(audio, "fr");
        Assert.Equal("le le", french.Text);
        Assert.Equal("fr", french.RecognitionLanguage);
        Assert.Null(french.DetectedLanguage);
        Assert.NotNull(french.TokenTimings);
        Assert.Equal(2, french.TokenTimings!.Count);
        Assert.Equal(TimeSpan.FromSeconds(10 * 0.08), french.TokenTimings[0].Start);
        Assert.Equal(TimeSpan.FromSeconds(12 * 0.08), french.TokenTimings[0].End);
        Assert.Equal(TimeSpan.FromSeconds(194 * 0.08), french.TokenTimings[1].Start);
        Assert.Equal(TimeSpan.FromSeconds(196 * 0.08), french.TokenTimings[1].End);

        var russian = await engine.TranscribeAsync(audio, "ru");
        Assert.Equal("привет привет", russian.Text);
        Assert.Equal("ru", russian.RecognitionLanguage);
    }

    private sealed class ScriptedRecipeBackend : ParakeetTranscriptionEngine.IParakeetBackend
    {
        private readonly Func<int, int, int, bool[]?, bool[]?, (int Token, int Step)> _script;
        private readonly bool _enableFullPrecisionFallback;
        private int _window = -1;
        private bool _stepped;

        public ScriptedRecipeBackend(
            Func<int, int, int, bool[]?, bool[]?, (int Token, int Step)>? script = null,
            bool enableFullPrecisionFallback = false)
        {
            _script = script ?? ((_, _, _, _, _) => (BlankIndex, 1));
            _enableFullPrecisionFallback = enableFullPrecisionFallback;
        }

        public event Action? OnEncode;

        /// <summary>How sure the fake is of the tokens it emits in each decode.</summary>
        public Func<int, float> ConfidenceForWindow { get; set; } = _ => 1f;

        public int FullPrecisionFallbackCalls { get; private set; }

        public int EncoderDimension => 4;

        public int StateLeadingDimension => 2;

        public int StateDimension => 4;

        public List<(int BufferLength, int ValidLength)> PreprocessCalls { get; } = [];

        public List<(float[] State1, float[] State2)> FirstStepStates { get; } = [];

        public ParakeetTranscriptionEngine.IParakeetRunContext CreateRunContext(CancellationToken cancellationToken)
        {
            _window = -1;
            return new FakeRunContext();
        }

        public (float[] Features, long FeatureLength) Preprocess(
            float[] samples,
            ParakeetTranscriptionEngine.IParakeetRunContext runContext,
            CancellationToken cancellationToken) =>
            Preprocess(samples, samples.Length, runContext, cancellationToken);

        public (float[] Features, long FeatureLength) Preprocess(
            float[] samples,
            int validSampleCount,
            ParakeetTranscriptionEngine.IParakeetRunContext runContext,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PreprocessCalls.Add((samples.Length, validSampleCount));
            var frameCount = ParakeetTdtRecipe.CeilDiv(validSampleCount, ParakeetTdtRecipe.FrameSamples);
            return (new float[128 * frameCount * 8], frameCount * 8L);
        }

        public (float[] EncodedChannelFirst, int EncodedLength) Encode(
            float[] features,
            long featureLength,
            ParakeetTranscriptionEngine.IParakeetRunContext runContext,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _window++;
            _stepped = false;
            OnEncode?.Invoke();
            var frames = ParakeetTdtRecipe.CeilDiv((int)featureLength, 8);
            var encoded = new float[EncoderDimension * frames];
            for (var frame = 0; frame < frames; frame++)
            {
                encoded[frame] = _enableFullPrecisionFallback ? -1f : frame; // channel 0 carries local frame index
            }

            return (encoded, frames);
        }

        public bool TryEncodeWithFullPrecisionFallback(
            float[] features,
            long featureLength,
            ParakeetTranscriptionEngine.IParakeetRunContext runContext,
            CancellationToken cancellationToken,
            out float[] encodedChannelFirst,
            out int encodedLength)
        {
            if (!_enableFullPrecisionFallback)
            {
                encodedChannelFirst = [];
                encodedLength = 0;
                return false;
            }

            FullPrecisionFallbackCalls++;
            var frames = ParakeetTdtRecipe.CeilDiv((int)featureLength, 8);
            encodedChannelFirst = new float[EncoderDimension * frames];
            for (var frame = 0; frame < frames; frame++)
            {
                encodedChannelFirst[frame] = frame;
            }

            encodedLength = frames;
            return true;
        }

        public ParakeetTranscriptionEngine.ParakeetDecoderStepResult DecodeStep(
            float[] encoderFrame,
            int[] target,
            int[] targetLength,
            float[] state1,
            float[] state2,
            int vocabularySize,
            int blankIndex,
            ParakeetTranscriptionEngine.IParakeetRunContext runContext,
            CancellationToken cancellationToken) =>
            DecodeStep(encoderFrame, target, targetLength, state1, state2, vocabularySize, blankIndex, null, null, runContext, cancellationToken);

        public ParakeetTranscriptionEngine.ParakeetDecoderStepResult DecodeStep(
            float[] encoderFrame,
            int[] target,
            int[] targetLength,
            float[] state1,
            float[] state2,
            int vocabularySize,
            int blankIndex,
            bool[]? allowedTokenMask,
            bool[]? blockedTokenMask,
            ParakeetTranscriptionEngine.IParakeetRunContext runContext,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_stepped)
            {
                FirstStepStates.Add(([.. state1], [.. state2]));
                _stepped = true;
            }

            var frame = (int)Math.Round(encoderFrame[0]);
            var (token, step) = _script(_window, frame, target[0], allowedTokenMask, blockedTokenMask);
            if (token != blankIndex)
            {
                state1[0] = frame + 1;
                state2[0] = token + 1;
            }

            return new ParakeetTranscriptionEngine.ParakeetDecoderStepResult(token, step, ConfidenceForWindow(_window));
        }

        public void Dispose()
        {
        }

        private sealed class FakeRunContext : ParakeetTranscriptionEngine.IParakeetRunContext
        {
            public void Dispose()
            {
            }
        }
    }
}
