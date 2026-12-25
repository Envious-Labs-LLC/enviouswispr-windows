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

    // Pieces that come in two capitals, or as one piece in one window and two in the other.
    private static readonly string[] SeamTokens =
    [
        "<unk>",   // 0
        " τη",     // 1
        " Τη",     // 2
        " ΤΗ",     // 3
        ",",       // 4
        " κα",     // 5
        "ι",       // 6
        " και",    // 7
        " Κα",     // 8
        "<blk>",   // 9
    ];

    private const int SeamBlank = 9;

    private static ParakeetTdtRecipe SeamRecipe(ScriptedRecipeBackend? backend = null) =>
        CreateRecipe(backend ?? new ScriptedRecipeBackend(), ParakeetVocabulary.FromTokens(SeamTokens, SeamBlank));

    private static ParakeetTdtRecipe.DecodedToken Piece(int id, int frame) => new(id, frame, 1);

    private static ParakeetTdtRecipe.DecodedToken Marked(int id, int frame) => new(id, frame, 1, UnknownFrame: frame + 1);

    [Fact]
    public void TheCapitalAndLowerCaseCopiesOfAWordShareTheirSigma()
    {
        var recipe = SeamRecipe();

        // The lower-case copy is kept, whether it came first or second.
        Assert.Equal("της", recipe.TokensToText(recipe.CollapseSeamDuplicates([Marked(2, 10), Piece(1, 12)])));
        Assert.Equal("της", recipe.TokensToText(recipe.CollapseSeamDuplicates([Piece(1, 10), Marked(2, 12)])));
        // The capital copy is kept.
        Assert.Equal("Της", recipe.TokensToText(recipe.CollapseSeamDuplicates([Piece(2, 10), Marked(3, 12)])));
        // The kept copy ends in a comma: the sigma still goes on its last letter.
        Assert.Equal("της,", recipe.TokensToText(recipe.CollapseSeamDuplicates([Piece(1, 10), Piece(4, 11), Marked(2, 12)])));
        // A mark inside the dropped copy, before the word went on, is not the kept word's sigma.
        Assert.Equal("και", recipe.TokensToText(recipe.CollapseSeamDuplicates([Piece(7, 10), Marked(8, 12), Piece(6, 13)])));
    }

    [Fact]
    public void TheMarkKeepsItsPlaceAfterTheKeptLetter()
    {
        var kept = ParakeetTdtRecipe.HandOverMark(Marked(1, 30), Piece(1, 10));

        Assert.Equal(11, kept.UnknownFrame);
    }

    [Fact]
    public void TheSigmaSurvivesWhenOneWindowSpelledTheWordInOnePieceAndTheOtherInTwo()
    {
        var recipe = SeamRecipe();
        var left = new List<ParakeetTdtRecipe.DecodedToken> { Piece(1, 0), Marked(7, 10), Piece(1, 20) };
        var right = new List<ParakeetTdtRecipe.DecodedToken> { Piece(1, 0), Piece(5, 10), Piece(6, 11), Piece(1, 20) };

        // The later window's two pieces are kept and the marked single piece is dropped.
        Assert.Equal("τη καις τη", recipe.TokensToText(recipe.Merge(left, right)));
    }

    [Fact]
    public void TheSigmaOfAWindowThatStartsInsideTheWordStillCounts()
    {
        var recipe = SeamRecipe();
        var left = new List<ParakeetTdtRecipe.DecodedToken> { Piece(1, 0), Piece(5, 10), Piece(6, 11), Piece(1, 20) };
        var right = new List<ParakeetTdtRecipe.DecodedToken> { Marked(6, 11), Piece(1, 20) };

        Assert.Equal("τη καις τη", recipe.TokensToText(recipe.Merge(left, right)));
    }

    [Fact]
    public void TheSigmaSurvivesAJoinAtTheMidpoint()
    {
        var recipe = SeamRecipe();
        var left = new List<ParakeetTdtRecipe.DecodedToken> { Piece(1, 30) };
        var right = new List<ParakeetTdtRecipe.DecodedToken> { Marked(1, 30), Piece(5, 60) };

        Assert.Equal("της κα", recipe.TokensToText(recipe.Merge(left, right)));
    }

    [Fact]
    public void AMarkBeforeTheWordWentOnIsNotHandedToAShorterCopy()
    {
        var recipe = SeamRecipe();
        var left = new List<ParakeetTdtRecipe.DecodedToken> { Piece(5, 30) };
        var right = new List<ParakeetTdtRecipe.DecodedToken> { Marked(5, 30), Piece(6, 31), Piece(1, 60) };

        Assert.Equal("κα τη", recipe.TokensToText(recipe.Merge(left, right)));
    }

    [Fact]
    public void TheSigmaOnlyARepairProbeHeardGoesToTheWordBesideTheGap()
    {
        // Only the first probe starts on the word. A later cut of real audio would not hold it at all.
        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) => (window, frame) switch
        {
            (0, 0) => (1, 1),
            (0, 1) => (Unknown, 1),
            _ => (SeamBlank, 1),
        });
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = SeamRecipe(backend);

        var repaired = recipe.RepairSeamGaps(Loud(3.0), [Piece(1, 0), Piece(5, 35)], null, null, runContext, CancellationToken.None);

        Assert.Equal("της κα", recipe.TokensToText(repaired));
    }

    [Fact]
    public void TheSigmaOnlyTheLastWindowsWarmUpHeardGoesToTheWordListedBefore()
    {
        // Twenty seconds: the last window starts its warm-up at frame 64 and lists pieces from frame 161.
        var backend = new ScriptedRecipeBackend((window, frame, _, _, _) => (window, frame) switch
        {
            (0, 100) => (1, 1),
            (1, 36) => (1, 1),
            (1, 37) => (Unknown, 1),
            (1, 131) => (5, 1),
            _ => (SeamBlank, 1),
        });
        using var runContext = backend.CreateRunContext(CancellationToken.None);
        var recipe = SeamRecipe(backend);

        var result = recipe.Transcribe(Loud(20.0), null, null, runContext, CancellationToken.None);

        Assert.Equal(2, result.WindowCount);
        Assert.Equal("της κα", recipe.TokensToText(result.Tokens));
        Assert.Equal([100, 195], result.Tokens.Select(token => token.Frame));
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
