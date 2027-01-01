using System.Xml.Linq;
using EnviousWispr.Presentation;
using Xunit;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The Your Words list is a table: named columns, and a line under every word.</summary>
public sealed class WordTableTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData(300, 2)]
    [InlineData(611, 2)]
    [InlineData(612, 3)]
    [InlineData(1100, 3)]
    public void TheColumnsFillTheLineAndNeverReachTheEditButton(double line, int shown)
    {
        const double edit = 52;

        var widths = WordTableColumns.TextWidths(line, edit);

        Assert.Equal(3, widths.Length);
        Assert.Equal(shown, widths.Count(width => width > 0));
        Assert.Equal(line, widths.Sum() + (12 * shown) + edit, precision: 6);
        Assert.Equal(1.4, widths[0] / widths[1], precision: 6);
    }

    [Fact]
    public void ALineTooNarrowForItsButtonHasNoNegativeColumn() =>
        Assert.All(WordTableColumns.TextWidths(20, 52), width => Assert.Equal(0, width));

    [Fact]
    public void TheHeadingAndTheRowsShareTheirColumnsTheirInsetsAndTheirLine()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "Production", "EnviousWispr.App");
        var page = XDocument.Load(Path.Combine(app, "Pages", "DictionaryPageView.xaml"));
        var heading = Named(page, "WordTableHeader");
        var row = Named(page, "DictionaryList").Descendants()
            .Single(element => ((string?)element.Attribute("Style"))?.Contains("BrandWordTableRowStyle", StringComparison.Ordinal) == true);

        foreach (var line in new[] { heading, row })
        {
            Assert.Equal(4, Assert.Single(line.Elements(), child => child.Name.LocalName == "WordTableLine").Elements().Count());
        }

        var styles = XDocument.Load(Path.Combine(app, "Theme", "Controls.xaml")).Descendants()
            .Where(element => element.Name.LocalName == "Style" && element.Attribute(X + "Key") is not null)
            .ToDictionary(element => element.Attribute(X + "Key")!.Value);
        Assert.Equal("{StaticResource BrandWordTableRowStyle}", (string?)styles["BrandWordTableHeaderStyle"].Attribute("BasedOn"));
        Assert.Equal("0,0,0,1", Setter(styles["BrandWordTableRowStyle"], "BorderThickness"));
        Assert.DoesNotContain(styles["BrandWordTableHeaderStyle"].Elements(), setter => (string?)setter.Attribute("Property") == "Padding");
    }

    private static string? Setter(XElement style, string property) =>
        (string?)style.Elements().Single(setter => (string?)setter.Attribute("Property") == property).Attribute("Value");

    private static XElement Named(XDocument page, string name) =>
        page.Descendants().Single(element => (string?)element.Attribute(X + "Name") == name);

    private static string FindRepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "scripts", "validate.ps1")))
            {
                return folder.FullName;
            }
        }

        throw new DirectoryNotFoundException("The repository root was not found.");
    }
}
