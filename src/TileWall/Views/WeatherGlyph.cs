using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using TileWall.ApplicationModel;
using Windows.Foundation;
using Windows.UI;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace TileWall.Views;

internal sealed class WeatherGlyph : Grid
{
    private const double ArtworkSize = 48;
    private readonly Canvas _artwork = Layer();
    private readonly Palette _palette;
    private readonly bool _animate;
    private readonly List<(UIElement Element, Motion Kind, int Phase)> _layers = [];
    private readonly List<(UIElement Element, CompositionAnimation Animation)> _playing = [];
    private WeatherCondition _condition;

    internal WeatherGlyph(double size, Palette palette, bool animate = false)
    {
        _palette = palette;
        _animate = animate;
        Width = Height = size;
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Children.Add(new Viewbox { Child = _artwork });
    }

    internal bool HasMotion => _layers.Count > 0;

    internal void SetCondition(WeatherCondition condition)
    {
        if (_condition == condition) return;
        SetRunning(false);
        _condition = condition;
        _layers.Clear();
        _artwork.Children.Clear();
        switch (condition)
        {
            case WeatherCondition.Clear:
                AddSun(_artwork);
                break;
            case WeatherCondition.PartlyCloudy:
                var sun = Layer();
                sun.RenderTransform = new CompositeTransform { ScaleX = 0.66, ScaleY = 0.66, TranslateX = 15, TranslateY = 1 };
                AddSun(sun);
                _artwork.Children.Add(sun);
                _artwork.Children.Add(Cloud(_palette.FrontCloud, 0.87, 0.87, 0, 7));
                break;
            case WeatherCondition.Cloudy:
                AddClouds(wet: false, drift: true);
                break;
            case WeatherCondition.Fog:
                AddClouds(wet: true, drift: true);
                _artwork.Children.Add(Stroke(_palette.FrontCloud, 2.3, (8, 33, 38, 33), (13, 38.5, 43, 38.5)));
                break;
            case WeatherCondition.Drizzle:
            case WeatherCondition.Rain:
                AddClouds(wet: true);
                AddRain(15, 0);
                AddRain(35, 2);
                if (condition == WeatherCondition.Rain) AddRain(25, 1);
                break;
            case WeatherCondition.FreezingRain:
            case WeatherCondition.Sleet:
                AddClouds(wet: true);
                AddRain(14, 0);
                AddSnowflake(25, 0);
                if (condition == WeatherCondition.FreezingRain) AddRain(36, 2);
                else AddSnowflake(36, 1);
                break;
            case WeatherCondition.Snow:
                AddClouds(wet: true);
                AddSnowflake(16, 0);
                AddSnowflake(31, 1);
                break;
            case WeatherCondition.Thunderstorm:
                AddClouds(wet: true, drift: true);
                _artwork.Children.Add(Polygon(_palette.Sun,
                    new(25, 27), new(19, 35), new(24, 35), new(21, 45), new(32, 33), new(26, 33), new(31, 27)));
                break;
            case WeatherCondition.Wind:
                _artwork.Children.Add(Stroke(_palette.FrontCloud, 2.8,
                    (6, 16, 30, 16), (8, 24, 40, 24), (5, 32, 24, 32)));
                break;
        }
    }

    internal void SetRunning(bool running)
    {
        if (!running)
        {
            foreach (var (element, animation) in _playing)
            {
                element.StopAnimation(animation);
                animation.Dispose();
            }
            _playing.Clear();
            return;
        }

        if (_playing.Count > 0 || _layers.Count == 0) return;
        var compositor = ElementCompositionPreview.GetElementVisual(_artwork).Compositor;
        foreach (var (element, kind, phase) in _layers)
        {
            switch (kind)
            {
                case Motion.Sun:
                    var rotation = compositor.CreateScalarKeyFrameAnimation();
                    rotation.Target = nameof(Rotation);
                    rotation.InsertKeyFrame(0, 0);
                    rotation.InsertKeyFrame(1, 360, compositor.CreateLinearEasingFunction());
                    Play(element, rotation, 24);
                    break;
                case Motion.Cloud:
                    var slide = compositor.CreateVector3KeyFrameAnimation();
                    slide.Target = nameof(Translation);
                    slide.Direction = AnimationDirection.Alternate;
                    slide.InsertKeyFrame(0, new(-1, 0, 0));
                    slide.InsertKeyFrame(1, new(2.5f, 0, 0));
                    Play(element, slide, 4);
                    break;
                case Motion.Rain:
                    PlayFall(element, compositor, snow: false, phase);
                    break;
                case Motion.Snow:
                    PlayFall(element, compositor, snow: true, phase);
                    break;
            }
        }
    }

    internal static FrameworkElement PrecipitationDrop(Palette palette)
    {
        var artwork = new Canvas { Width = 16, Height = 16 };
        var figure = new PathFigure { StartPoint = new(8, 1.5), IsClosed = true };
        figure.Segments.Add(new BezierSegment { Point1 = new(6.5, 3.8), Point2 = new(3.5, 7.3), Point3 = new(3.5, 10.1) });
        figure.Segments.Add(Arc(12.5, 10.1, 4.5, SweepDirection.Counterclockwise));
        figure.Segments.Add(new BezierSegment { Point1 = new(12.5, 7.3), Point2 = new(9.5, 3.8), Point3 = new(8, 1.5) });
        artwork.Children.Add(new ShapePath { Fill = palette.Drop, Data = Geometry(figure), Stretch = Stretch.None });
        return new Viewbox { Width = 8, Height = 8, Child = artwork, IsHitTestVisible = false };
    }

    private void PlayFall(UIElement element, Compositor compositor, bool snow, int phase)
    {
        var duration = snow ? 3 : 1.1;
        var delay = phase * (snow ? 1.45 : 0.35);
        var translation = compositor.CreateVector3KeyFrameAnimation();
        translation.Target = nameof(Translation);
        if (snow)
        {
            translation.InsertKeyFrame(0, new(-1, -3, 0));
            translation.InsertKeyFrame(0.5f, new(1.5f, 0.5f, 0));
            translation.InsertKeyFrame(1, new(-0.5f, 4, 0));
        }
        else
        {
            translation.InsertKeyFrame(0, new(1, -2, 0));
            translation.InsertKeyFrame(1, new(-2, 4, 0));
        }
        var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.Target = nameof(Opacity);
        opacity.InsertKeyFrame(0, snow ? 0.5f : 0.6f);
        opacity.InsertKeyFrame(snow ? 0.5f : 0.35f, 1);
        opacity.InsertKeyFrame(1, snow ? 0.45f : 0.2f);
        Play(element, translation, duration, delay);
        Play(element, opacity, duration, delay);
    }

    private void Play(UIElement element, KeyFrameAnimation animation, double seconds, double delay = 0)
    {
        animation.Duration = TimeSpan.FromSeconds(seconds);
        animation.DelayTime = TimeSpan.FromSeconds(delay);
        animation.IterationBehavior = AnimationIterationBehavior.Forever;
        animation.StopBehavior = AnimationStopBehavior.SetToInitialValue;
        element.StartAnimation(animation);
        _playing.Add((element, animation));
    }

    private void AddSun(Canvas host)
    {
        var rays = Layer();
        rays.CenterPoint = new(24, 24, 0);
        rays.Children.Add(Stroke(_palette.Sun, 3,
            (24, 4, 24, 9), (24, 39, 24, 44), (4, 24, 9, 24), (39, 24, 44, 24),
            (9.9, 9.9, 13.4, 13.4), (34.6, 34.6, 38.1, 38.1), (38.1, 9.9, 34.6, 13.4), (13.4, 34.6, 9.9, 38.1)));
        host.Children.Add(rays);
        Track(rays, Motion.Sun);
        var disk = new Ellipse { Width = 21, Height = 21, Fill = _palette.Sun };
        Canvas.SetLeft(disk, 13.5);
        Canvas.SetTop(disk, 13.5);
        host.Children.Add(disk);
    }

    private void AddClouds(bool wet, bool drift = false)
    {
        var verticalScale = wet ? 0.85 : 1;
        var verticalOffset = wet ? -1 : 4;
        var rear = Layer();
        rear.Children.Add(Cloud(_palette.BackCloud, 0.76, 0.76 * verticalScale, 13, verticalOffset - verticalScale));
        _artwork.Children.Add(rear);
        if (drift) Track(rear, Motion.Cloud);
        _artwork.Children.Add(Cloud(_palette.FrontCloud, 0.94, 0.94 * verticalScale, 1, verticalOffset + 2 * verticalScale));
    }

    private void AddRain(int x, int phase)
    {
        var drop = Stroke(_palette.Rain, 3, (x, 32, x - 4, 39));
        _artwork.Children.Add(drop);
        Track(drop, Motion.Rain, phase);
    }

    private void AddSnowflake(int x, int phase)
    {
        var flake = Stroke(_palette.Snow, 1.85,
            (x, 31.5, x, 39.5), (x - 3.5, 33.5, x + 3.5, 37.5), (x - 3.5, 37.5, x + 3.5, 33.5));
        _artwork.Children.Add(flake);
        Track(flake, Motion.Snow, phase);
    }

    private void Track(UIElement element, Motion kind, int phase = 0)
    {
        if (_animate) _layers.Add((element, kind, phase));
    }

    private static Canvas Layer() => new() { Width = ArtworkSize, Height = ArtworkSize, IsHitTestVisible = false };

    private static ShapePath Cloud(Brush fill, double scaleX, double scaleY, double x, double y)
    {
        var figure = new PathFigure { StartPoint = new(12, 33), IsClosed = true };
        figure.Segments.Add(Arc(10.8, 17.1, 8));
        figure.Segments.Add(Arc(31.2, 15, 10.6));
        figure.Segments.Add(Arc(32.8, 33, 9.1));
        return new ShapePath
        {
            Fill = fill, Data = Geometry(figure), Stretch = Stretch.None,
            RenderTransform = new CompositeTransform { ScaleX = scaleX, ScaleY = scaleY, TranslateX = x, TranslateY = y },
        };
    }

    private static ArcSegment Arc(double x, double y, double radius, SweepDirection direction = SweepDirection.Clockwise) => new()
    {
        Point = new(x, y), Size = new(radius, radius), SweepDirection = direction,
    };

    private static ShapePath Stroke(Brush brush, double width, params (double X1, double Y1, double X2, double Y2)[] segments)
    {
        var geometry = new PathGeometry();
        foreach (var (x1, y1, x2, y2) in segments)
        {
            var figure = new PathFigure { StartPoint = new(x1, y1), IsFilled = false };
            figure.Segments.Add(new LineSegment { Point = new(x2, y2) });
            geometry.Figures.Add(figure);
        }
        return new ShapePath
        {
            Data = geometry, Stretch = Stretch.None, Stroke = brush, StrokeThickness = width,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        };
    }

    private static ShapePath Polygon(Brush fill, Point start, params Point[] points)
    {
        var figure = new PathFigure { StartPoint = start, IsClosed = true };
        foreach (var point in points) figure.Segments.Add(new LineSegment { Point = point });
        return new ShapePath { Fill = fill, Data = Geometry(figure), Stretch = Stretch.None };
    }

    private static PathGeometry Geometry(PathFigure figure)
    {
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private enum Motion { Sun, Cloud, Rain, Snow }

    internal sealed class Palette
    {
        internal SolidColorBrush Sun { get; } = new();
        internal SolidColorBrush FrontCloud { get; } = new();
        internal SolidColorBrush BackCloud { get; } = new();
        internal SolidColorBrush Rain { get; } = new();
        internal SolidColorBrush Snow { get; } = new();
        internal SolidColorBrush Drop { get; } = new();

        internal void Apply(Color foreground, bool dark, bool highContrast)
        {
            Sun.Color = highContrast ? foreground : dark ? Rgb(0xffbe43) : Rgb(0x9d5300);
            FrontCloud.Color = highContrast ? foreground : dark ? Rgb(0xd3dfea) : Rgb(0x526879);
            BackCloud.Color = highContrast ? foreground : dark ? Rgb(0x7188a1) : Rgb(0x72869a);
            Rain.Color = highContrast ? foreground : dark ? Rgb(0x48c9ec) : Rgb(0x146b95);
            Snow.Color = highContrast ? foreground : dark ? Rgb(0xabe3f7) : Rgb(0x256880);
            Drop.Color = highContrast ? foreground : dark ? Rgb(0xa6cce0) : Rgb(0x4a7080);
        }

        private static Color Rgb(int color) => Color.FromArgb(255, (byte)(color >> 16), (byte)(color >> 8), (byte)color);
    }
}
