using EnviousWispr.ASR;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Greek's final sigma, which Parakeet writes as its unknown piece. Ref: #550.</summary>
public sealed partial class ParakeetTdtRecipeTests
{
    private static readonly string[] GreekTokens =
    [
        "<unk>",   // 0, where the model file has it
        " τη",     // 1
        " κα",     // 2
        "ι",       // 3
        ".",       // 4
        " the",    // 5
        " и",      // 6
        "2",       // 7
        " ",       // 8
        " α\u0301", // 9, a letter followed by a separate accent mark
        "<blk>",   // 10
    ];

    private const int Unknown = 0;
    private const int GreekBlank = 10;

    // What the shipped Ultra export adds to the unknown piece's score.
    private const float ShippedBlock = -10_000f;

    private static ParakeetVocabulary CreateGreekVocab() =>
        ParakeetVocabulary.FromTokens(GreekTokens, GreekBlank);

    // The model wants `top`; `unknown` is the real score of its unknown piece, under whatever the file adds.
    private static float[] Scores(int top, float unknown, float block)
    {
        var logits = new float[GreekTokens.Length];
        Array.Fill(logits, -40f);
        logits[top] = -23f;
        logits[Unknown] = block + unknown;
        return logits;
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(9, true)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    [InlineData(7, false)]
    [InlineData(8, false)]
    [InlineData(GreekBlank, false)]
    [InlineData(Unknown, false)]
    public void TheBlockIsLiftedOnlyStraightAfterAGreekLetter(int previous, bool lifted)
    {
        var scores = Scores(GreekBlank, unknown: -15f, ShippedBlock);

        Assert.Equal(lifted ? Unknown : GreekBlank, CreateGreekVocab().SelectAfter(scores, previous, null, null));
    }

    [Fact]
    public void AStrongerPieceStillBeatsTheUnblockedUnknownPiece()
    {
        var vocab = CreateGreekVocab();

        Assert.Equal(GreekBlank, vocab.SelectAfter(Scores(GreekBlank, unknown: -30f, ShippedBlock), 1, null, null));
        Assert.Equal(3, vocab.SelectAfter(Scores(3, unknown: -30f, ShippedBlock), 1, null, null));
    }

    [Theory]
    [InlineData(-20_000f)]
    [InlineData(-1_000_000_000f)]
    [InlineData(float.NegativeInfinity)]
    [InlineData(-6_000f)]
    [InlineData(-1_000f)]
    [InlineData(-9_000f)]
    [InlineData(-11_000f)]
    public void AFileWithAnotherBlockValueIsChosenFromAsBefore(float otherBlock)
    {
        var vocab = CreateGreekVocab();

        // The unknown piece stays unpicked: today's choice, never a run of unknown pieces.
        Assert.Equal(GreekBlank, vocab.SelectAfter(Scores(GreekBlank, unknown: -15f, otherBlock), 1, null, null));
    }

    [Fact]
    public void AFileWithNoBlockIsChosenFromAsBefore()
    {
        var vocab = CreateGreekVocab();

        Assert.Equal(GreekBlank, vocab.SelectAfter(Scores(GreekBlank, unknown: -30f, block: 0f), 1, null, null));
        Assert.Equal(Unknown, vocab.SelectAfter(Scores(GreekBlank, unknown: -15f, block: 0f), 5, null, null));
    }

    [Theory]
    [InlineData(ParakeetScript.Latin)]
    [InlineData(ParakeetScript.Cyrillic)]
    [InlineData(ParakeetScript.Greek)]
    public void TheLanguageLockNeverSwapsTheUnknownPieceForAMarkOrADigit(ParakeetScript script)
    {
        var vocab = CreateGreekVocab();
        var mask = vocab.MaskFor(script);

        // Chosen by the model itself, with a full stop and a digit the lock allows as the runners up.
        var own = Scores(4, unknown: -15f, block: 0f);
        own[7] = -24f;
        Assert.Equal(Unknown, vocab.SelectAfter(own, 5, mask, null));

        // Chosen once the block is off, straight after a Greek letter.
        var unblocked = Scores(4, unknown: -15f, ShippedBlock);
        unblocked[7] = -24f;
        Assert.Equal(Unknown, vocab.SelectAfter(unblocked, 1, mask, null));
    }

    [Fact]
    public void APieceTheLockRulesOutDoesNotHideTheSigma()
    {
        var vocab = CreateGreekVocab();
        // The model's own favourite is a Latin piece; under a Greek lock a Greek one would be written instead.
        var scores = Scores(5, unknown: -30f, ShippedBlock);
        scores[5] = -10f;
        scores[3] = -35f;

        Assert.Equal(Unknown, vocab.SelectAfter(scores, 1, vocab.MaskFor(ParakeetScript.Greek), null));
        Assert.Equal(5, vocab.SelectAfter(scores, 1, null, null));
    }

    // Frame -> the piece the model wants there, or Unknown for "my unknown piece beats everything".
    private static ScriptedRecipeBackend GreekModel(
        ParakeetVocabulary vocab, float block, Dictionary<int, int> script) =>
        new((_, frame, previous, allowed, blocked) =>
        {
            if (!script.TryGetValue(frame, out var wanted))
            {
                return (GreekBlank, 1);
            }

            var scores = wanted == Unknown
                ? Scores(GreekBlank, unknown: -15f, block)
                : Scores(wanted, unknown: -80f, block);
            return (vocab.SelectAfter(scores, previous, allowed, blocked), 1);
        });

    private static ParakeetTranscriptionEngine GreekEngine(ScriptedRecipeBackend backend, ParakeetVocabulary vocab) =>
        new(
            new ParakeetEngineOptions("synthetic", RuntimeProviderKind.Cpu, ParakeetModelPack.Quantized, IntraOpThreads: 4),
            backend,
            vocab);

    private static CapturedAudio Take(float[] samples) =>
        new(DictationSessionId.Create(), samples, 16_000, Channels: 1);

    [Theory]
    [InlineData(ShippedBlock, "el")]
    [InlineData(ShippedBlock, "auto")]
    [InlineData(0f, "el")]
    [InlineData(0f, "auto")]
    public async Task TheSigmaIsWrittenWhereTheWordEndsAndNowhereElse(float block, string language)
    {
        var vocab = CreateGreekVocab();
        // τη ς | κα (ς, but the word goes on) ι ς ς . | (start of a word after a mark) ς
        var backend = GreekModel(vocab, block, new Dictionary<int, int>
        {
            [2] = 1,
            [3] = Unknown,
            [5] = 2,
            [6] = Unknown,
            [8] = 3,
            [9] = Unknown,
            [10] = Unknown,
            [12] = 4,
            [13] = Unknown,
        });
        using var engine = GreekEngine(backend, vocab);

        var transcript = await engine.TranscribeAsync(Take(Loud(3.0)), language);

        Assert.Equal("της καις.", transcript.Text);
        Assert.Equal([" της", " κα", "ις", "."], transcript.TokenTimings!.Select(t => t.Text));
        Assert.Equal(TimeSpan.FromSeconds(2 * 0.08), transcript.TokenTimings![0].Start);
        Assert.Equal(TimeSpan.FromSeconds(4 * 0.08), transcript.TokenTimings[0].End);
        Assert.Equal(TimeSpan.FromSeconds(6 * 0.08), transcript.TokenTimings[1].End - TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromSeconds(10 * 0.08), transcript.TokenTimings[2].End);
    }

    [Fact]
    public async Task AnUnknownPieceThatIsNotAfterGreekWritesNothing()
    {
        var vocab = CreateGreekVocab();
        // Only a file with no block can pick it here, and the app used to print it.
        var backend = GreekModel(vocab, block: 0f, new Dictionary<int, int>
        {
            [1] = Unknown,
            [2] = 5,
            [3] = Unknown,
            [5] = 7,
            [6] = Unknown,
        });
        using var engine = GreekEngine(backend, vocab);

        var transcript = await engine.TranscribeAsync(Take(Loud(3.0)), "auto");

        Assert.Equal("the2", transcript.Text);
        Assert.Equal([" the", "2"], transcript.TokenTimings!.Select(t => t.Text));
    }

    [Theory]
    [InlineData(ShippedBlock)]
    [InlineData(0f)]
    public async Task ATakeThatEndsOnAGreekWordStillGetsItsSigma(float block)
    {
        var vocab = CreateGreekVocab();
        // The word's last piece carries the decoder past the audio, so only the end-of-audio pass can add to it.
        var backend = new ScriptedRecipeBackend((_, frame, previous, allowed, blocked) => (frame, previous) switch
        {
            (2, GreekBlank) => (1, 100),
            (_, 1) => (vocab.SelectAfter(Scores(GreekBlank, unknown: -15f, block), previous, allowed, blocked), 1),
            _ => (GreekBlank, 1),
        });
        using var engine = GreekEngine(backend, vocab);

        var transcript = await engine.TranscribeAsync(Take(Loud(3.0)), "el");

        Assert.Equal("της", transcript.Text);
    }

    [Fact]
    public void TheSigmaStaysWithItsLetterWhenTwoWindowsAreJoined()
    {
        var vocab = CreateGreekVocab();
        var recipe = CreateRecipe(new ScriptedRecipeBackend(), vocab);
        var left = new List<ParakeetTdtRecipe.DecodedToken> { new(1, 0, 1, UnknownFrame: 1), new(2, 10, 1, UnknownFrame: 11) };
        var right = new List<ParakeetTdtRecipe.DecodedToken> { new(2, 10, 1, UnknownFrame: 11), new(3, 12, 1) };

        // κα was marked in both windows, and the second window shows the word goes on.
        Assert.Equal("της και", recipe.TokensToText(recipe.Merge(left, right)));
    }

    [Fact]
    public void TheSigmaOnlyTheLaterWindowHeardSurvivesTheJoin()
    {
        var vocab = CreateGreekVocab();
        var recipe = CreateRecipe(new ScriptedRecipeBackend(), vocab);
        var left = new List<ParakeetTdtRecipe.DecodedToken> { new(1, 0, 1), new(2, 10, 1), new(3, 12, 1) };
        var right = new List<ParakeetTdtRecipe.DecodedToken> { new(2, 10, 1), new(3, 12, 1, UnknownFrame: 13), new(1, 20, 1) };

        Assert.Equal("τη καις τη", recipe.TokensToText(recipe.Merge(left, right)));
    }

    [Fact]
    public async Task TheUnknownPieceDoesNotUseUpTheSymbolLimitOfAWindow()
    {
        var vocab = CreateGreekVocab();
        var script = Enumerable.Range(0, 180).ToDictionary(frame => frame, frame => frame % 2 == 0 ? 1 : Unknown);
        using var engine = GreekEngine(GreekModel(vocab, ShippedBlock, script), vocab);

        var transcript = await engine.TranscribeAsync(Take(Loud(15.0)), "el");

        // 90 words and 90 sigmas: 180 symbols against a limit of 150 pieces.
        Assert.Equal(90, transcript.Text.Split(' ').Length);
        Assert.Equal(90, transcript.Text.Count(c => c == 'ς'));
    }
}
