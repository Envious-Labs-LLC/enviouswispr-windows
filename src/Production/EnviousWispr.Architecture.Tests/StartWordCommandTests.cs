using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// A start-word command said in full, with Language on automatic. When this fails, the user sees "Diktiere Punkt"
/// typed as words, or an English sentence with a mark it never asked for. Sentences are made up. Ref: #757.
/// </summary>
public sealed class StartWordCommandTests
{
    private const string Parakeet = ParakeetModelIds.Final + ":cpu:isolated";

    [Theory]
    // Read as no language, or as the wrong one by an engine that names one: the command runs.
    [InlineData("Bis morgen Diktiere Punkt", Parakeet, null, null, "Bis morgen.")]
    [InlineData("Bis morgen Diktiere Punkt", "whisper", "en", null, "Bis morgen.")]
    // The start word in an ordinary sentence.
    [InlineData("Diktiere mir das bitte", Parakeet, null, null, "Diktiere mir das bitte")]
    // "Place" is the French start word: an English take keeps its words.
    [InlineData("First place point guard", Parakeet, null, null, "First place point guard")]
    [InlineData("Place point guard", Parakeet, null, null, "Place point guard")]
    // Surely another language.
    [InlineData("He asked me to say Diktiere Komma whenever the sentence is long.", Parakeet, null, null,
        "He asked me to say Diktiere Komma whenever the sentence is long.")]
    // A start word written with a separate accent mark is still the start word.
    [InlineData("Hola An\u0303ade coma adiós", Parakeet, null, null, "Hola, adiós")]
    // A language the person chose stays.
    [InlineData("Bis morgen Diktiere Punkt", Parakeet, null, "en", "Bis morgen Diktiere Punkt")]
    // Commands of two languages in a take read as neither.
    [InlineData("Diktiere Komma Metti virgola", Parakeet, null, null, "Diktiere Komma Metti virgola")]
    public async Task ACommandSaidInFullRunsOnAutomatic(
        string said, string engine, string? engineLabel, string? chosen, string written)
    {
        var transcript = new Transcript(
            DictationSessionId.Create(), said, engine, DetectedLanguage: engineLabel, RecognitionLanguage: chosen);
        var options = new DeterministicTextOptions(false, false, false, SpokenPunctuationEnabled: true);

        var result = await PatientPipeline.Create().ProcessAsync(
            new DeterministicTextRequest(transcript, [], options));

        Assert.Equal(written, result.Output.Text);
    }
}
