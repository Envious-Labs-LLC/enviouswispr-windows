using System.Net;
using System.Text.RegularExpressions;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

public sealed partial class FeedbackHelpTests
{
    private static readonly string[] ScreenProjects =
        ["EnviousWispr.App", "EnviousWispr.Core", "EnviousWispr.Presentation", "EnviousWispr.Services"];

    [Theory]
    [InlineData("Paste does not work, the text never appears in the app.", "text-not-pasted")]
    [InlineData("How do I change the recording shortcut key?", "shortcut-not-working")]
    [InlineData("It doesn’t paste into my admin terminal", "paste-into-admin-app")]
    [InlineData("It keeps spelling my name wrong", "wrong-words-and-names")]
    [InlineData("It can't hear me", "microphone-not-working")]
    [InlineData("Windows says it protected my PC, is this a virus?", "windows-protected-your-pc")]
    [InlineData("How do I turn off telemetry?", "turn-off-reports")]
    [InlineData("The app crashed while transcribing a file.", null)]
    [InlineData("Please add a dark theme for the history page.", null)]
    [InlineData("I love this app, thank you!", null)]
    [InlineData("La aplicación no pega el texto.", null)]
    [InlineData("", null)]
    public void AMessageGetsItsAnswerOrNone(string message, string? expected) =>
        Assert.Equal(expected, FeedbackHelpMatcher.Find(message)?.Id);

    [Fact]
    public void AnAnswerIsOfferedOnceAndAFaultInFindingOneNeverHoldsTheMessageBack()
    {
        var offer = new FeedbackHelpOffer();
        const string message = "Paste does not work, the text never appears.";
        Assert.Equal("text-not-pasted", offer.Next(message)?.Id);
        Assert.Null(offer.Next(message));
        Assert.Equal("shortcut-not-working", offer.Next("How do I change the recording shortcut key?")?.Id);

        Assert.Null(new FeedbackHelpOffer(_ => throw new InvalidOperationException()).Next(message));
    }

    // The user sees an answer that names a button which is not there.
    [Fact]
    public void EveryScreenLabelAnAnswerQuotesIsStillOnAScreen()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "EnviousWispr.Windows.slnx")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var screens = string.Join('\n', ScreenProjects
            .SelectMany(project => Directory.EnumerateFiles(
                Path.Combine(root.FullName, "src", "Production", project), "*.*", SearchOption.AllDirectories))
            .Where(path => (path.EndsWith(".xaml", StringComparison.Ordinal) || path.EndsWith(".cs", StringComparison.Ordinal))
                && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.EndsWith("FeedbackHelpCatalog.cs", StringComparison.Ordinal)
                && !path.EndsWith("DictionaryHelpCatalog.cs", StringComparison.Ordinal))
            .Select(path => WebUtility.HtmlDecode(File.ReadAllText(path)).Replace("\\\"", "\"", StringComparison.Ordinal)));

        var missing = FeedbackHelpCatalog.Articles
            .SelectMany(article => QuotedRegex().Matches(article.Answer).Select(match => (article.Id, Label: match.Groups[1].Value)))
            .Where(quoted => !screens.Contains(quoted.Label, StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(missing);
        Assert.All(FeedbackHelpCatalog.Articles.Where(article => article.Link is not null), article =>
            Assert.StartsWith("https://enviouswispr.com/help/windows-", article.Link!.AbsoluteUri, StringComparison.Ordinal));
        Assert.Equal(FeedbackHelpCatalog.Articles.Count, FeedbackHelpCatalog.Articles.Select(article => article.Id).Distinct().Count());
    }

    [GeneratedRegex("\"([^\"]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedRegex();
}
