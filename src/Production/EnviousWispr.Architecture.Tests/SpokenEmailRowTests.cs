using System.Reflection;
using System.Runtime.Loader;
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
    public void TheOtherLanguagesWriteAnAddressOnlyWhereOneWasSaid() =>
        AssertRows("neutral", InverseTextNormalizer.NormalizeLanguageNeutral);

    // German names a website with "auf" or "unter", so there "at" says address.
    [Fact]
    public void GermanWritesAnAddressOnlyWhereOneWasSaid() =>
        AssertRows("neutral-de", said => InverseTextNormalizer.Normalize(said, new LanguageRuleSet("de")));

    [Fact]
    public void EnglishWritesAFullNameAddressOnlyWhereOneWasSaid() =>
        AssertRows("en", said => InverseTextNormalizer.Normalize(said));

    // Some first names are also words that other rules hold back. The address must never lose one.
    [Fact]
    public void EveryListedFirstNameStaysWithItsSurname()
    {
        var names = (HashSet<string>)typeof(InverseTextNormalizer)
            .GetField("FirstNames", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        Assert.True(names.Count > 2_000);
        var lost = names
            .SelectMany(name => new[] { (First: name, Last: "taylor"), (First: char.ToUpperInvariant(name[0]) + name[1..], Last: "Taylor") })
            .Select(pair => InverseTextNormalizer.Normalize($"My email: {pair.First} {pair.Last} at gmail dot com"))
            .Where(written => written["My email: ".Length..].Contains(' ', StringComparison.Ordinal) ||
                !written.EndsWith("taylor@gmail.com", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(lost);
    }

    // A full name left as said has its surname shielded from the later rules. The shield is never seen.
    [Fact]
    public void AShieldedSurnameComesBackUnderEveryLaterRule()
    {
        const string Said = "My email: Al Taylor at gmail dot com, pay five dollars at half past three period";

        var written = InverseTextNormalizer.Normalize(Said, spokenPunctuation: true);
        var withOwnMarks = InverseTextNormalizer.Normalize("\uE000 " + Said + " \uE001");

        Assert.Contains("Al Taylor at gmail.com", written, StringComparison.Ordinal);
        Assert.DoesNotContain('\uE000', written);
        Assert.DoesNotContain('\uE001', written);
        Assert.StartsWith("\uE000 My email: Al Taylor at gmail.com", withOwnMarks, StringComparison.Ordinal);
        Assert.EndsWith("\uE001", withOwnMarks, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutTheWordListAFullNameStaysAsSaid()
    {
        const string Said = " My email is John Smith at gmail dot com ";
        var shielded = new List<string>();

        var held = InverseTextNormalizer.FullNameAddresses(Said, shielded, new Lazy<HashSet<string>?>(() => null));

        // No later rule can read the surname, and it goes back where it was.
        Assert.DoesNotContain("Smith", held, StringComparison.Ordinal);
        Assert.Equal(Said, held.Replace("\uE0000\uE001", shielded.Single(), StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutTheWordListOnlyACueJoinsOneWord()
    {
        var none = new Lazy<HashSet<string>?>(() => null);

        Assert.Equal(" and priya at example.com ", InverseTextNormalizer.JoinedAddresses(" and priya at example.com ", none));
        Assert.Equal(
            " my email is priya@example.com ",
            InverseTextNormalizer.JoinedAddresses(" my email is priya at example.com ", none));
    }

    // The list is 118,000 words: a start-up that reads it makes every user wait for a rule few dictations need.
    [Fact]
    public void WarmingUpDoesNotReadTheWordList()
    {
        var context = new AssemblyLoadContext("cold text rules", isCollectible: true);
        try
        {
            var fresh = context.LoadFromAssemblyPath(typeof(InverseTextNormalizer).Assembly.Location);
            var normalizer = fresh.GetType(typeof(InverseTextNormalizer).FullName!, throwOnError: true)!;
            var list = fresh.GetType("EnviousWispr.PostProcessing.OrdinaryEnglishWords", throwOnError: true)!
                .GetProperty("Shared", BindingFlags.NonPublic | BindingFlags.Static)!;
            bool IsRead() => ((Lazy<HashSet<string>?>)list.GetValue(null)!).IsValueCreated;

            normalizer.GetMethod(nameof(InverseTextNormalizer.Warm))!.Invoke(null, null);
            Assert.False(IsRead());

            normalizer.GetMethod(nameof(InverseTextNormalizer.Normalize), [typeof(string), typeof(bool)])!
                .Invoke(null, ["Zorvan Vostrik at example.com", false]);
            Assert.True(IsRead());
        }
        finally
        {
            context.Unload();
        }
    }

    private static void AssertRows(string route, Func<string, string> write)
    {
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "spoken-email-rows.jsonl"))
            .Select(line => JsonSerializer.Deserialize<Row>(line, JsonSerializerOptions.Web)!)
            .Where(row => row.Route == route)
            .ToArray();

        Assert.NotEmpty(rows);
        var wrong = rows
            .Select(row => (row.Said, Want: row.Written ?? row.Said, Got: write(row.Said)))
            .Where(result => result.Got != result.Want || write(result.Got) != result.Got)
            .Select(result => $"{result.Said} -> {result.Got} (want {result.Want})")
            .ToArray();
        Assert.Empty(wrong);
    }
}
