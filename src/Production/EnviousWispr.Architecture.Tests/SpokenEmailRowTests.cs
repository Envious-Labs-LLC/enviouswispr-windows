using System.Text.Json;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Spoken email addresses, row by row from the macOS app's tests. When this fails, the user sees an address they
/// never said ("La mia email è@example.it"), or loses one they did say. Names and hosts are made up. Ref: #734.
/// </summary>
public sealed class SpokenEmailRowTests
{
    private sealed record Row(string Route, string Said, string? Written);

    [Fact]
    public void TheOtherLanguagesWriteAnAddressOnlyWhereOneWasSaid()
    {
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "spoken-email-rows.jsonl"))
            .Select(line => JsonSerializer.Deserialize<Row>(line, JsonSerializerOptions.Web)!)
            .Where(row => row.Route == "neutral")
            .ToArray();

        Assert.NotEmpty(rows);
        var wrong = rows
            .Select(row => (row.Said, Want: row.Written ?? row.Said, Got: InverseTextNormalizer.NormalizeLanguageNeutral(row.Said)))
            .Where(result => result.Got != result.Want)
            .Select(result => $"{result.Said} -> {result.Got} (want {result.Want})")
            .ToArray();
        Assert.Empty(wrong);
    }
}
