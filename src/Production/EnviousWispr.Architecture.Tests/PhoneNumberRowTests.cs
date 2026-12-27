using System.Text.Json;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// A spoken plus before a telephone number, row by row from the macOS app's tests. When this fails, a number keeps
/// its spoken plus word, loses a digit, or a sum, a count or a price is rewritten. Ref: #735.
/// </summary>
public sealed class PhoneNumberRowTests
{
    private sealed record Row(string Language, string Said, string? Written);

    [Fact]
    public void ANumberIsRewrittenOnlyWhereOneWasSaid()
    {
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "phone-rows.jsonl"))
            .Select(line => JsonSerializer.Deserialize<Row>(line, JsonSerializerOptions.Web)!)
            .ToArray();

        Assert.NotEmpty(rows);
        var wrong = rows
            .Select(row => (row.Said, Want: row.Written ?? row.Said, Rules: new LanguageRuleSet(row.Language)))
            .Select(row => (row.Said, row.Want, row.Rules, Got: InverseTextNormalizer.Normalize(row.Said, row.Rules)))
            .Where(result => result.Got != result.Want ||
                InverseTextNormalizer.Normalize(result.Got, result.Rules) != result.Got ||
                Digits(result.Got) != Digits(result.Said))
            .Select(result => $"{result.Rules.BaseCode}: {result.Said} -> {result.Got} (want {result.Want})")
            .ToArray();
        Assert.Empty(wrong);
    }

    [Fact]
    public void ANumberingPlanThatFailsLeavesTheTextAsSaid()
    {
        const string said = "Ruf plus 49 176 9087654 an";

        Assert.Equal(said, InverseTextNormalizer.SpokenPhoneNumbers(said, "de", new FailingPlan()));
    }

    private static string Digits(string text) => string.Concat(text.Where(char.IsAsciiDigit));

    private sealed class FailingPlan : InverseTextNormalizer.INumberingPlan
    {
        public bool IsCallingCode(string code) => throw new InvalidOperationException("no numbering data");

        public (string CallingCode, string Written)? Read(string digits) =>
            throw new InvalidOperationException("no numbering data");
    }
}
