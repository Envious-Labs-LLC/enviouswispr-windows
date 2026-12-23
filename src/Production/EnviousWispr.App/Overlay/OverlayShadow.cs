using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App.Overlay;

/// <summary>
/// The pill's soft shadow. It is short on purpose: blur plus offset stays inside
/// <see cref="Core.Presentation.OverlayHostGeometry.ShadowMargin"/>, because the window ends there.
/// </summary>
internal sealed class OverlayShadow
{
    private const float BlurRadius = 6;
    private const float OffsetY = 2;

    private readonly SpriteVisual _sprite;
    private readonly ShapeVisual _shape;
    private readonly CompositionRoundedRectangleGeometry _outline;
    private readonly CompositionVisualSurface _maskSurface;
    private readonly DropShadow _shadow;

    public OverlayShadow(UIElement host)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;

        _outline = compositor.CreateRoundedRectangleGeometry();
        var fill = compositor.CreateSpriteShape(_outline);
        // A mask: only its alpha is used.
        fill.FillBrush = compositor.CreateColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255));
        _shape = compositor.CreateShapeVisual();
        _shape.Shapes.Add(fill);
        _maskSurface = compositor.CreateVisualSurface();
        _maskSurface.SourceVisual = _shape;

        _shadow = compositor.CreateDropShadow();
        _shadow.BlurRadius = BlurRadius;
        _shadow.Offset = new Vector3(0, OffsetY, 0);
        _shadow.Mask = compositor.CreateSurfaceBrush(_maskSurface);

        _sprite = compositor.CreateSpriteVisual();
        _sprite.Shadow = _shadow;
        ElementCompositionPreview.SetElementChildVisual(host, _sprite);
    }

    public void Update(FrameworkElement scope, double width, double height, double cornerRadius)
    {
        var size = new Vector2((float)width, (float)height);
        var radius = (float)Math.Min(cornerRadius, Math.Min(width, height) / 2);
        _outline.Size = size;
        _outline.CornerRadius = new Vector2(radius, radius);
        _shape.Size = size;
        _maskSurface.SourceSize = size;
        _sprite.Size = size;

        // Theme-resolved on every layout: High Contrast declares it fully transparent.
        _shadow.Color = ThemeResourceLookup.Resolve<SolidColorBrush>(scope, "PillShadowBrush")?.Color
            ?? default;
    }
}
