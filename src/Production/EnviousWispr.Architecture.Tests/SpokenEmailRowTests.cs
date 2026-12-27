using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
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

        var held = InverseTextNormalizer.FullNameAddresses(
            Said, shielded, new Lazy<HashSet<string>?>(() => null), SavedEmailAddresses.None);

        // No later rule can read the surname, and it goes back where it was.
        Assert.DoesNotContain("Smith", held, StringComparison.Ordinal);
        Assert.Equal(Said, held.Replace("\uE0000\uE001", shielded.Single(), StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutTheWordListOnlyACueJoinsOneWord()
    {
        var none = new Lazy<HashSet<string>?>(() => null);

        Assert.Equal(" and priya at example.com ", InverseTextNormalizer.JoinedAddresses(" and priya at example.com ", none, SavedEmailAddresses.None));
        Assert.Equal(
            " my email is priya@example.com ",
            InverseTextNormalizer.JoinedAddresses(" my email is priya at example.com ", none, SavedEmailAddresses.None));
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

    // What the user saved in their Dictionary. Pack words and words that are not one address never count.
    private static readonly IReadOnlySet<string> Saved = SavedEmailAddresses.FromWords(
    [
        new CustomWordEntry("lucia", "Lucia@example.com"),
        new CustomWordEntry("support", "support@example.com"),
        new CustomWordEntry("perez", "perez@gmail.com"),
        new CustomWordEntry("pena", "lucia@pena.com"),
        new CustomWordEntry("muller", "muller@example.com"),
        new CustomWordEntry("walnut", "walnut@example.com"),
        new CustomWordEntry("y rose", "rose at example.com"),
        new CustomWordEntry("escribe", "escribe@example.com"),
        new CustomWordEntry("digita", "digita@example.com"),
        // Two addresses that fit one dictation.
        new CustomWordEntry("alex one", "alex@sales.example.com"),
        new CustomWordEntry("alex two", "alex.sales@example.com"),
        new CustomWordEntry(["mail"], "mail lena@example.com"),
        new CustomWordEntry(["pack"], "pack@example.com", origin: CustomWordOrigin.Pack),
    ]);

    [Fact]
    public void ASavedAddressIsWrittenWhereItWasSaid()
    {
        Assert.Equal(11, Saved.Count);
        var english = new[]
        {
            ("Ask lucia.example.com", "Ask lucia@example.com"),
            ("Ask lucia-example.com", "Ask lucia@example.com"),
            ("Open support.example.com", "Open support.example.com"),
            ("Send an email to support.example.com", "Send an email to support@example.com"),
            ("Write to Juan P\u00e9rez.gmail.com", "Write to Juan P\u00e9rez.gmail.com"),
            ("and walnut at example.com", "and walnut@example.com"),
            // The end of a longer mailbox.
            ("john dash walnut at example.com", "john dash walnut at example.com"),
            ("My email is 12 walnut at example.com", "My email is 12 walnut at example.com"),
            ("Write to alex.sales.example.com", "Write to alex.sales.example.com"),
        };
        var others = new[]
        {
            ("Pregunta a luc\u00eda.example.com", "Pregunta a lucia@example.com"),
            ("Pregunta a luc\u00eda.pe\u00f1a.com", "Pregunta a lucia@pena.com"),
            ("y rose at example.com", "y rose@example.com"),
            ("Escribe arroba example.com", "Escribe@example.com"),
            ("Escribe arroba example punto com", "Escribe@example.com"),
            ("Digita chiocciolaexample.com", "Digita@example.com"),
        };
        var german = new LanguageRuleSet("de");

        Assert.All(english, row => Assert.Equal(row.Item2, InverseTextNormalizer.Normalize(row.Item1, false, false, true, out _, Saved)));
        Assert.All(others, row => Assert.Equal(row.Item2, InverseTextNormalizer.NormalizeLanguageNeutral(row.Item1, Saved)));
        // Only part of what was said.
        Assert.DoesNotContain("team-escribe@", InverseTextNormalizer.NormalizeLanguageNeutral("team-escribe arroba example punto com", Saved), StringComparison.Ordinal);
        Assert.DoesNotContain("@example.com-test", InverseTextNormalizer.NormalizeLanguageNeutral("escribe arroba example punto com-test", Saved), StringComparison.Ordinal);
        Assert.Equal("Frag muller@example.com", InverseTextNormalizer.Normalize("Frag m\u00fcller.example.com", german, Saved));
        // Without the saved words the same text stays.
        Assert.All(others, row => Assert.Equal(row.Item1, InverseTextNormalizer.NormalizeLanguageNeutral(row.Item1)));
    }

    [Theory]
    [InlineData("john.smith@gmail.com", "john.smith@gmail.com")]
    [InlineData("John_Smith@gmail.com", "john_smith@gmail.com")]
    [InlineData("john.smith@example.com", "johnsmith@gmail.com")] // another host
    [InlineData("jsmith@gmail.com", "johnsmith@gmail.com")] // can be another person
    [InlineData("john.smith@gmail.com john_smith@gmail.com", "johnsmith@gmail.com")] // two fit
    public void ASavedAddressWithTheSameLettersWins(string saved, string written)
    {
        var set = SavedEmailAddresses.FromWords(saved.Split(' ').Select(address => new CustomWordEntry("x" + address, address)));

        Assert.Equal(
            "My email is " + written,
            InverseTextNormalizer.Normalize("My email is John Smith at gmail.com", false, false, true, out _, set));
        Assert.Equal(
            "Escribe a " + written,
            InverseTextNormalizer.NormalizeLanguageNeutral("Escribe a John Smith arroba gmail.com", set));
    }

    [Fact]
    public void ASavedAddressAloneDecidesAtAnyHost()
    {
        var german = new LanguageRuleSet("de");
        var both = SavedEmailAddresses.FromWords(
        [
            new CustomWordEntry("one", "muller@example.com"),
            new CustomWordEntry("two", "mueller@example.com"),
            new CustomWordEntry("three", "dev-test@example.com"),
        ]);

        // Two saved spellings of one German name say nothing about which was meant.
        Assert.Equal("Frag m\u00fcller.example.com", InverseTextNormalizer.Normalize("Frag m\u00fcller.example.com", german, both));
        // A page name of a mail service is an ordinary mailbox at any other host.
        Assert.Equal("Ask dev-test@example.com", InverseTextNormalizer.Normalize("Ask dev-test.example.com", false, false, true, out _, both));
    }

    // The whole clean-up, as the app runs it: the saved address counts only while the Dictionary is on.
    [Theory]
    [InlineData(true, "My email is john.smith@gmail.com")]
    [InlineData(false, "My email is johnsmith@gmail.com")]
    public async Task TheSavedAddressCountsOnlyWhileTheDictionaryIsOn(bool dictionaryOn, string expected)
    {
        var result = await PatientPipeline.Create().ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "My email is John Smith at gmail.com", "test", DetectedLanguage: "en"),
            [new CustomWordEntry([], "john.smith@gmail.com")],
            new DeterministicTextOptions(dictionaryOn, false, false, false)));

        Assert.Equal(expected, result.DeterministicText);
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
