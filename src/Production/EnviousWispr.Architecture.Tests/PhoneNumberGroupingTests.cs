using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// #570: a run of seven or ten digits was given phone dashes for its length alone, so "1 250 000" was typed
/// "125-0000". Dashes now need a phone number's own groups.
/// </summary>
public sealed class PhoneNumberGroupingTests
{
    [Theory]
    [InlineData("the budget is 1 250 000")]
    [InlineData("the town has 1 000 000 people")]
    [InlineData("the company is worth 1 000 000 000")]
    [InlineData("the budget is 1\u00a0250\u00a0000")]
    [InlineData("the budget is 1\u202f250\u202f000")]
    [InlineData("1 250 000 people came")]
    [InlineData("the price is $1 250 000")]
    [InlineData("the total is 1 250 000,50 euros")]
    [InlineData("the file is 1 048 576 bytes")]
    [InlineData("in 2026 500 000 people moved")]
    [InlineData("in 2026 125 people joined")]
    [InlineData("due on 1 12 2026")]
    [InlineData("account 6016 133")]
    [InlineData("call 0412 345 678")]
    [InlineData("appelez 06 12 34 56 78")]
    [InlineData("call 800 555 12 34")]
    [InlineData("chapter one 250 000 words")]
    public void ANumberThatIsNotGroupedLikeAPhoneNumberStaysAsWritten(string written) =>
        Assert.Equal(written, InverseTextNormalizer.Normalize(written));

    [Theory]
    [InlineData("call me at 555 1234", "call me at 555-1234")]
    [InlineData("555 1234 is my number", "555-1234 is my number")]
    [InlineData("my number is 212 555 0147", "my number is 212-555-0147")]
    [InlineData("call 212\u00a0555\u00a00147 today", "call 212-555-0147 today")]
    [InlineData("call 212\u202f555\u202f0147 today", "call 212-555-0147 today")]
    [InlineData("call five five five one two three four", "call 555-1234")]
    [InlineData("call five five five 1234", "call 555-1234")]
    [InlineData("call 555 one two three four", "call 555-1234")]
    [InlineData("the number is 5 5 5 1 2 3 4", "the number is 555-1234")]
    [InlineData("the number is 2 1 2 5 5 5 0 1 4 7", "the number is 212-555-0147")]
    [InlineData("o five five five one two three four five six", "055-512-3456")]
    [InlineData("call me at 212 five five five zero one four seven", "call me at 212-555-0147")]
    public void APhoneNumberStillGetsItsDashes(string written, string expected) =>
        Assert.Equal(expected, InverseTextNormalizer.Normalize(written));

    // A range joins two whole numbers. The range steps read a dashed number's last block or its first as a
    // number of its own, which lost a leading zero ("212-555-147-5") and tied an amount to a phone number.
    [Theory]
    [InlineData("send 1 250 000 to 212 555 0147", "send 1 250 000 to 212-555-0147")]
    [InlineData("send 500 to 212 555 0147", "send 500 to 212-555-0147")]
    [InlineData("send five thousand to 212 555 0147", "send 5,000 to 212-555-0147")]
    [InlineData("calls from 212 555 0147 to 212 555 0199", "calls from 212-555-0147 to 212-555-0199")]
    [InlineData("call 212 555 0147 to 5 people", "call 212-555-0147 to 5 people")]
    [InlineData("between 5 and 212 555 0147", "between 5 and 212-555-0147")]
    [InlineData("5 through 212 555 0147", "5 through 212-555-0147")]
    [InlineData("212 555 0147 through 5", "212-555-0147 through 5")]
    [InlineData("from 2026-12-20 to 2026-12-25", "from 2026-12-20 to 2026-12-25")]
    [InlineData("10-12 to 14 people", "10-12 to 14 people")]
    public void ARangeNeverTakesAPieceOfADashedNumber(string written, string expected) =>
        Assert.Equal(expected, InverseTextNormalizer.Normalize(written));

    [Theory]
    [InlineData("from 6 to 55", "from 6-55")]
    [InlineData("from five to ten", "from 5-10")]
    [InlineData("between 5 and 10", "between 5-10")]
    [InlineData("from 10 000 to 20 000", "from 10 000-20 000")]
    [InlineData("open 9 to 5", "open 9-5")]
    [InlineData("pages 5 to 10", "pages 5-10")]
    [InlineData("pages 3 through 9", "pages 3-9")]
    [InlineData("5 to 10-year bonds", "5-10-year bonds")]
    public void ARangeBetweenWholeNumbersStillJoins(string written, string expected) =>
        Assert.Equal(expected, InverseTextNormalizer.Normalize(written));

    // With the app's own settings: the filler step leaves the groups whole (#566) and the phone rule refuses them.
    [Fact]
    public async Task AGroupedNumberSurvivesTheWholePipeline()
    {
        var pipeline = new DeterministicTextPipeline();

        var result = await pipeline.ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "the town has 1 000 000 people", ParakeetModelIds.Final),
            [],
            DeterministicTextOptions.From(DictationPreferences.Default)));

        Assert.False(result.IsDegraded);
        Assert.Equal("the town has 1 000 000 people", result.Output.Text);
    }

    // A Parakeet take too short to identify goes down the English number path, where the rule runs.
    [Fact]
    public async Task AShortFrenchTakeKeepsItsGroupedNumber()
    {
        var pipeline = new DeterministicTextPipeline();

        var result = await pipeline.ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "environ 1 250 000", ParakeetModelIds.Final),
            [],
            DeterministicTextOptions.From(DictationPreferences.Default) with { FillerRemovalEnabled = false }));

        Assert.Equal(ItnRouteKind.English, result.ItnRoute?.Kind);
        Assert.False(result.IsDegraded);
        Assert.Equal("environ 1 250 000", result.Output.Text);
    }
}
