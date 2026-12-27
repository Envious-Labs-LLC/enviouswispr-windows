using System.Text.Json;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// German clock times, percent and postcodes, row by row from the macOS app's tests. When this fails, a German
/// dictation keeps a time or a percentage in words, or a sentence that holds neither comes out changed. Ref: #735.
/// </summary>
public sealed class GermanTimeRowTests
{
    private sealed record Row(string Said, string? Written);

    [Fact]
    public void GermanWritesATimePercentOrPostcodeOnlyWhereOneWasSaid()
    {
        var german = new LanguageRuleSet("de");
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "german-time-rows.jsonl"))
            .Select(line => JsonSerializer.Deserialize<Row>(line, JsonSerializerOptions.Web)!)
            .ToArray();

        Assert.NotEmpty(rows);
        var wrong = rows
            .Select(row => (row.Said, Want: row.Written ?? row.Said, Got: InverseTextNormalizer.Normalize(row.Said, german)))
            .Where(result => result.Got != result.Want || InverseTextNormalizer.Normalize(result.Got, german) != result.Got)
            .Select(result => $"{result.Said} -> {result.Got} (want {result.Want})")
            .ToArray();
        Assert.Empty(wrong);
    }

    // The German rules follow the language of the take: set by the user, or heard by an engine that reports it.
    // With no language known, a take too short to identify is left as said.
    [Theory]
    [InlineData("de", "whisper", null, "Wir kommen um halb sieben.", "Wir kommen um 6:30.")]
    [InlineData(null, "whisper", "de", "Wir kommen um halb sieben.", "Wir kommen um 6:30.")]
    [InlineData(null, "parakeet", null, "Wir treffen uns um viertel nach vier.", "Wir treffen uns um 4:15.")]
    [InlineData(null, "parakeet", null, "Um halb drei.", "Um halb drei.")]
    public async Task TheTakesLanguageDecidesWhetherGermanRulesRun(
        string? set, string engine, string? heard, string said, string written)
    {
        var transcript = new Transcript(
            DictationSessionId.Create(), said, engine, DetectedLanguage: heard, RecognitionLanguage: set);
        var result = await PatientPipeline.Create().ProcessAsync(new DeterministicTextRequest(
            transcript, [], new DeterministicTextOptions(false, false, false, false)));

        Assert.Equal(written, result.Output.Text);
    }
}
