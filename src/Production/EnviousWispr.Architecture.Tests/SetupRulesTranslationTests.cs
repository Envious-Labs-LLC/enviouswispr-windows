using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Runtime;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Setup's labels and advice come from the rules file, which is written in English (#834).</summary>
/// <remarks>When this fails, a German screen shows an English label on a speech or polish choice.</remarks>
public sealed class SetupRulesTranslationTests
{
    private static readonly Dictionary<string, string> German = new(StringComparer.Ordinal)
    {
        ["Recommended"] = "Empfohlen",
        ["99+ languages"] = "Über 99 Sprachen",
        ["Recommended for {language}"] = "Empfohlen für Hindi",
        ["Doesn't support {language}"] = "Unterstützt Hindi nicht",
        ["Recommended for your PC"] = "Für deinen PC empfohlen",
        ["Lightest local option"] = "Die leichteste lokale Option",
        ["Smaller download"] = "Kleinerer Download",
        ["Even better results"] = "Noch bessere Ergebnisse",
        ["Consider Cloud API polish or skipping local AI polish on this PC."] =
            "Erwäge auf diesem PC die Nachbearbeitung über eine Cloud-API oder verzichte auf die lokale KI-Nachbearbeitung.",
        ["Strong secondary choice for non-English accuracy; uses extra memory on 10 to 12 GB PCs."] =
            "Starke zweite Wahl für Genauigkeit außerhalb des Englischen; braucht auf PCs mit 10 bis 12 GB zusätzlichen Arbeitsspeicher.",
        ["Uses extra memory on 8 to 12 GB PCs."] = "Braucht auf PCs mit 8 bis 12 GB zusätzlichen Arbeitsspeicher.",
    };

    private static readonly LocCatalog Words = LocCatalog.Load("de");

    [Fact]
    public void EverySentenceTheShippedRulesFileShowsHasAnArmInTheRecommender()
    {
        var rules = WindowsSetupRules.LoadEmbeddedStrict();
        var shown = rules.SpeechRules
            .SelectMany(rule => new[] { rule.PrimaryLabel, rule.SecondaryLabel, rule.ParakeetUnavailableReasonTemplate })
            .Concat(rules.PolishRules.SelectMany(rule => new[]
            {
                rule.PrimaryTag, rule.SecondaryTag, rule.UpgradedSecondaryTag, rule.SecondaryAdvisory,
            }))
            .OfType<string>();

        var arms = TranslatedSentences();

        Assert.All(shown, sentence => Assert.True(
            arms.Contains(sentence),
            $"WindowsSetupRecommender does not translate '{sentence}'."));
    }

    [Fact]
    public void EverySpeechSentenceInTheShippedRulesFileIsShownInGerman()
    {
        var rules = WindowsSetupRules.LoadEmbeddedStrict();

        foreach (var rule in rules.SpeechRules)
        {
            var speech = WindowsSetupRecommender
                .Recommend(Pc(memoryGb: 64), rules with { SpeechRules = [rule] }, Words)
                .Speech;

            Assert.Equal(German[rule.PrimaryLabel], speech.PrimaryLabel);
            Assert.Equal(Expected(rule.SecondaryLabel), speech.SecondaryLabel);
            Assert.Equal(Expected(rule.ParakeetUnavailableReasonTemplate), speech.ParakeetUnavailableReason);
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(64)]
    public void EveryPolishSentenceInTheShippedRulesFileIsShownInGerman(double memoryGb)
    {
        var rules = WindowsSetupRules.LoadEmbeddedStrict();

        foreach (var rule in rules.PolishRules)
        {
            var polish = WindowsSetupRecommender
                .Recommend(Pc(memoryGb), rules with { PolishRules = [rule] }, Words)
                .Polish;
            var upgraded = memoryGb == 64 && rule.UpgradedSecondaryCondition is not null;

            Assert.Equal(German[rule.PrimaryTag], polish.PrimaryTag);
            Assert.Equal(Expected(upgraded ? rule.UpgradedSecondaryTag : rule.SecondaryTag), polish.SecondaryTag);
            Assert.Equal(Expected(rule.SecondaryAdvisory), polish.SecondaryAdvisory);
        }
    }

    [Fact]
    public void ASentenceARefreshedFileRewordsIsShownAsItIsWritten()
    {
        var rules = WindowsSetupRules.LoadEmbeddedStrict();
        var reworded = rules.PolishRules[0] with { PrimaryTag = "A new label" };

        var polish = WindowsSetupRecommender
            .Recommend(Pc(memoryGb: 64), rules with { PolishRules = [reworded] }, Words)
            .Polish;

        Assert.Equal("A new label", polish.PrimaryTag);
    }

    /// <summary>The sentences the recommender's switch over the rules file's text has an arm for.</summary>
    private static HashSet<string> TranslatedSentences()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var source = File.ReadAllText(Path.Combine(
            directory.FullName, "src", "Production", "EnviousWispr.Core", "Onboarding", "WindowsSetupRecommender.cs"));

        var method = CSharpSyntaxTree.ParseText(source).GetRoot()
            .DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(node => node.Identifier.Text == "RuleSentence");

        return method.DescendantNodes().OfType<SwitchExpressionArmSyntax>()
            .Select(arm => arm.Pattern)
            .OfType<ConstantPatternSyntax>()
            .Select(pattern => pattern.Expression)
            .OfType<LiteralExpressionSyntax>()
            .Select(literal => literal.Token.ValueText)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string? Expected(string? written) => written is null ? null : German[written];

    private static SetupHardwareSnapshot Pc(double memoryGb) => new(
        InstalledRamGb: memoryGb,
        GpuKind: GpuAccelerationKind.None,
        DedicatedVramGb: null,
        PhysicalCoreCount: 8,
        PerformanceCoreCount: 8,
        Architecture: ProcessorArchitectureKind.X64,
        AvailableDiskGb: 100,
        SelectedLanguageCode: "hi",
        SystemLanguageCode: "en-US");
}
