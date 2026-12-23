using System.Xml.Linq;
using EnviousWispr.Core.Presentation;

namespace EnviousWispr.Architecture.Tests;

public sealed class OverlayHostGeometryTests
{
    [Theory]
    [InlineData(215, 44)]
    [InlineData(490, 120)]
    [InlineData(400, 300)]
    public void OrdinaryPillsShareOneWindowSize(int width, int height) =>
        Assert.Equal((560, 640), OverlayHostGeometry.HostSize(width, height));

    [Theory]
    [InlineData(600, 44)]
    [InlineData(322, 900)]
    // The advisory at Windows' 200 percent text size: its text column plus a button twice as wide.
    [InlineData(620, 140)]
    public void AnOversizePillGrowsTheWindowRatherThanBeingCut(int width, int height)
    {
        var (hostWidth, hostHeight) = OverlayHostGeometry.HostSize(width, height);

        Assert.True(hostWidth >= width + (OverlayHostGeometry.ShadowMargin * 2));
        Assert.True(hostHeight >= height + (OverlayHostGeometry.ShadowMargin * 2));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void TheWindowShapeStaysInsideTheWindowAtEveryScaleAndEdge(double scale)
    {
        var (width, height) = OverlayHostGeometry.HostSize(490, 120);
        var clientWidth = (int)Math.Ceiling(width * scale);
        var clientHeight = (int)Math.Ceiling(height * scale);

        foreach (var bottom in new[] { false, true })
        {
            var pill = OverlayHostGeometry.PillRect(clientWidth, clientHeight, 490, 120, scale, bottom);
            var shape = OverlayHostGeometry.WindowShape(pill, scale);

            Assert.True(shape.Left >= 0 && shape.Top >= 0, $"{shape} starts outside the window");
            Assert.True(shape.Right <= clientWidth && shape.Bottom <= clientHeight, $"{shape} ends outside the window");
            Assert.True(shape.Left < pill.Left && shape.Right > pill.Right);
        }
    }

    [Fact]
    public void ThePillHugsTheEdgeItIsPlacedAt()
    {
        var top = OverlayHostGeometry.PillRect(560, 640, 200, 44, 1.0, bottom: false);
        var bottom = OverlayHostGeometry.PillRect(560, 640, 200, 44, 1.0, bottom: true);

        Assert.Equal(new OverlayRect(180, 8, 380, 52), top);
        Assert.Equal(new OverlayRect(180, 588, 380, 632), bottom);
    }

    [Fact]
    public void HighContrastGivesThePillAnOpaqueFillAndNoShadow()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var tokens = XDocument.Load(Path.Combine(
            FindRepositoryRoot(), "src", "Production", "EnviousWispr.App", "Theme", "PillTokens.xaml"));
        var highContrast = tokens.Descendants().Single(
            element => (string?)element.Attribute(x + "Key") == "HighContrast");
        string Colour(string key) => (string)highContrast.Elements()
            .Single(element => (string?)element.Attribute(x + "Key") == key)
            .Attribute("Color")!;

        Assert.Equal("#00000000", Colour("PillShadowBrush"));
        foreach (var fill in new[]
                 {
                     "PillCapsuleSurfaceBrush", "PillCardSurfaceBrush", "PillWellSurfaceBrush",
                     "PillEscapeSurfaceBrush", "PillLearnedSurfaceBrush", "PillBackdropFallbackBrush",
                 })
        {
            // A system colour is opaque; a literal one could carry transparency.
            Assert.Equal("{ThemeResource SystemColorWindowColor}", Colour(fill));
        }
    }

    // Windows puts no blur behind the pill, so any transparency lets the text underneath read through.
    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void TheSurfacesThatSitOverOtherTextAreFullySolid(string theme)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var tokens = XDocument.Load(Path.Combine(
            FindRepositoryRoot(), "src", "Production", "EnviousWispr.App", "Theme", "PillTokens.xaml"));
        var dictionary = tokens.Descendants().Single(element => (string?)element.Attribute(x + "Key") == theme);
        XElement Token(string key) =>
            dictionary.Elements().Single(element => (string?)element.Attribute(x + "Key") == key);

        foreach (var surface in new[] { "PillCapsuleSurface", "PillWellSurface", "PillLearnedSurface" })
        {
            Assert.StartsWith("#FF", Token(surface + "Color").Value);
            Assert.StartsWith("#FF", (string)Token(surface + "Brush").Attribute("Color")!);
        }

        // The preview's fade starts solid and ends clear; the clear end is what lets the words show.
        var stops = Token("PillWellFadeBrush").Elements()
            .Select(stop => (string)stop.Attribute("Color")!)
            .ToArray();
        Assert.StartsWith("#FF", stops[0]);
        Assert.StartsWith("#00", stops[^1]);
    }

    [Theory]
    [InlineData(PillActionKind.OpenMicrophoneSettings, "\uF781")]
    [InlineData(PillActionKind.OpenMicrophonePrivacySettings, "\uF781")]
    [InlineData(PillActionKind.OpenPolishSettings, "\uE70F")]
    [InlineData(PillActionKind.OpenTranscriptionSettings, "\uE950")]
    public void AnAdvisoryShowsTheIconOfWhatItsButtonOpens(PillActionKind action, string glyph)
    {
        var status = DictationStatus.Advisory("Something needs attention", new PillAction("Open settings", action));

        Assert.Equal(glyph, OverlayPillCatalog.ResolvePresentation(status).IconGlyph);
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "EnviousWispr.Windows.slnx")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing EnviousWispr.Windows.slnx.");
    }
}
