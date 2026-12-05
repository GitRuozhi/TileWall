using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using TileWall.ApplicationModel;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;
using MapPath = Microsoft.UI.Xaml.Shapes.Path;

namespace TileWall.Views;

/// <summary>Offline land and city points in the catalog's equirectangular coordinates.</summary>
internal sealed class WeatherWorldMap : Grid
{
    private const double MapWidth = 360, MapHeight = 180;
    private readonly Canvas _surface;
    private readonly CompositeTransform _landTransform = new();
    private readonly SolidColorBrush _land = new(), _water = new(), _ordinary = new(), _inUse = new(), _accent = new();
    private readonly SolidColorBrush _transparent = new(Colors.Transparent);
    private readonly RectangleGeometry _clip = new();
    private readonly string? _currentId;
    private readonly IReadOnlySet<string> _existingIds;
    private readonly Action<WeatherCity> _cityInvoked;
    private readonly Dictionary<string, Button> _markers = new(StringComparer.Ordinal);
    private Func<WeatherCity, string> _cityLabel = city => city.Name;
    private string? _selectedId;
    private double _zoom = 1, _scale = 1;
    private Point _center = new(MapWidth / 2, MapHeight / 2);
    private (uint PointerId, Point Position)? _drag;

    internal WeatherWorldMap(string? currentId, IReadOnlySet<string> existingIds, Action<WeatherCity> cityInvoked)
    {
        _currentId = currentId;
        _existingIds = existingIds;
        _cityInvoked = cityInvoked;
        _surface = new Canvas { Background = _water, Clip = _clip };
        var path = (MapPath)XamlReader.Load($"""
            <Path xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Data="{WeatherCityCatalog.LandPath}" />
            """);
        path.Fill = _land;
        path.Width = MapWidth;
        path.Height = MapHeight;
        path.Stretch = Stretch.None;
        path.RenderTransform = _landTransform;
        path.IsHitTestVisible = false;
        _surface.Children.Add(path);
        Children.Add(_surface);
        AutomationProperties.SetAutomationId(_surface, "weather-world-map");

        Loaded += (_, _) => RefreshAppearance();
        ActualThemeChanged += (_, _) => RefreshAppearance();
        _surface.SizeChanged += (_, args) =>
        {
            _clip.Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height);
            Render();
        };

        _surface.PointerPressed += BeginPan;
        _surface.PointerMoved += ContinuePan;
        _surface.PointerReleased += EndPan;
        _surface.PointerCanceled += EndPan;
        _surface.PointerCaptureLost += (_, _) => _drag = null;
        _surface.PointerWheelChanged += (_, args) =>
        {
            var delta = args.GetCurrentPoint(_surface).Properties.MouseWheelDelta;
            if (delta == 0) return;
            ChangeZoom(Math.Sign(delta));
            args.Handled = true;
        };
    }

    internal void UpdateStrings(string mapName, Func<WeatherCity, string> cityLabel)
    {
        _cityLabel = cityLabel;
        AutomationProperties.SetName(_surface, mapName);
        foreach (var marker in _markers.Values)
            if (marker.Tag is WeatherCity city) UpdateMarkerName(marker, city);
    }

    internal void Select(WeatherCity? city, bool bringIntoView)
    {
        _selectedId = city?.Id;
        if (bringIntoView && city is not null)
        {
            var point = Project(city);
            var screen = ScreenPoint(point);
            if (screen.X < 20 || screen.Y < 20 ||
                screen.X > _surface.ActualWidth - 20 || screen.Y > _surface.ActualHeight - 20)
                _center = point;
        }
        Render();
    }

    internal void ChangeZoom(int direction)
    {
        _zoom = Math.Clamp(_zoom * Math.Pow(1.6, direction), 1, 6.55);
        if (_selectedId is not null && WeatherCityCatalog.Cities.FirstOrDefault(city => city.Id == _selectedId) is { } city)
            _center = Project(city);
        Render();
    }

    internal void Reset()
    {
        _zoom = 1;
        _center = new Point(MapWidth / 2, MapHeight / 2);
        Render();
    }

    private void BeginPan(object sender, PointerRoutedEventArgs args)
    {
        if (_zoom == 1 || !ReferenceEquals(args.OriginalSource, _surface)) return;
        var point = args.GetCurrentPoint(_surface);
        if (!point.Properties.IsLeftButtonPressed || !_surface.CapturePointer(args.Pointer)) return;
        _drag = (args.Pointer.PointerId, point.Position);
        args.Handled = true;
    }

    private void ContinuePan(object sender, PointerRoutedEventArgs args)
    {
        if (_drag is not { } drag || args.Pointer.PointerId != drag.PointerId) return;
        var point = args.GetCurrentPoint(_surface).Position;
        _center = new Point(_center.X + (drag.Position.X - point.X) / _scale,
            _center.Y + (drag.Position.Y - point.Y) / _scale);
        _drag = (drag.PointerId, point);
        Render();
        args.Handled = true;
    }

    private void EndPan(object sender, PointerRoutedEventArgs args)
    {
        if (_drag?.PointerId != args.Pointer.PointerId) return;
        _drag = null;
        _surface.ReleasePointerCapture(args.Pointer);
        args.Handled = true;
    }

    private void Render()
    {
        double width = _surface.ActualWidth, height = _surface.ActualHeight;
        if (width <= 0 || height <= 0) return;
        _scale = Math.Min(width / MapWidth, height / MapHeight) * _zoom;
        double halfWidth = Math.Min(MapWidth / 2, width / (_scale * 2));
        double halfHeight = Math.Min(MapHeight / 2, height / (_scale * 2));
        _center = new Point(Math.Clamp(_center.X, halfWidth, MapWidth - halfWidth),
            Math.Clamp(_center.Y, halfHeight, MapHeight - halfHeight));
        var origin = ScreenPoint(default);
        _landTransform.ScaleX = _landTransform.ScaleY = _scale;
        _landTransform.TranslateX = origin.X;
        _landTransform.TranslateY = origin.Y;

        var visible = new HashSet<string>(StringComparer.Ordinal);
        var occupied = new List<Point>(64);
        foreach (var city in WeatherCityCatalog.Cities.OrderByDescending(city => Priority(city.Id)))
        {
            var point = ScreenPoint(Project(city));
            if (point.X < 9 || point.Y < 9 || point.X > width - 9 || point.Y > height - 9) continue;
            var priority = Priority(city.Id);
            if (priority == 0 && (visible.Count >= 72 || occupied.Any(other => DistanceSquared(other, point) < 20 * 20)))
                continue;
            if (priority == 1 && occupied.Any(other => DistanceSquared(other, point) < 10 * 10))
                continue;
            visible.Add(city.Id);
            occupied.Add(point);
            if (!_markers.TryGetValue(city.Id, out var marker))
            {
                marker = CreateMarker(city);
                _markers.Add(city.Id, marker);
                _surface.Children.Add(marker);
            }
            var style = (city.Id == _selectedId ? 4 : 0) + (city.Id == _currentId ? 2 : _existingIds.Contains(city.Id) ? 1 : 0);
            if (marker.Content is not Grid { Tag: int previous } || previous != style)
                marker.Content = MarkerShape(style);
            Canvas.SetLeft(marker, point.X - 12);
            Canvas.SetTop(marker, point.Y - 12);
            Canvas.SetZIndex(marker, priority);
        }
        foreach (var id in _markers.Keys.Where(id => !visible.Contains(id)).ToArray())
        {
            _surface.Children.Remove(_markers[id]);
            _markers.Remove(id);
        }
    }

    private int Priority(string id) => id == _selectedId ? 3 : id == _currentId ? 2 : _existingIds.Contains(id) ? 1 : 0;

    private static double DistanceSquared(Point a, Point b) =>
        (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);

    private static Point Project(WeatherCity city) => new(city.Longitude + 180, 90 - city.Latitude);

    private Point ScreenPoint(Point map) => new((map.X - _center.X) * _scale + _surface.ActualWidth / 2,
        (map.Y - _center.Y) * _scale + _surface.ActualHeight / 2);

    private Button CreateMarker(WeatherCity city)
    {
        var marker = new Button
        {
            Width = 24, Height = 24, MinWidth = 0, MinHeight = 0, Tag = city, IsTabStop = false,
            Padding = new Thickness(0), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(12),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Background = _transparent,
        };
        AutomationProperties.SetAutomationId(marker, "weather-map-dot-" + city.Id);
        UpdateMarkerName(marker, city);
        marker.Click += (_, _) => _cityInvoked(city);
        return marker;
    }

    private void UpdateMarkerName(Button marker, WeatherCity city)
    {
        var label = _cityLabel(city);
        AutomationProperties.SetName(marker, label);
        ActionIcon.SetTip(marker, label);
    }

    private Grid MarkerShape(int style)
    {
        var marker = new Grid { Width = 22, Height = 22, Tag = style, IsHitTestVisible = false };
        var state = style & 3;
        if (style >= 4) marker.Children.Add(Circle(21, _accent, fill: false, weight: 2));
        if (state == 2) marker.Children.Add(Circle(13, _accent, fill: false, weight: 2));
        marker.Children.Add(Circle(state == 2 ? 6 : 7, state switch
        {
            2 => _accent, 1 => _inUse, _ => _ordinary,
        }, state == 1));
        return marker;
    }

    private static Ellipse Circle(double size, Brush color, bool fill, double weight = 1.3) => new()
    {
        Width = size, Height = size, Fill = fill ? color : null, Stroke = color, StrokeThickness = weight,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private void RefreshAppearance()
    {
        if (new AccessibilitySettings().HighContrast)
        {
            var ui = new UISettings();
            _water.Color = ui.GetColorValue(UIColorType.Background);
            _land.Color = FaintLand(ui.GetColorValue(UIColorType.Foreground), _water.Color);
            _ordinary.Color = _inUse.Color = _accent.Color = ui.GetColorValue(UIColorType.Foreground);
            return;
        }

        bool dark = ActualTheme == ElementTheme.Dark;
        _water.Color = Rgb(dark ? 0x142739 : 0xdbedf4);
        _land.Color = Rgb(dark ? 0x385560 : 0xa7bdb4);
        _ordinary.Color = Rgb(dark ? 0xa7c2ce : 0x435e63);
        _inUse.Color = Rgb(dark ? 0x99e8d6 : 0x005f58);
        _accent.Color = Rgb(dark ? 0x55d9ff : 0x005caa);
    }

    private static Color FaintLand(Color ink, Color surface) => Color.FromArgb(255,
        (byte)((ink.R + 2 * surface.R) / 3), (byte)((ink.G + 2 * surface.G) / 3), (byte)((ink.B + 2 * surface.B) / 3));

    private static Color Rgb(int value) => Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
}
