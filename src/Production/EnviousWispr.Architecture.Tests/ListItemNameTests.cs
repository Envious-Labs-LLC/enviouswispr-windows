using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// A list row with no accessible name of its own is read by its data object's <c>ToString()</c>.
/// A record that does not declare one is then read as its type name and every field.
/// </summary>
/// <remarks>
/// The app project cannot be loaded here (it needs a window), so this reads its source: every place a
/// list, combo box or flyout is filled, the type of what goes in, and whether that type says its own name.
/// A type it cannot determine fails too, so a new list has to be looked at once.
/// </remarks>
public sealed class ListItemNameTests
{
    /// <summary>Lists whose element type is wider than what really goes in, with what really goes in.</summary>
    private static readonly Dictionary<string, string[]> MixedLists = new(StringComparer.Ordinal)
    {
        ["HistoryList"] = ["HistoryDayHeaderViewModel", "HistoryItemViewModel"],
    };

    /// <summary>Framework items that carry their own text.</summary>
    private static readonly HashSet<string> ItemsWithOwnText = new(StringComparer.Ordinal)
    {
        "String", "MenuFlyoutItem", "ToggleMenuFlyoutItem", "RadioMenuFlyoutItem", "MenuFlyoutSubItem",
        "MenuFlyoutSeparator", "ComboBoxItem",
    };

    [Fact]
    public void EveryListItemInTheAppSaysItsOwnName()
    {
        var app = Path.Combine(RepositoryRoot(), "src", "Production", "EnviousWispr.App");
        var sources = SourceFiles(app, "*.cs").Select(path => (path, File.ReadAllText(path))).ToArray();

        var (checkedSites, problems) = Scan(sources);

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        // A scan that finds nothing would pass while checking nothing.
        Assert.True(checkedSites >= 25, $"only {checkedSites} list sites found");
    }

    [Fact]
    public void ListsDeclaredInXamlAreNotUsed()
    {
        var app = Path.Combine(RepositoryRoot(), "src", "Production", "EnviousWispr.App");
        var bound = SourceFiles(app, "*.xaml")
            .Where(path => File.ReadAllText(path).Contains("ItemsSource=", StringComparison.Ordinal))
            .Select(Path.GetFileName);

        // The scan above reads C# only. A list filled from XAML needs that scan widened first.
        Assert.Empty(bound);
    }

    [Theory]
    [InlineData("list.ItemsSource = new[] { new Bare(\"a\") };", "Bare")]
    [InlineData("list.ItemsSource = System.Linq.Enumerable.ToList(new[] { new Bare(\"a\") });", "Bare")]
    [InlineData("menu.Items.Add(new Bare(\"a\"));", "Bare")]
    [InlineData("list.ItemsSource = Unknown.Rows();", "cannot tell")]
    [InlineData("ListViewItem[] items = Unknown.Rows(); list.ItemsSource = items;", "no AutomationProperties name")]
    public void AListThatWouldReadATypeNameIsReported(string statement, string expected)
    {
        var source = $$"""
            sealed record Bare(string Name);
            sealed record Named(string Name) { public override string ToString() => Name; }
            class Page { void Fill(dynamic list, dynamic menu) { {{statement}} } }
            """;

        var (_, problems) = Scan([("Sample.cs", source)]);

        var problem = Assert.Single(problems);
        Assert.Contains(expected, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void AListOfNamedItemsPasses()
    {
        const string source = """
            sealed record Named(string Name) { public override string ToString() => Name; }
            class Page
            {
                void Fill(Combo box, bool show)
                {
                    box.ItemsSource = show ? new[] { new Named("a") } : null;
                    box.ItemsSource = new[] { "plain text" };
                    box.ItemsSource = null;
                }
            }
            class Combo { public object ItemsSource { get; set; } }
            """;

        var (checkedSites, problems) = Scan([("Sample.cs", source)]);

        Assert.Empty(problems);
        Assert.Equal(2, checkedSites);
    }

    private static (int CheckedSites, List<string> Problems) Scan(IReadOnlyList<(string Path, string Text)> sources)
    {
        var trees = sources.Select(source => CSharpSyntaxTree.ParseText(source.Text, path: source.Path)).ToArray();
        // Every assembly this test run loads, the production projects the test project references among them. One
        // that were missing would fail the scan as "cannot tell", not pass it.
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        const string implicitUsings =
            "global using System; global using System.Collections.Generic; global using System.IO; " +
            "global using System.Linq; global using System.Threading; global using System.Threading.Tasks;";
        var compilation = CSharpCompilation.Create(
            "ListItemNameScan",
            trees.Append(CSharpSyntaxTree.ParseText(implicitUsings)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var checkedSites = 0;
        var problems = new List<string>();
        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                var (list, value, isCollection) = node switch
                {
                    AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax left } assignment
                        when left.Name.Identifier.ValueText == "ItemsSource" &&
                             !assignment.Right.IsKind(SyntaxKind.NullLiteralExpression)
                        => (left.Expression.ToString(), assignment.Right, true),
                    InvocationExpressionSyntax
                    {
                        Expression: MemberAccessExpressionSyntax
                        {
                            Name.Identifier.ValueText: "Add",
                            Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Items" } items,
                        },
                        ArgumentList.Arguments: [var argument],
                    } => (items.Expression.ToString(), argument.Expression, false),
                    _ => (null, null, false),
                };
                if (value is null)
                {
                    continue;
                }

                checkedSites++;
                var where = $"{Path.GetFileName(tree.FilePath)}:" +
                    $"{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {list}";
                var type = model.GetTypeInfo(value).Type;
                var item = isCollection ? ElementType(type) : type;
                var listName = list!.Split('.')[^1];
                if (MixedLists.TryGetValue(listName, out var members))
                {
                    foreach (var member in members)
                    {
                        var symbol = compilation.GetSymbolsWithName(member, SymbolFilter.Type)
                            .OfType<INamedTypeSymbol>()
                            .SingleOrDefault();
                        if (symbol is null || !SaysItsOwnName(symbol))
                        {
                            problems.Add($"{where}: {member} does not declare ToString()");
                        }
                    }

                    continue;
                }

                if (item is null || item.SpecialType == SpecialType.System_Object ||
                    item.TypeKind is TypeKind.Dynamic or TypeKind.TypeParameter)
                {
                    problems.Add($"{where}: cannot tell what goes into this list");
                }
                else if (item.Name == "ListViewItem")
                {
                    // Built in code around a panel: it reads nothing unless the same method names it.
                    if (node.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.ToString()
                        .Contains("AutomationProperties.SetName(item,", StringComparison.Ordinal) != true)
                    {
                        problems.Add($"{where}: the ListViewItem has no AutomationProperties name");
                    }
                }
                else if (!ItemsWithOwnText.Contains(item.Name) && item.SpecialType != SpecialType.System_String)
                {
                    if (item.TypeKind == TypeKind.Error)
                    {
                        problems.Add($"{where}: cannot tell what goes into this list ({item.Name})");
                    }
                    else if (!SaysItsOwnName(item))
                    {
                        problems.Add($"{where}: {item.Name} does not declare ToString()");
                    }
                }
            }
        }

        return (checkedSites, problems);
    }

    private static ITypeSymbol? ElementType(ITypeSymbol? type) => type switch
    {
        IArrayTypeSymbol array => array.ElementType,
        INamedTypeSymbol named => named.AllInterfaces.Prepend(named)
            .FirstOrDefault(candidate =>
                candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            ?.TypeArguments[0],
        _ => null,
    };

    // A record writes its own ToString for you; only one somebody declared counts.
    private static bool SaysItsOwnName(ITypeSymbol type)
    {
        for (var current = type; current is { SpecialType: not SpecialType.System_Object }; current = current.BaseType)
        {
            if (current.GetMembers("ToString").OfType<IMethodSymbol>().Any(method =>
                    method is { IsOverride: true, Parameters.Length: 0, IsImplicitlyDeclared: false } &&
                    !method.GetAttributes().Any(attribute =>
                        attribute.AttributeClass?.Name == "CompilerGeneratedAttribute")))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> SourceFiles(string root, string pattern) =>
        Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
                .Any(part => part is "bin" or "obj"));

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
