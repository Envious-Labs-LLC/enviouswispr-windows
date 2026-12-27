using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A currency sign the polish put beside an amount, when no currency was said, is taken away. Ref: #804.</summary>
public sealed class UnsaidCurrencySignTests
{
    [Theory]
    [InlineData("A garage is 18 a day.", "A garage is $18 a day.", "en", "A garage is 18 a day.")]
    [InlineData("That's about 220 with fitting.", "That's about £220 with fitting.", "en", "That's about 220 with fitting.")]
    [InlineData("He guessed 1,200-2,000.", "He guessed $1,200-$2,000.", "en", "He guessed 1,200-2,000.")]
    [InlineData("The price is 4,500.", "The price is USD 4,500.", "en", "The price is 4,500.")]
    [InlineData("The price is 4,500.", "The price is 4,500 EUR.", "en", "The price is 4,500.")]
    [InlineData("Rent is 1,150.", "Rent is US$1,150.", "en", "Rent is 1,150.")]
    [InlineData("The fee is 18.00 today.", "The fee is $ 18.00 today.", "en", "The fee is 18.00 today.")]
    [InlineData("Das kostet 18 pro Tag.", "Das kostet 18 € pro Tag.", "de", "Das kostet 18 pro Tag.")]
    [InlineData("Czynsz to 850 plus media.", "Czynsz to 850 zł plus media.", "pl", "Czynsz to 850 plus media.")]
    [InlineData("220 euros, then another 60.", "€220, then another $60.", "en", "€220, then another 60.")]
    [InlineData("Lunch was 12 each.", "Lunch was $12 each.", null, "Lunch was 12 each.")]
    [InlineData("The fee is 18 each.", "The fee is CAD$18 each.", "en", "The fee is 18 each.")]
    [InlineData("Room 5 costs 18.", "Room 5 CAD$18.", "en", "Room 5 18.")]
    public async Task ASignNobodySaidDoesNotReachThePerson(string said, string wrote, string? language, string delivered) =>
        Assert.Equal(delivered, await PolishedAsync(said, wrote, language));

    [Theory]
    [InlineData("It cost $5 and 5 € and £1.50 and US$20.", "It cost $5, 5 €, £1.50 and US$20.")]
    [InlineData("Make it $10-20, or $10 to $20.", "Make it $10-$20, or $10 to $20.")]
    [InlineData("They raised €5m and $1.2 million, then -$5.", "They raised €5m and $1.2 million, then -$5.")]
    [InlineData("Split it, $10 and 20.", "Split it, $10 and $20.")]
    [InlineData("It's five dollars, or 10 bucks, or 20 quid.", "It's $5, or $10, or £20.")]
    [InlineData("Fifty cents each.", "€0.50 each, or $0.50.")]
    [InlineData("That's 20p each.", "That's £0.20 each.")]
    [InlineData("Das sind fünf Euro und 80 Cent.", "Das sind 5 € und 0,80 €.")]
    [InlineData("To 50 groszy, razem 200 złotych.", "To 0,50 zł, razem 200 zł.")]
    [InlineData("Det är 500 kronor.", "Det är 500 SEK.")]
    [InlineData("That was 3000 yen and 40 dólares.", "That was ¥3,000 and $40.")]
    [InlineData("220 euros, then another 60.", "€220, then another €60.")]
    [InlineData("A tenner, then 2 grand.", "£10, then $2,000.")]
    [InlineData("Run echo dollar one with R2-D2.", "Run echo $1 with R2-D2.")]
    [InlineData("That's twenty percent off 50.", "That's 20% off 50.")]
    [InlineData("Back up /exports/5mEUR tonight.", "Please back up /exports/5mEUR tonight.")]
    [InlineData("Create 2 computer-aided design drawings.", "Create 2 CAD drawings.")]
    [InlineData("Budget 5mUSD.", "Budget 5mUSD$.")]
    public async Task ASignForMoneyThatWasSaidStays(string said, string wrote) =>
        Assert.Equal(wrote, await PolishedAsync(said, wrote, "en"));

    [Fact]
    public async Task ALanguageOutsideTheListIsLeftAlone() =>
        Assert.Equal("Stojí to 18 Kč denně.", await PolishedAsync("Stojí to 18 denně.", "Stojí to 18 Kč denně.", "cs"));

    private static async Task<string> PolishedAsync(string said, string wrote, string? language)
    {
        var executor = new PolishExecutor(new NoAdmission(), new NoEffects(), () => []);
        var outcome = await executor.TryPolishGuardedAsync(
            new PolishSetup(new Writes(wrote), UsesLocalRuntime: false, RuntimeResourceKind.Cpu),
            new ProcessedText(DictationSessionId.Create(), said),
            language,
            CancellationToken.None);
        return outcome.Text;
    }

    private sealed class Writes(string text) : IPolishProvider
    {
        public string ProviderId => "openai";

        public Task<PolishResult> TryPolishAsync(PolishRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PolishResult(request.Input with { Text = text }, PolishAttemptStatus.Polished));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoAdmission : IRuntimeResourceAdmission
    {
        public Task<RuntimeResourceAcquireResult> AcquireAsync(
            RuntimeResourceKind resource,
            RuntimeWorkloadKind workload,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("No local runtime here.");
    }

    private sealed class NoEffects : IPolishAttemptEffects
    {
        public void RecordPolishStarted(string providerId) { }

        public void RecordPolishFinished(string providerId, PolishResult result, bool usedLocalRuntime, long elapsedMilliseconds) { }
    }
}
