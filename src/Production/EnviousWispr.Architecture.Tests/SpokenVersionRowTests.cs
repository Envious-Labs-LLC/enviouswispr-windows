using System.Text.Json;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Spoken versions, IP addresses, section numbers, codes, dates, web addresses and line breaks, row by row from the
/// macOS app's tests. When this fails, the user sees "2.5 point zero", "COVID dash 19", or a new line that starts
/// with a space. Ref: #757, #772.
/// </summary>
public sealed class SpokenVersionRowTests
{
    private sealed record Row(string Route, string Said, string Written);

    [Fact]
    public void TheMacRowsAreWrittenAsTheMacWritesThem()
    {
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "spoken-version-rows.jsonl"))
            .Select(line => JsonSerializer.Deserialize<Row>(line, JsonSerializerOptions.Web)!)
            .ToArray();
        Assert.Equal(119, rows.Length);

        Assert.All(rows, row => Assert.Equal(
            row.Written,
            row.Route == "neutral"
                ? InverseTextNormalizer.NormalizeLanguageNeutral(row.Said)
                : Typed(row.Said, punctuation: row.Route == "en-punctuation")));
    }

    // As the app calls it: the spoken symbol words are on.
    private static string Typed(string said, bool punctuation) =>
        InverseTextNormalizer.Normalize(said, punctuation, spokenSymbols: true, out _);

    // A one-word name before a site of two or more parts is a website, unless that address is one the user saved.
    [Fact]
    public void ASavedAddressStillWinsOverAWebsite()
    {
        const string said = "Visit john at mail dot example dot com";
        var saved = new HashSet<string>(StringComparer.Ordinal) { "john@mail.example.com" };

        Assert.Equal("Visit john at mail.example.com", InverseTextNormalizer.Normalize(said));
        Assert.Equal(
            "Visit john@mail.example.com",
            InverseTextNormalizer.Normalize(said, false, false, true, out _, saved));
    }

    [Theory]
    // A line that starts with a list mark or a slash keeps it.
    [InlineData("shopping new line hyphen milk", "shopping\n-milk")]
    [InlineData("shopping new line em dash milk new line em dash bread", "shopping\n\u2014milk\n\u2014bread")]
    [InlineData("alpha new line slash beta", "alpha\n/beta")]
    // A break at either end of an English take is not typed, here as on the Mac. Smart insertion reads the first
    // and last characters, so they must not change by accident.
    [InlineData("thanks new line", "thanks")]
    [InlineData("new line thanks", "thanks")]
    [InlineData("thanks period new paragraph", "thanks.")]
    public void ASpokenBreakKeepsItsListMarkAndTheEndsOfTheTake(string said, string written) =>
        Assert.Equal(written, Typed(said, punctuation: true));

    [Theory]
    // A chain stops at the end of its line, so the next line keeps its own number.
    [InlineData("See section one point two point three\nFour people attended.", "See section 1.2.3\nFour people attended.")]
    // A chain with a part that does not read stays whole.
    [InlineData("IP one nine two dot one 6 eight dot one dot one", "IP one nine two dot one 6 eight dot one dot one")]
    // The "point" of "exclamation point" is not part of the version after it.
    [InlineData("Stop. Exclamation point Version two point three point four", "Stop! Version 2.3.4")]
    public void AChainIsReadOnItsOwnLineAndWhole(string said, string written) =>
        Assert.Equal(written, Typed(said, punctuation: true));
}
