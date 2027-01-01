using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Every sentence the app asks to translate has German, French and Spanish (#834).</summary>
/// <remarks>
/// A missing row shows as English on an otherwise German screen, which nobody sees in an English test run.
/// The sentences are read from the source, in both build flavours, and compared with the tables that ship.
/// </remarks>
public sealed partial class LocalizationTableTests
{
    private const string XamlNamespace = "using:EnviousWispr.App.Localization";
    private static readonly string[] Languages = ["de", "es", "fr"];

    /// <summary>One place the source asks for a sentence. <c>Other</c> is set for a singular: its plural.</summary>
    private sealed record Use(string English, string Context, string Where, string? Other = null, int? Values = null);

    [Fact]
    public void EverySentenceTheAppAsksForHasThreeTranslationsAndNoRowIsLeftOver()
    {
        var root = Path.Combine(RepositoryRoot(), "src", "Production");
        var uses = new List<Use>();
        var problems = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Split('/').Any(part => part is "obj" or "bin" or "EnviousWispr.Architecture.Tests")
                || relative == "EnviousWispr.App/Localization/TExtension.cs")
            {
                continue;
            }

            if (file.EndsWith(".cs", StringComparison.Ordinal))
            {
                FromCSharp(File.ReadAllText(file), relative, uses, problems);
            }
            else if (file.EndsWith(".xaml", StringComparison.Ordinal))
            {
                FromXaml(File.ReadAllText(file), relative, uses, problems);
            }
        }

        // The settings search keeps its entries in English and looks each one up at search time, so it asks for
        // every word it shows or matches on.
        foreach (var entry in SettingsSearchCatalog.Entries)
        {
            var asked = new[] { entry.DisplayName, entry.SectionTitle, entry.Keywords }
                .Concat(entry.EnumerateFallbackSteps().Select(step => step.RevealHint))
                .Append(entry.TargetRevealHint);
            uses.AddRange(asked.OfType<string>().Select(english => new Use(english, "", $"search entry {entry.Id}")));
        }

        // The language names are looked up by the list's own entries, so LanguageScreenNamesTests holds that table.
        problems.AddRange(Problems(uses, LocCatalog.EmbeddedTables().Where(table => table.Name != "languagenames.json").ToArray()));

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Order(StringComparer.Ordinal)));
        // The scan must be finding sentences in both kinds of file, or the line above proves nothing.
        Assert.Contains(uses, use => use.Where.Contains(".xaml", StringComparison.Ordinal));
        Assert.Contains(uses, use => use.Where.Contains(".cs:", StringComparison.Ordinal));
    }

    // The test above only reads what is asked for through Loc. A What's New entry written as a plain string would
    // pass it and stay English, and a release adds entries, so here every word of that list must be asked for.
    [Fact]
    public void EveryWhatsNewLineIsAskedForInTheAppsLanguage()
    {
        var file = Path.Combine(RepositoryRoot(), "src", "Production", "EnviousWispr.Presentation", "WhatsNewPresentation.cs");
        var raw = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot()
            .DescendantNodes().OfType<LiteralExpressionSyntax>()
            .Where(literal => literal.IsKind(SyntaxKind.StringLiteralExpression))
            .Where(literal => !literal.Ancestors().OfType<InvocationExpressionSyntax>()
                .Any(call => call.Expression.ToString() is "Loc.T" or "Loc.Format"))
            .Where(literal => !literal.Ancestors().OfType<FieldDeclarationSyntax>()
                .Any(field => field.Modifiers.Any(SyntaxKind.ConstKeyword)))
            .Select(literal => literal.Token.ValueText)
            // An entry's id and its icon are not words.
            .Where(text => text.Length > 1 && !text.All(c => c == '-' || char.IsAsciiDigit(c) || char.IsAsciiLetterLower(c)))
            .ToArray();

        Assert.True(raw.Length == 0, "Wrap these in Loc.T and add their rows: " + string.Join(" | ", raw));
    }

    // Two marks in a row are a slip from editing a translation by hand. An abbreviation may end before a comma.
    [Fact]
    public void NoTranslationHasTwoPunctuationMarksInARow()
    {
        var found = new List<string>();
        foreach (var (name, json) in LocCatalog.EmbeddedTables())
        {
            using var document = JsonDocument.Parse(json);
            foreach (var row in document.RootElement.EnumerateArray())
            {
                foreach (var language in Languages)
                {
                    var text = row.GetProperty(language).GetString() ?? "";
                    if (TwoMarks().IsMatch(Abbreviation().Replace(text, "")))
                    {
                        found.Add($"{name} {language}: {text}");
                    }
                }
            }
        }

        Assert.True(found.Count == 0, string.Join(Environment.NewLine, found));
        Assert.Matches(TwoMarks(), Abbreviation().Replace("Aufnahmen,; danach", ""));
        Assert.DoesNotMatch(TwoMarks(), Abbreviation().Replace("(p. ej., envy)", ""));
    }

    [GeneratedRegex("[,;:.!?][,;:.!?]", RegexOptions.None, 1000)]
    private static partial Regex TwoMarks();

    [GeneratedRegex("\\b(ej|ex|etc|usw|bzw)\\.(?=,)", RegexOptions.None, 1000)]
    private static partial Regex Abbreviation();

    private const string Row =
        """{"en": "Theme", "de": "Design", "es": "Tema", "fr": "Thème"}""";

    [Theory]
    [InlineData("""Loc.T("Theme");""", "", "")]
    [InlineData("""var a = Loc.T("Th" + "eme");""", "", "")]
    [InlineData("""Loc.T("Theme"); Loc.T("Language");""", "", "no row for")]
    [InlineData("", "", "never asked for")]
    [InlineData("""Loc.T($"Theme {name}");""", "", "takes a literal")]
    [InlineData("""Loc.T(title);""", "", "takes a literal")]
    [InlineData("#if ENVIOUSWISPR_UNPACKAGED\nLoc.T(\"Theme\");\nLoc.T(\"Installed\");\n#endif", "", "no row for")]
    [InlineData("""Loc.T("Theme");""", """<Page xmlns:x="using:EnviousWispr.App.Localization" Tag="{x:T Text='Font'}" />""", "no row for")]
    [InlineData("""Loc.T("Theme");""", """<Page xmlns:x="using:EnviousWispr.App.Localization"><x:T Text="Don't" /></Page>""", "no row for")]
    [InlineData("""Loc.T("Theme");""", """<Page xmlns:x="using:EnviousWispr.App.Localization" Tag="{x:T Text=Font}" />""", "cannot be read")]
    public void TheCheckSeesWhatIsMissing(string code, string xaml, string expected)
    {
        var uses = new List<Use>();
        var problems = new List<string>();
        FromCSharp(code, "sample.cs", uses, problems);
        if (xaml.Length > 0)
        {
            FromXaml(xaml, "sample.xaml", uses, problems);
        }

        problems.AddRange(Problems(uses, [("sample.json", $"[{Row}]")]));

        if (expected.Length == 0)
        {
            Assert.Empty(problems);
        }
        else
        {
            Assert.Contains(problems, problem => problem.Contains(expected, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("""{"en": "Sent to {0}", "de": "An {0}", "es": "A {0}", "fr": "À {0}"}""", "")]
    [InlineData("""{"en": "Sent to {0}", "de": "Gesendet", "es": "A {0}", "fr": "À {0}"}""", "placeholders")]
    [InlineData("""{"en": "Sent to {0}", "de": "An {1}", "es": "A {0}", "fr": "À {0}"}""", "placeholders")]
    [InlineData("""{"en": "Sent to {0}", "de": "", "es": "A {0}", "fr": "À {0}"}""", "has no de")]
    [InlineData("""{"en": "Sent to {0}", "de": "An {0}", "es": "A {0}"}""", "has no fr")]
    [InlineData("""{"en": "Sent to {0}", "nl": "Aan {0}", "de": "An {0}", "es": "A {0}", "fr": "À {0}"}""", "unknown field")]
    [InlineData("""{"en": "Sent to {0}", "de": "An {0} }", "es": "A {0}", "fr": "À {0}"}""", "cannot be filled")]
    [InlineData("""{"en": "Sent to {0}", "de": "An {0} – fertig", "es": "A {0}", "fr": "À {0}"}""", "a dash")]
    [InlineData("""{"en": "Sent to {0}", "de": "An {0}", "es": "A {0} desde el Mac", "fr": "À {0}"}""", "Mac")]
    [InlineData("""{"en": "Sent to {0}", "de": "An {0}", "es": "A {0}", "fr": "Envoyé à {0} !"}""", "French spacing")]
    [InlineData("""{"en": "Sent to {0}", "de": "An {0}", "es": "A {0}", "fr": "« {0} »"}""", "French spacing")]
    [InlineData("""{"en": "Sent to {0}", "de": "An {0}", "es": "A {0}", "fr": "«\\u00a0{0} ?»"}""", "French spacing")]
    [InlineData("""{"en": "Sent to {0}", "de": "An {0}", "es": "A {0}", "fr": "{0}\\u00a0: «\\u00a0https://example.com»"}""", "French spacing")]
    [InlineData("""{"en": "Sent to {0}", "de": "An {0}", "es": "A {0}", "fr": "L'envoi à {0}"}""", "straight apostrophe")]
    [InlineData("""{"en": "Sent to {0}", "de": "An {0}", "es": "A {0}", "fr": "Envoyé à {0}\u00a0: 12:30, https://example.com"}""", "")]
    public void TheCheckSeesAWrongRow(string row, string expected)
    {
        var uses = new List<Use> { new("Sent to {0}", "", "sample.cs:1", Values: 1) };

        var problems = Problems(uses, [("sample.json", $"[{row}]")]);

        if (expected.Length == 0)
        {
            Assert.Empty(problems);
        }
        else
        {
            Assert.Contains(problems, problem => problem.Contains(expected, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("Eine Datei", "Un archivo", "{0} fichier", "")]
    [InlineData("Eine Datei", "Un archivo", "Un fichier", "French says the singular for 0")]
    public void AFrenchSingularKeepsItsNumber(string german, string spanish, string french, string expected)
    {
        var uses = new List<Use>();
        var problems = new List<string>();
        FromCSharp("""Loc.Plural(count, "{0} file", "{0} files");""", "sample.cs", uses, problems);
        var table = $$"""
            [{"en": "{0} file", "de": "{{german}}", "es": "{{spanish}}", "fr": "{{french}}"},
             {"en": "{0} files", "de": "{0} Dateien", "es": "{0} archivos", "fr": "{0} fichiers"}]
            """;

        problems.AddRange(Problems(uses, [("sample.json", table)]));

        if (expected.Length == 0)
        {
            Assert.Empty(problems);
        }
        else
        {
            Assert.Contains(problems, problem => problem.Contains(expected, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void TheCheckSeesTheSameSentenceInTwoTables()
    {
        var uses = new List<Use> { new("Theme", "", "sample.cs:1") };

        var problems = Problems(uses, [("one.json", $"[{Row}]"), ("two.json", $"[{Row}]")]);

        Assert.Contains(problems, problem => problem.Contains("twice", StringComparison.Ordinal));
    }

    private static void FromCSharp(string code, string path, List<Use> uses, List<string> problems)
    {
        // Both build flavours: a sentence inside #if is a sentence somebody reads in one of the two.
        foreach (var symbols in new[] { Array.Empty<string>(), ["ENVIOUSWISPR_UNPACKAGED", "DEBUG"] })
        {
            var tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(preprocessorSymbols: symbols));
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.Expression is not MemberAccessExpressionSyntax member
                    || member.Expression.ToString().Split('.')[^1] != "Loc"
                    || member.Name.Identifier.Text is not ("T" or "Format" or "Plural"))
                {
                    continue;
                }

                var arguments = call.ArgumentList.Arguments;
                var where = $"{path}:{tree.GetLineSpan(call.Span).StartLinePosition.Line + 1}";
                var method = member.Name.Identifier.Text;
                var first = method == "Plural" ? 1 : 0;
                var english = arguments.Count > first ? Constant(arguments[first].Expression) : null;
                var second = method == "Plural" && arguments.Count > 2 ? Constant(arguments[2].Expression) : null;
                var context = method == "T" && arguments.Count > 1 ? Constant(arguments[1].Expression) : "";
                if (english is null || context is null || (method == "Plural" && second is null)
                    || arguments.Any(argument => argument.NameColon is not null))
                {
                    problems.Add($"{where}: Loc.{method} takes a literal sentence, in order, so it can be found.");
                    continue;
                }

                if (method == "Plural")
                {
                    uses.Add(new(english, "", where, Other: second, Values: arguments.Count - 2));
                    uses.Add(new(second!, "", where, Values: arguments.Count - 2));
                }
                else
                {
                    uses.Add(new(english, context, where, Values: method == "Format" ? arguments.Count - 1 : null));
                }
            }
        }
    }

    private static string? Constant(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal when literal.Token.Value is string value => value,
        BinaryExpressionSyntax sum when sum.IsKind(SyntaxKind.AddExpression)
            && Constant(sum.Left) is { } left && Constant(sum.Right) is { } right => left + right,
        _ => null,
    };

    private static void FromXaml(string xaml, string path, List<Use> uses, List<string> problems)
    {
        var document = XDocument.Parse(xaml);
        var prefixes = document.Descendants().Attributes()
            .Where(attribute => attribute.IsNamespaceDeclaration && attribute.Value == XamlNamespace)
            .Select(attribute => attribute.Name.LocalName)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var element in document.Descendants())
        {
            if (element.Name == XName.Get("T", XamlNamespace))
            {
                if (element.Attribute("Text") is { } text)
                {
                    uses.Add(new(text.Value, element.Attribute("Context")?.Value ?? "", path));
                }
                else
                {
                    problems.Add($"{path}: an l:T element without Text cannot be read.");
                }
            }

            foreach (var attribute in element.Attributes())
            {
                var value = attribute.Value;
                if (!prefixes.Any(prefix => value.StartsWith($"{{{prefix}:T ", StringComparison.Ordinal)))
                {
                    continue;
                }

                var pairs = ExtensionPair().Matches(value).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
                var rest = ExtensionPair().Replace(value[(value.IndexOf(' ', StringComparison.Ordinal) + 1)..^1], "");
                if (rest.Trim(' ', ',').Length > 0 || !pairs.TryGetValue("Text", out var english))
                {
                    problems.Add($"{path}: '{value}' cannot be read; write Text='...'.");
                    continue;
                }

                uses.Add(new(english, pairs.GetValueOrDefault("Context", ""), path));
            }
        }
    }

    private static List<string> Problems(IReadOnlyList<Use> uses, IReadOnlyList<(string Name, string Json)> tables)
    {
        var problems = new List<string>();
        var rows = new Dictionary<(string, string), Dictionary<string, string>>();
        foreach (var (name, json) in tables)
        {
            using var document = JsonDocument.Parse(json);
            foreach (var element in document.RootElement.EnumerateArray())
            {
                var row = element.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
                var key = (row.GetValueOrDefault("en", ""), row.GetValueOrDefault("context", ""));
                if (row.Keys.Any(field => field is not ("en" or "context" or "de" or "es" or "fr")))
                {
                    problems.Add($"{name}: unknown field in the row for '{key.Item1}'.");
                }

                if (!rows.TryAdd(key, row))
                {
                    problems.Add($"{name}: '{key.Item1}' has a row twice.");
                }
            }
        }

        var asked = uses.Select(use => (use.English, use.Context)).ToHashSet();
        problems.AddRange(rows.Keys.Where(key => !asked.Contains(key))
            .Select(key => $"'{key.Item1}' has a row but is never asked for."));

        foreach (var use in uses.Distinct())
        {
            if (!rows.TryGetValue((use.English, use.Context), out var row))
            {
                problems.Add($"{use.Where}: no row for '{use.English}'.");
                continue;
            }

            // A singular may spell its number out; it may never invent a value the call does not pass.
            var expected = Placeholders(use.Other ?? use.English);
            if (use.Values is { } values && expected.Any(token => Index(token) >= values))
            {
                problems.Add($"{use.Where}: '{use.English}' names more values than are passed.");
            }

            foreach (var language in Languages)
            {
                var translated = row.GetValueOrDefault(language, "");
                if (string.IsNullOrWhiteSpace(translated))
                {
                    problems.Add($"'{use.English}' has no {language}.");
                    continue;
                }

                if (use.Values is not null && !CanBeFilled(translated))
                {
                    problems.Add($"'{use.English}' in {language} cannot be filled; check its braces.");
                }

                var found = Placeholders(translated);
                var fits = use.Other is null ? found.SetEquals(expected) : found.IsSubsetOf(expected);
                if (!fits)
                {
                    problems.Add($"'{use.English}' in {language} has other placeholders than the English.");
                }
                else if (use.Other is not null && language == "fr" && expected.Contains("{0}") && !found.Contains("{0}"))
                {
                    problems.Add($"'{use.English}': French says the singular for 0 too, so it keeps {{0}}.");
                }
            }
        }

        foreach (var ((english, _), row) in rows)
        {
            problems.AddRange(Writing(english, row));
        }

        return problems;
    }

    /// <summary>What nobody would notice among thousands of rows.</summary>
    private static IEnumerable<string> Writing(string english, Dictionary<string, string> row)
    {
        foreach (var language in Languages)
        {
            var translated = row.GetValueOrDefault(language, "");
            if (translated.Contains('\u2013') || translated.Contains('\u2014'))
            {
                yield return $"'{english}' in {language} has a dash; write two sentences or a comma.";
            }

            // A line copied from macOS can name things this computer does not have.
            foreach (var word in AppleWord().Matches(translated).Select(match => match.Value).Distinct())
            {
                if (!AppleWord().Matches(english).Any(match => match.Value == word))
                {
                    yield return $"'{english}' in {language} says {word}; the English does not.";
                }
            }
        }

        // French: a non-breaking space before : ; ? ! » and after «, and the curved apostrophe.
        var french = NotPunctuation().Replace(row.GetValueOrDefault("fr", ""), "0");
        if (french.Contains('\''))
        {
            yield return $"'{english}' in fr has a straight apostrophe; write ’.";
        }

        if (UnspacedFrench().IsMatch(french))
        {
            yield return $"'{english}' in fr needs the French spacing: U+00A0 before : ; ? ! » and after «.";
        }
    }

    private static bool CanBeFilled(string template)
    {
        try
        {
            System.Text.CompositeFormat.Parse(template);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"\b(?:Mac|macOS|Finder)\b", RegexOptions.None, 1000)]
    private static partial Regex AppleWord();

    // Placeholders, web addresses and clock times carry colons that are not punctuation.
    [GeneratedRegex(@"\{[^{}]*\}|https?://[^\s«»]+|(?<=\d):(?=\d)", RegexOptions.None, 1000)]
    private static partial Regex NotPunctuation();

    [GeneratedRegex(@"(?<!\u00a0)[:;»]|(?<![\u00a0?!])[?!]|«(?!\u00a0)", RegexOptions.None, 1000)]
    private static partial Regex UnspacedFrench();

    private static HashSet<string> Placeholders(string sentence) =>
        Placeholder().Matches(sentence.Replace("{{", "", StringComparison.Ordinal).Replace("}}", "", StringComparison.Ordinal))
            .Select(match => match.Value)
            .ToHashSet(StringComparer.Ordinal);

    private static int Index(string placeholder) =>
        int.Parse(placeholder[1..].Split(',', ':', '}')[0], System.Globalization.CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\{\d+(?:[,:][^{}]*)?\}", RegexOptions.None, 1000)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"(\w+)='([^']*)'", RegexOptions.None, 1000)]
    private static partial Regex ExtensionPair();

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
}
