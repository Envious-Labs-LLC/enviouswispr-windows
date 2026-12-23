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
}
