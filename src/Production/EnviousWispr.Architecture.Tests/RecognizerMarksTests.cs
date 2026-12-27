using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// #3594: with Spoken punctuation on, the engine's own comma or period beside a mark the user speaks is
/// removed, and a command the engine wrote twice becomes one.
/// Ref: macOS RecognizerMarksTests.swift.
/// </summary>
public sealed class RecognizerMarksTests
{
    [Theory]
    [InlineData("Hello. Period", "Hello.")]
    [InlineData("hello period", "hello.")]
    [InlineData("period hello", ". Hello")]
    [InlineData("Mr. period", "Mr.")]
    [InlineData("3. period", "3.")]
    [InlineData("U.S. comma", "U.S.,")]
    [InlineData("Dr. question mark", "Dr.?")]
    [InlineData("e.g. comma", "e.g.,")]
    [InlineData("p.m. comma", "p.m.,")]
    [InlineData("end.) comma", "end),")]
    [InlineData("\"quote.\" period", "\"quote\".")]
    [InlineData("period.period", ".")]
    [InlineData("comma , comma", ",")]
    [InlineData("colon: colon", ":")]
    [InlineData("period. period. period.", ".")]
    [InlineData("period period", "..")]
    [InlineData("wait... period", "wait....")]
    [InlineData("example dot com period", "example.com.")]
    [InlineData("Meet John Jr. comma and Jane", "Meet John Jr., and Jane")]
    [InlineData("Use tools, etc. comma and supplies", "Use tools, etc., and supplies")]
    [InlineData("Ask J. comma next", "Ask J., next")]
    [InlineData("Maple Ave. comma", "Maple Ave.,")]
    [InlineData("Acme Inc. comma", "Acme Inc.,")]
    [InlineData("I said no. comma but", "I said no, but")]
    [InlineData("Tell Ed. comma now", "Tell Ed, now")]
    public void EnglishBoundaryRowsAbsorbRecognizerMarksBesideSpokenCommands(string input, string expected)
    {
        var result = InverseTextNormalizer.Normalize(input, spokenPunctuation: true);
        Assert.Equal(expected, result);
    }

    // Breaks said in a row are all written, and the engine's marks after them go. Ref: #788.
    [Theory]
    [InlineData("thanks new line. See you", "thanks\nSee you")]
    [InlineData("Dear Anna, new line new line, thank you", "Dear Anna,\n\nthank you")]
    [InlineData("Is that ok? New line. New line. Yes.", "Is that ok?\n\nYes.")]
    [InlineData("New line, new line, new paragraph. Thanks, new paragraph, new line.", "\n\n\n\nThanks,\n\n\n")]
    [InlineData("apples new line. 5 pears new line .5 kilos new line .env", "apples\n5 pears\n.5 kilos\n.env")]
    // No other spacing step takes a said break, and any mark between two breaks is the engine's.
    [InlineData("step 5 new line. new line. .5 kilos", "step 5\n\n.5 kilos")]
    [InlineData("room 5 new line -3 degrees", "room 5\n-3 degrees")]
    [InlineData("thanks new line; new line. See you", "thanks\n\nSee you")]
    [InlineData("thanks new line,? new line. See you", "thanks\n\nSee you")]
    public void BreaksSaidInARowAreWrittenInTheNumberSaid(string said, string written) =>
        Assert.Equal(written, InverseTextNormalizer.Normalize(said, spokenPunctuation: true));

    [Theory]
    [InlineData("de", "Diktiere", "Danke, Diktiere neue Zeile,, Diktiere neue Zeile; bis morgen", "Danke,\n\nBis morgen")]
    [InlineData("fr", "Place", "Merci, Place à la ligne, Place à la ligne, salut", "Merci,\n\nSalut")]
    [InlineData("es", "Añade", "Gracias, Añade nueva línea, Añade nueva línea, adiós", "Gracias,\n\nAdiós")]
    [InlineData("it", "Metti", "Grazie, Metti nuova riga, Metti nuova riga, ciao", "Grazie,\n\nCiao")]
    public void BreaksSaidWithAStartWordAreNotMergedEither(string language, string startWord, string said, string written) =>
        Assert.Equal(written, InverseTextNormalizer.ApplyStartWordPunctuation(said, language, startWord).Text);

    [Fact]
    public void AFullStopSaidBeforeTwoBreaksStillCountsAsSaid()
    {
        var written = InverseTextNormalizer.Normalize("see you period new line , new line,", spokenPunctuation: true, out var said);

        Assert.Equal("see you.\n\n", written);
        Assert.True(said);
    }

    [Fact]
    public void Step4LiveParakeetTakeWithModelPunctuationNormalizesToSingleFullStop()
    {
        // Bug reported in UAT Step 4: Parakeet attaches model punctuation "Sounds good. See you tomorrow period."
        // Prior to absorption, ApplyPunctuation turned this into "Sounds good. See you tomorrow.."
        const string rawTake = "Sounds good. See you tomorrow period.";
        var normalized = InverseTextNormalizer.Normalize(rawTake, spokenPunctuation: true, out var spokenFinalFullStop);

        Assert.Equal("Sounds good. See you tomorrow.", normalized);
        Assert.True(spokenFinalFullStop);
    }

    [Fact]
    public void Step4LiveParakeetTakeWithPauseCommaAndDoubleDotNormalizesCleanly()
    {
        // Pause comma before spoken command: "Sounds good. See you tomorrow, period."
        var withComma = InverseTextNormalizer.Normalize("Sounds good. See you tomorrow, period.", spokenPunctuation: true, out var spoken1);
        Assert.Equal("Sounds good. See you tomorrow.", withComma);
        Assert.True(spoken1);

        // Trailing double dot: "Sounds good. See you tomorrow period.."
        var withDoubleDot = InverseTextNormalizer.Normalize("Sounds good. See you tomorrow period..", spokenPunctuation: true, out var spoken2);
        Assert.Equal("Sounds good. See you tomorrow.", withDoubleDot);
        Assert.True(spoken2);
    }

    [Fact]
    public async Task Step4DeterministicPipelineCasualModeKeepsSingleFullStopOnSpokenPeriodTake()
    {
        var pipeline = PatientPipeline.Create();
        var request = new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "Sounds good. See you tomorrow period.", "whisper", DetectedLanguage: "en"),
            CustomWords: [],
            Options: new DeterministicTextOptions(
                WordCorrectionEnabled: false,
                FillerRemovalEnabled: false,
                EmojiFormatterEnabled: false,
                SpokenPunctuationEnabled: true,
                CasualModeEnabled: true));

        var result = await pipeline.ProcessAsync(request);

        // In Casual Mode with spoken punctuation, user explicitly spoke "period", so the single period is preserved.
        Assert.Equal("Sounds good. See you tomorrow.", result.Output.Text);
        var casualReceipt = result.Receipts.Single(r => r.Stage == DeterministicTextStage.CasualEnding);
        Assert.Equal(DeterministicStageStatus.Completed, casualReceipt.Status);
        Assert.False(casualReceipt.Changed);
    }

    // The number step's longest time limit. A pattern limit below it lets a busy PC drop the step's
    // work while the step still has time left (#556).
    private static readonly TimeSpan PatternLimit = TimeSpan.FromSeconds(5);

    [Fact]
    public void NoNumberPatternGivesUpBeforeTheNumberStepDoes()
    {
        InverseTextNormalizer.Warm();
        var numberStep = DeterministicTextPipeline.DefaultSteps()
            .Single(step => step.Stage == DeterministicTextStage.InverseTextNormalization);
        var longDictation = new string('a', 1_000_000);

        var longestStepLimit = numberStep.GetTimeout(new DeterministicTextContext(
            new Transcript(DictationSessionId.Create(), longDictation, "parakeet"),
            longDictation,
            [],
            new DeterministicTextOptions(false, false, false, false)));

        Assert.Equal(PatternLimit, longestStepLimit);
        var built = (ConcurrentDictionary<(string Pattern, bool IgnoreCase), Regex>)typeof(InverseTextNormalizer)
            .GetField("Patterns", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        Assert.NotEmpty(built);
        Assert.All(built.Values, pattern => Assert.Equal(PatternLimit, pattern.MatchTimeout));
    }

    [Fact]
    public void RecognizerMarksAndPostProcessingUseSourceGeneratedRegexWithoutRuntimeCompiledOption()
    {
        InverseTextNormalizer.Warm();

        var assembly = typeof(InverseTextNormalizer).Assembly;
        var compiledOffenders = new List<string>();
        var generatedRecognizerRegexCount = 0;

        foreach (var type in assembly.GetTypes())
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            foreach (var field in type.GetFields(flags))
            {
                if (field.FieldType == typeof(Regex) && field.GetValue(null) is Regex regex)
                {
                    if ((regex.Options & RegexOptions.Compiled) != 0)
                    {
                        compiledOffenders.Add($"{type.Name}.{field.Name}");
                    }
                }
            }

            foreach (var method in type.GetMethods(flags))
            {
                if (method.ReturnType == typeof(Regex) && method.GetParameters().Length == 0)
                {
                    var regex = (Regex)method.Invoke(null, null)!;
                    if ((regex.Options & RegexOptions.Compiled) != 0)
                    {
                        compiledOffenders.Add($"{type.Name}.{method.Name}()");
                    }

                    if (type == typeof(InverseTextNormalizer))
                    {
                        generatedRecognizerRegexCount++;
                        Assert.Equal(PatternLimit, regex.MatchTimeout);
                    }
                }
            }
        }

        var patternsField = typeof(InverseTextNormalizer).GetField(
            "Patterns",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(patternsField);
        var patterns = (ConcurrentDictionary<(string Pattern, bool IgnoreCase), Regex>)patternsField.GetValue(null)!;
        Assert.NotEmpty(patterns);
        foreach (var pair in patterns)
        {
            if ((pair.Value.Options & RegexOptions.Compiled) != 0)
            {
                compiledOffenders.Add($"Patterns[{pair.Key.Pattern}]");
            }
        }

        Assert.True(
            generatedRecognizerRegexCount >= 9,
            $"Expected all recognizer-mark patterns on InverseTextNormalizer to be [GeneratedRegex] methods, found {generatedRecognizerRegexCount}.");
        Assert.Empty(compiledOffenders);
    }

    [Fact]
    public async Task WarmAndRecognizerMarkReconciliationSucceedUnderConcurrentCallsAndUsePublicationOnlyLazy()
    {
        var sourcePath = Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "EnviousWispr.PostProcessing",
            "InverseTextNormalizer.cs");
        if (File.Exists(sourcePath))
        {
            var source = await File.ReadAllTextAsync(sourcePath);
            Assert.Contains("LazyThreadSafetyMode.PublicationOnly", source, StringComparison.Ordinal);
        }

        var tasks = Enumerable.Range(0, 16).Select(index => Task.Run(() =>
        {
            InverseTextNormalizer.Warm();
            var reconciled = InverseTextNormalizer.ReconcileEnglishRecognizerMarks(
                " Mr. comma J. comma U.S. comma hello. comma, comma period. period new line. wait, new paragraph. ");
            Assert.Equal(
                " Mr. comma J. comma U.S. comma hello comma period new line. wait, new paragraph. ",
                reconciled);
            var absorbed = InverseTextNormalizer.AbsorbRecognizerMarks(
                " Sounds good. See you tomorrow, period.. ");
            Assert.Equal(" Sounds good. See you tomorrow period ", absorbed);
            var normalized = InverseTextNormalizer.Normalize(
                $"Sounds good. See you tomorrow, period.. Take {index + 1} is ready, comma thanks.",
                spokenPunctuation: true,
                out var spokenFinalFullStop);
            Assert.Equal($"Sounds good. See you tomorrow. Take {index + 1} is ready, thanks.", normalized);
            Assert.False(spokenFinalFullStop);
        }));

        await Task.WhenAll(tasks);
    }
}
