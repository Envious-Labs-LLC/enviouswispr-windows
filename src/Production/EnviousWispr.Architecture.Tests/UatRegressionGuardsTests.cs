using System.Text.RegularExpressions;
using System.Xml.Linq;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Regression guards covering issues found during live interactive UAT:
/// non-cloud credential checks, indirect Brand resource keys, proportional top-tab allocation,
/// centralized single ContentDialog gating, and unique UIA control names in Settings.
/// </summary>
public sealed class UatRegressionGuardsTests
{
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData(PolishProvider.None)]
    [InlineData(PolishProvider.EgOne)]
    [InlineData(PolishProvider.Ollama)]
    public void ProviderSettingsPresenterKeyStatusGuardsNonCloudProviders(PolishProvider provider)
    {
        var strictKeys = new StrictByokKeyStore();
        var presenter = new ProviderSettingsPresenter(strictKeys, new StubModelSource());

        var status = presenter.KeyStatus(provider);

        Assert.Equal(ApiKeyReadStatus.Missing, status);
        Assert.Equal(0, strictKeys.GetStatusCalls);
    }

    [Fact]
    public void ProviderSettingsPresenterKeyStatusDelegatesForCloudProviders()
    {
        var strictKeys = new StrictByokKeyStore();
        strictKeys.Stored[PolishProvider.Anthropic] = "sk-ant-test";
        var presenter = new ProviderSettingsPresenter(strictKeys, new StubModelSource());

        Assert.Equal(ApiKeyReadStatus.Found, presenter.KeyStatus(PolishProvider.Anthropic));
        Assert.Equal(ApiKeyReadStatus.Missing, presenter.KeyStatus(PolishProvider.OpenAI));
        Assert.Equal(ApiKeyReadStatus.Missing, presenter.KeyStatus(PolishProvider.Gemini));
        Assert.Equal(3, strictKeys.GetStatusCalls);
    }

    [Fact]
    public void AllBrandResourceLiteralsInAppCSharpExistInAppXaml()
    {
        var appDir = AppXamlSources.AppDirectory(RepositoryRoot());
        var definedKeys = EnumerateProjectFiles(appDir, "*.xaml")
            .SelectMany(path => XDocument.Load(path).Descendants())
            .Select(element => (string?)element.Attribute(XName.Get("Key", XamlNamespace)))
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToHashSet(StringComparer.Ordinal);

        var directRegex = new Regex(@"Resources\[""(?<key>[^""]+)""\]", RegexOptions.Compiled);
        var brandLiteralRegex = new Regex(
            @"""(?<key>Brand[A-Za-z0-9]+(?:Style|Brush|Template|Padding|Width|Height|Radius|Spacing|Size|Inset))""",
            RegexOptions.Compiled);

        var missing = new List<string>();
        foreach (var file in EnumerateProjectFiles(appDir, "*.cs"))
        {
            var content = File.ReadAllText(file);
            var relative = Path.GetRelativePath(appDir, file);
            foreach (Match match in directRegex.Matches(content))
            {
                var key = match.Groups["key"].Value;
                if (!definedKeys.Contains(key))
                {
                    missing.Add($"{relative}: Resources[\"{key}\"]");
                }
            }

            foreach (Match match in brandLiteralRegex.Matches(content))
            {
                var key = match.Groups["key"].Value;
                if (!definedKeys.Contains(key))
                {
                    missing.Add($"{relative}: \"{key}\"");
                }
            }
        }

        Assert.Empty(missing);
    }

    [Fact]
    public void AWrappedTabStripTakesAnotherRowBeforeItCutsALabel()
    {
        double[] fits = [110, 100, 90, 110, 80, 120];
        double[] oneLongLabel = [110, 100, 90, 110, 80, 170];

        Assert.Equal(3, TabStripLayoutCalculator.ColumnsWhenWrapped(400d, fits));
        Assert.Equal(2, TabStripLayoutCalculator.ColumnsWhenWrapped(400d, oneLongLabel));
        Assert.Equal(1, TabStripLayoutCalculator.ColumnsWhenWrapped(150d, oneLongLabel));
        Assert.Equal(3, TabStripLayoutCalculator.ColumnsWhenWrapped(0d, oneLongLabel));
    }

    [Fact]
    public void AOneRowTabStripWidensTheTabsWithLongWordsBeforeItCutsOne()
    {
        double[] byLength = [10, 10, 20];

        // Every label fits its share: the shares by length stand.
        Assert.Equal(byLength, TabStripLayoutCalculator.SingleRowWeights(400d, byLength, [100, 90, 200])!);
        // One label is wider than its share but the row has room: columns follow the words.
        Assert.Equal([150d, 90d, 150d], TabStripLayoutCalculator.SingleRowWeights(400d, byLength, [150, 90, 150])!);
        // No room for all of them on one row.
        Assert.Null(TabStripLayoutCalculator.SingleRowWeights(400d, byLength, [180, 90, 180]));
        Assert.Equal(byLength, TabStripLayoutCalculator.SingleRowWeights(0d, byLength, [180, 90, 180])!);
    }

    [Fact]
    public void TabStripLayoutCalculatorAllocatesProportionalWidthsAndWrapsCleanly()
    {
        var appTabLabels = new[] { "Appearance", "Permissions", "Privacy", "Backup", "Updates & Licenses" };
        var appWeights = TabStripLayoutCalculator.ComputeSingleRowStarWeights(appTabLabels);
        Assert.Equal(appTabLabels.Length, appWeights.Length);
        Assert.True(appWeights[4] > appWeights[3], "Expected 'Updates & Licenses' to receive more width than 'Backup'.");
        var updatesWidthAtDefaultShell = (appWeights[4] / appWeights.Sum()) * 695d;
        Assert.True(
            updatesWidthAtDefaultShell >= 190d,
            $"Expected 'Updates & Licenses' width >= 190 DIP at 695 DIP strip width, got {updatesWidthAtDefaultShell:F1}.");

        var dictationWeights = TabStripLayoutCalculator.ComputeSingleRowStarWeights(
            ["Engine", "Microphone", "Live Preview", "Recording Pill", "Sounds", "Clipboard"]);
        Assert.True(dictationWeights[3] > dictationWeights[0]);
        Assert.All(dictationWeights, w => Assert.True(w >= 10d));

        var dictionaryWeights = TabStripLayoutCalculator.ComputeSingleRowStarWeights(
            ["Your Words", "Vocabulary Packs", "Learn from...", "Quick Add"]);
        Assert.True(dictionaryWeights[1] > dictionaryWeights[3]);
        Assert.All(dictionaryWeights, w => Assert.True(w >= 10d));

        var meetingsWeights = TabStripLayoutCalculator.ComputeSingleRowStarWeights(
            ["General", "Models", "Summaries", "Call Apps", "Permissions"]);
        Assert.True(meetingsWeights[4] > meetingsWeights[0]);
        Assert.All(meetingsWeights, w => Assert.True(w >= 10d));

        Assert.True(TabStripLayoutCalculator.ShouldWrapTwoRows(679d, 5));
        Assert.False(TabStripLayoutCalculator.ShouldWrapTwoRows(680d, 5));
        Assert.False(TabStripLayoutCalculator.ShouldWrapTwoRows(500d, 3));
        Assert.False(TabStripLayoutCalculator.ShouldWrapTwoRows(0d, 5));
    }

    [Fact]
    public void AllContentDialogsRouteThroughTryShowContentDialogAsync()
    {
        var appDir = AppXamlSources.AppDirectory(RepositoryRoot());
        var directCalls = new List<string>();
        foreach (var file in EnumerateProjectFiles(appDir, "*.cs"))
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file).GetCompilationUnitRoot();
            var relative = Path.GetRelativePath(appDir, file);
            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression is not MemberAccessExpressionSyntax member ||
                    member.Name.Identifier.ValueText != "ShowAsync")
                {
                    continue;
                }

                if (member.Expression.ToString() == "SpokenPunctuationConfigureDialog")
                {
                    continue;
                }

                var containingMethod = invocation.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
                if (string.Equals(relative, "MainWindow.ChromeAndFeedback.cs", StringComparison.Ordinal) &&
                    string.Equals(containingMethod, "TryShowContentDialogAsync", StringComparison.Ordinal))
                {
                    continue;
                }

                var line = invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                directCalls.Add($"{relative}:{line} ({invocation})");
            }
        }

        Assert.Empty(directCalls);

        var chromeCode = File.ReadAllText(Path.Combine(appDir, "MainWindow.ChromeAndFeedback.cs"));
        Assert.Contains("catch (COMException)", chromeCode, StringComparison.Ordinal);
        Assert.Contains("_isContentDialogOpen", chromeCode, StringComparison.Ordinal);
        // The same one method dresses them, so no dialog can miss the brand look (#505).
        Assert.Contains("BrandDialog.Apply(dialog", chromeCode, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsPageViewHasNoUiaNameCollisionsWithVisibleLabels()
    {
        var pagesDir = Path.Combine(AppXamlSources.AppDirectory(RepositoryRoot()), "Pages");
        var document = XDocument.Load(Path.Combine(pagesDir, "SettingsPageView.xaml"));
        foreach (var sectionPath in Directory.EnumerateFiles(Path.Combine(pagesDir, "Settings"), "*.xaml", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal))
        {
            var sectionDoc = XDocument.Load(sectionPath);
            if (sectionDoc.Root is not null)
            {
                document.Root!.Add(sectionDoc.Root);
            }
        }

        var visibleLabelTexts = document.Descendants()
            .Where(element => element.Name.LocalName == "TextBlock")
            .Where(element => !string.Equals(
                (string?)element.Attribute("AutomationProperties.AccessibilityView"),
                "Raw",
                StringComparison.Ordinal))
            .Select(element => (string?)element.Attribute("Text"))
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToHashSet(StringComparer.Ordinal);

        string[] interactiveTypes =
        [
            "Button",
            "ToggleSwitch",
            "ComboBox",
            "TextBox",
            "NumberBox",
            "Slider",
            "RadioButton",
        ];

        var collisions = new List<string>();
        foreach (var control in document.Descendants().Where(el => interactiveTypes.Contains(el.Name.LocalName)))
        {
            var uiaName = (string?)control.Attribute("AutomationProperties.Name");
            if (!string.IsNullOrWhiteSpace(uiaName) && visibleLabelTexts.Contains(uiaName))
            {
                var xName = (string?)control.Attribute(XName.Get("Name", XamlNamespace)) ?? "<unnamed>";
                collisions.Add($"{control.Name.LocalName} ({xName}) shares AutomationProperties.Name=\"{uiaName}\" with non-Raw TextBlock");
            }
        }

        Assert.Empty(collisions);
    }

    [Fact]
    public void AllTopTabButtonsDeclareAccessibleNameAndHideInnerLabelText()
    {
        var pagesDir = Path.Combine(AppXamlSources.AppDirectory(RepositoryRoot()), "Pages");
        string[] xamlFiles =
        [
            Path.Combine(pagesDir, "SettingsPageView.xaml"),
            Path.Combine(pagesDir, "DictionaryPageView.xaml"),
            Path.Combine(pagesDir, "MeetingsPageView.xaml"),
        ];

        var tabButtons = xamlFiles
            .SelectMany(path => XDocument.Load(path).Descendants())
            .Where(element => element.Name.LocalName == "Button")
            .Where(element =>
            {
                var style = (string?)element.Attribute("Style") ?? string.Empty;
                return style.Contains("BrandTopTabButtonStyle", StringComparison.Ordinal) ||
                    style.Contains("BrandTopTabActiveButtonStyle", StringComparison.Ordinal);
            })
            .ToArray();

        Assert.Equal(22, tabButtons.Length);

        foreach (var button in tabButtons)
        {
            var xName = (string?)button.Attribute(XName.Get("Name", XamlNamespace)) ?? "<unnamed>";
            var labelText = button.Descendants()
                .Where(el => el.Name.LocalName == "TextBlock")
                .Select(el => (string?)el.Attribute("Text"))
                .SingleOrDefault(text => !string.IsNullOrWhiteSpace(text));

            Assert.False(string.IsNullOrWhiteSpace(labelText), $"Top-tab button {xName} must contain a label TextBlock.");
            const string Lookup = "{l:T Text='";
            Assert.Equal(
                labelText!.StartsWith(Lookup, StringComparison.Ordinal)
                    ? $"{Lookup}{labelText[Lookup.Length..^2]} tab'}}"
                    : $"{labelText} tab",
                (string?)button.Attribute("AutomationProperties.Name"));

            foreach (var inner in button.Descendants().Where(el => el.Name.LocalName is "FontIcon" or "TextBlock"))
            {
                Assert.Equal(
                    "Raw",
                    (string?)inner.Attribute("AutomationProperties.AccessibilityView"));
            }
        }
    }

    private static IEnumerable<string> EnumerateProjectFiles(string rootDir, string searchPattern) =>
        Directory.EnumerateFiles(rootDir, searchPattern, SearchOption.AllDirectories)
            .Where(path =>
            {
                var rel = Path.GetRelativePath(rootDir, path);
                var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return !parts.Contains("obj", StringComparer.OrdinalIgnoreCase) &&
                    !parts.Contains("bin", StringComparer.OrdinalIgnoreCase);
            })
            .Order(StringComparer.Ordinal);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
            !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    private sealed class StrictByokKeyStore : IApiKeyStore
    {
        public Dictionary<PolishProvider, string> Stored { get; } = [];

        public int GetStatusCalls { get; private set; }

        public ApiKeyReadResult Read(PolishProvider provider)
        {
            if (!ProviderSettingsPresenter.IsCloudProvider(provider))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(provider),
                    provider,
                    "Only direct BYOK cloud polish providers have API-key credentials.");
            }

            GetStatusCalls++;
            return Stored.TryGetValue(provider, out var value)
                ? ApiKeyReadResult.Found(value)
                : ApiKeyReadResult.Missing;
        }

        public void Store(PolishProvider provider, string value)
        {
            if (!ProviderSettingsPresenter.IsCloudProvider(provider))
            {
                throw new ArgumentOutOfRangeException(nameof(provider), provider, null);
            }

            Stored[provider] = value;
        }

        public void Delete(PolishProvider provider)
        {
            if (!ProviderSettingsPresenter.IsCloudProvider(provider))
            {
                throw new ArgumentOutOfRangeException(nameof(provider), provider, null);
            }

            Stored.Remove(provider);
        }
    }

    private sealed class StubModelSource : IPolishModelSource
    {
        public string? RecommendedModel(PolishProvider provider) => null;

        public bool ModelIdBelongsTo(string? modelId, PolishProvider provider) => false;

        public Task<PolishModelDiscovery> DiscoverAsync(
            PolishProvider provider,
            string? ollamaEndpoint,
            CancellationToken cancellationToken) =>
            Task.FromResult(new PolishModelDiscovery(PolishModelDiscoveryStatus.Ready, []));
    }
}
