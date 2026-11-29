using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;

namespace TileWall.Views;

/// <summary>The rounded visible frame in physical client coordinates.</summary>
internal readonly record struct FloatingPanelFrame(int Left, int Top, int Right, int Bottom, int Radius)
{
    internal const double WallInset = 8;
    internal const double DialogShadowInset = 12;
    internal const double CornerRadiusDip = 12;

    internal int Width => Right - Left;
    internal int Height => Bottom - Top;

    internal static FloatingPanelFrame Wall(int width, int height, double scale)
    {
        var inset = Pixels(WallInset, scale);
        var x = Math.Clamp((width - 1) / 2, 0, inset);
        var y = Math.Clamp((height - 1) / 2, 0, inset);
        return Create(x, y, width - 2 * x, height - 2 * y, scale);
    }

    internal static FloatingPanelFrame Create(int left, int top, int width, int height, double scale) =>
        new(left, top, left + width, top + height, Math.Min(Pixels(CornerRadiusDip, scale), Math.Min(width, height) / 2));

    internal static int Pixels(double dip, double scale) => (int)Math.Round(dip * scale);

    internal bool Contains(int x, int y)
    {
        if (x < Left || x >= Right || y < Top || y >= Bottom) return false;
        var dx = Math.Max(0, Math.Max(Left + Radius - x - .5, x + .5 - (Right - Radius)));
        var dy = Math.Max(0, Math.Max(Top + Radius - y - .5, y + .5 - (Bottom - Radius)));
        return dx * dx + dy * dy <= Radius * Radius;
    }
}

/// <summary>Clips and outlines the XAML surface without changing its layout coordinates.</summary>
internal sealed class FloatingPanelOutline(Panel container) : IDisposable
{
    private Visual? _visual;
    private CompositionRoundedRectangleGeometry? _geometry;
    private CompositionGeometricClip? _clip;
    private Border? _stroke;
    private (FloatingPanelFrame? Frame, double Scale)? _applied;

    internal UIElement? Stroke => _stroke;

    internal void Apply(FloatingPanelFrame? frame, double scale)
    {
        if (frame is null && _clip is null) return;
        var geometry = (frame, scale);
        if (_applied == geometry)
        {
            if (frame is not null && _visual is not null && _visual.Clip != _clip) _visual.Clip = _clip;
            return;
        }
        if (frame is null)
        {
            if (_visual is not null) _visual.Clip = null;
            if (_stroke is not null) _stroke.Visibility = Visibility.Collapsed;
            _applied = geometry;
            return;
        }
        if (container.XamlRoot is null) return;
        _visual ??= ElementCompositionPreview.GetElementVisual(container);
        _geometry ??= _visual.Compositor.CreateRoundedRectangleGeometry();
        _clip ??= _visual.Compositor.CreateGeometricClip(_geometry);
        var f = frame.Value;
        _geometry.Offset = new Vector2((float)(f.Left / scale), (float)(f.Top / scale));
        _geometry.Size = new Vector2((float)(f.Width / scale), (float)(f.Height / scale));
        var radius = f.Radius / scale;
        _geometry.CornerRadius = new Vector2((float)radius);
        if (_visual.Clip != _clip) _visual.Clip = _clip;

        if (_stroke is null)
        {
            _stroke = (Border)XamlReader.Load("""
                <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    BorderBrush="{ThemeResource TileWallFloatingStrokeBrush}" BorderThickness="1"
                    HorizontalAlignment="Left" VerticalAlignment="Top"
                    IsHitTestVisible="False" Canvas.ZIndex="1000" />
                """);
            container.Children.Add(_stroke);
        }
        _stroke.CornerRadius = new CornerRadius(radius);
        _stroke.Width = f.Width / scale;
        _stroke.Height = f.Height / scale;
        _stroke.Margin = new Thickness(f.Left / scale, f.Top / scale, 0, 0);
        _stroke.Visibility = Visibility.Visible;
        _applied = geometry;
    }

    public void Dispose()
    {
        if (_visual is not null) _visual.Clip = null;
        _clip?.Dispose();
        _clip = null;
        _geometry?.Dispose();
        _geometry = null;
    }
}
