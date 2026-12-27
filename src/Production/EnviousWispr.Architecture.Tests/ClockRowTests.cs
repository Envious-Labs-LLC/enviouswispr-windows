using System.Text.Json;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// French, Spanish, Italian, Portuguese and Dutch clock times, row by row from the macOS app's tests, with rows for
/// the sentences where this app is stricter. When this fails, a dictated time stays in words, or a count, an amount
/// or a distance comes out changed. Ref: #735.
/// </summary>
public sealed class ClockRowTests
{
    private sealed record Row(string Language, string Said, string? Written);

    [Fact]
    public void ATimeIsWrittenOnlyWhereOneWasSaid()
    {
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "clock-rows.jsonl"))
            .Select(line => JsonSerializer.Deserialize<Row>(line, JsonSerializerOptions.Web)!)
            .ToArray();

        Assert.NotEmpty(rows);
        var wrong = rows
            .Select(row => (row.Said, Want: row.Written ?? row.Said, Rules: new LanguageRuleSet(row.Language)))
            .Select(row => (row.Said, row.Want, row.Rules, Got: InverseTextNormalizer.Normalize(row.Said, row.Rules)))
            .Where(result => result.Got != result.Want ||
                InverseTextNormalizer.Normalize(result.Got, result.Rules) != result.Got)
            .Select(result => $"{result.Rules.BaseCode}: {result.Said} -> {result.Got} (want {result.Want})")
            .ToArray();
        Assert.Empty(wrong);
    }

    // The rules follow the language of the take. With no language known, a take too short to identify stays as said.
    [Theory]
    [InlineData("fr", "parakeet", null, "On se retrouve à sept heures et demie.", "On se retrouve à 7h30.")]
    [InlineData(null, "whisper", "es", "Nos vemos a las ocho y media.", "Nos vemos a las 8:30.")]
    [InlineData("it", "whisper", null, "Ci vediamo alle otto e mezza.", "Ci vediamo alle 8:30.")]
    [InlineData("pt", "whisper", null, "A reunião começa às sete e meia.", "A reunião começa às 7h30.")]
    [InlineData(null, "whisper", "nl", "We beginnen om half negen.", "We beginnen om 8.30.")]
    [InlineData("en", "whisper", null, "We beginnen om half negen.", "We beginnen om half negen.")]
    public async Task TheTakesLanguageDecidesWhichClockRulesRun(
        string? set, string engine, string? heard, string said, string written)
    {
        var transcript = new Transcript(
            DictationSessionId.Create(), said, engine, DetectedLanguage: heard, RecognitionLanguage: set);
        var result = await PatientPipeline.Create().ProcessAsync(new DeterministicTextRequest(
            transcript, [], new DeterministicTextOptions(false, false, false, false)));

        Assert.Equal(written, result.Output.Text);
    }
}
