using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using TileWall.Core.Grid;
using TileWall.Core.Wall;
using Windows.Foundation.Metadata;
using Windows.UI.ViewManagement;
using SearchMarkerRectangle = Microsoft.UI.Xaml.Shapes.Rectangle;

namespace TileWall.Views;

public sealed partial class WallSurface
{
    private const double SearchSelectionOutset = 3.5;
    private const double SearchSelectionStroke = 2.5;
    private const int SearchSelectionDashCount = 4;
    private static readonly bool HasSearchMotionPreferenceEvent =
        ApiInformation.IsEventPresent("Windows.UI.ViewManagement.UISettings", "AnimationsEnabledChanged");
    private (string? MemberId, bool RecentlyUsed) _searchSelection;
    private (Grid Host, SearchMarkerRectangle Clockwise, SearchMarkerRectangle Counterclockwise)? _searchSelectionMarker;
    private Storyboard? _searchSelectionAnimation;
    private bool _searchMotionSubscribed;

    internal DipRect? SearchSelectionBounds { get; private set; }

    internal void ShowSearchSelection(string? memberId, bool recentlyUsed)
    {
        _searchSelection = (memberId, recentlyUsed);
        RefreshSearchSelection();
    }

    private void RefreshSearchSelection()
    {
        if (_searchSelection.MemberId is not { } id || _dragMemberId is not null || _dragGroupId is not null)
        {
            HideSearchSelection();
            return;
        }
        var tileBounds = _searchSelection.RecentlyUsed
            ? _recentViews.GetValueOrDefault(id)?.Area
            : Geometry?.Groups.SelectMany(group => group.Members).FirstOrDefault(member => member.MemberId == id)?.Bounds;
        if (tileBounds is not { } tile)
        {
            HideSearchSelection();
            return;
        }

        var outline = new DipRect(tile.X - SearchSelectionOutset, tile.Y - SearchSelectionOutset,
            tile.Width + 2 * SearchSelectionOutset, tile.Height + 2 * SearchSelectionOutset);
        if (SearchSelectionBounds == outline) return;
        var marker = _searchSelectionMarker ??= CreateSearchSelectionMarker();
        var tileRadius = WallCornerStyle.TileCorners(_document!.Settings.VisualStyle).TopLeft;
        var radius = tileRadius == 0 ? 0 : tileRadius + SearchSelectionOutset - SearchSelectionStroke / 2;
        if (marker.Host.Width != outline.Width || marker.Host.Height != outline.Height || marker.Clockwise.RadiusX != radius)
        {
            StopSearchSelectionAnimation();
            marker.Host.Width = outline.Width;
            marker.Host.Height = outline.Height;
            var perimeter = 2 * (outline.Width + outline.Height - 2 * SearchSelectionStroke) - (8 - 2 * Math.PI) * radius;
            var dash = perimeter / (2 * SearchSelectionDashCount * SearchSelectionStroke);
            ConfigureSearchStroke(marker.Clockwise, radius, dash, phase: 0);
            // A quarter-cycle offset leaves visible gaps while both strokes are at rest.
            ConfigureSearchStroke(marker.Counterclockwise, radius, dash, phase: 0.5 * dash);
        }
        SetLeft(marker.Host, outline.X);
        SetTop(marker.Host, outline.Y);
        marker.Host.Visibility = Visibility.Visible;
        SearchSelectionBounds = outline;
        UpdateSearchSelectionMotion();
    }

    private (Grid Host, SearchMarkerRectangle Clockwise, SearchMarkerRectangle Counterclockwise) CreateSearchSelectionMarker()
    {
        var host = new Grid { IsHitTestVisible = false };
        var clockwise = CreateSearchStroke();
        var counterclockwise = CreateSearchStroke();
        host.Children.Add(clockwise);
        host.Children.Add(counterclockwise);
        host.Loaded += (_, _) => UpdateSearchSelectionMotion();
        host.Unloaded += (_, _) => SetSearchSelectionMotionActive(false);
        AutomationProperties.SetAccessibilityView(host, AccessibilityView.Raw);
        SetZIndex(host, 10);
        Children.Add(host);
        return (host, clockwise, counterclockwise);
    }

    private static SearchMarkerRectangle CreateSearchStroke()
    {
        var stroke = (SearchMarkerRectangle)XamlReader.Load("""
            <Rectangle xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                       Stroke="{ThemeResource AccentFillColorDefaultBrush}" />
            """);
        stroke.StrokeThickness = SearchSelectionStroke;
        return stroke;
    }

    private static void ConfigureSearchStroke(SearchMarkerRectangle stroke, double radius, double dash, double phase)
    {
        stroke.RadiusX = stroke.RadiusY = radius;
        stroke.StrokeDashArray = new DoubleCollection { dash, dash };
        stroke.StrokeDashOffset = phase;
    }

    private void HideSearchSelection()
    {
        SearchSelectionBounds = null;
        if (_searchSelectionMarker is { } marker) marker.Host.Visibility = Visibility.Collapsed;
        SetSearchSelectionMotionActive(false);
    }

    private void UpdateSearchSelectionMotion() => SetSearchSelectionMotionActive(
        ImagesActive && SearchSelectionBounds is not null && _searchSelectionMarker?.Host.IsLoaded == true);

    private void SetSearchSelectionMotionActive(bool active)
    {
        if (active != _searchMotionSubscribed && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) &&
            HasSearchMotionPreferenceEvent)
        {
            if (active) _motionSettings.AnimationsEnabledChanged += OnSearchMotionPreferenceChanged;
            else _motionSettings.AnimationsEnabledChanged -= OnSearchMotionPreferenceChanged;
            _searchMotionSubscribed = active;
        }
        if (!active || !PlacementAnimationsEnabled())
        {
            StopSearchSelectionAnimation();
            return;
        }
        if (_searchSelectionAnimation is not null || _searchSelectionMarker is not { } marker) return;
        var pattern = marker.Clockwise.StrokeDashArray;
        var cycle = pattern[0] + pattern[1];
        var animation = new Storyboard();
        AddSearchStrokeMotion(animation, marker.Clockwise, -cycle, secondsPerLap: 10);
        AddSearchStrokeMotion(animation, marker.Counterclockwise, cycle, secondsPerLap: 13);
        _searchSelectionAnimation = animation;
        animation.Begin();
    }

    private static void AddSearchStrokeMotion(Storyboard animation, SearchMarkerRectangle stroke, double offset, double secondsPerLap)
    {
        var phase = stroke.StrokeDashOffset;
        var motion = new DoubleAnimation
        {
            From = phase, To = phase + offset,
            Duration = new Duration(TimeSpan.FromSeconds(secondsPerLap / SearchSelectionDashCount)),
            RepeatBehavior = RepeatBehavior.Forever, EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(motion, stroke);
        Storyboard.SetTargetProperty(motion, nameof(stroke.StrokeDashOffset));
        animation.Children.Add(motion);
    }

    private void OnSearchMotionPreferenceChanged(UISettings sender, object args) =>
        DispatcherQueue.TryEnqueue(UpdateSearchSelectionMotion);

    private void StopSearchSelectionAnimation()
    {
        _searchSelectionAnimation?.Stop();
        _searchSelectionAnimation = null;
    }
}
