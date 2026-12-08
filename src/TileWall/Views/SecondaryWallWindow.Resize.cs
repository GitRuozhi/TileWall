using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TileWall.ApplicationModel;
using TileWall.Core.Wall;
using TileWall.Resources;
using Windows.UI.ViewManagement;

namespace TileWall.Views;

internal sealed partial class SecondaryWallWindow
{
    private readonly Grid _resizeZones = new() { Visibility = Visibility.Collapsed };
    private readonly Border _horizontalEdge = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Border _verticalEdge = new() { VerticalAlignment = VerticalAlignment.Stretch };
    private readonly Border[] _resizeCorners = [new(), new(), new(), new()];
    private readonly Border _horizontalHighlight = new() { Height = 2, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Border _verticalHighlight = new() { Width = 2, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private Border? _hoveredResizeZone;

    private void InitializeResizeZones()
    {
        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        AddZone(_horizontalEdge, "horizontal-edge");
        AddZone(_verticalEdge, "vertical-edge");
        AddZone(_resizeCorners[0], "top-left");
        AddZone(_resizeCorners[1], "top-right");
        AddZone(_resizeCorners[2], "bottom-left");
        AddZone(_resizeCorners[3], "bottom-right");
        _resizeZones.Children.Add(_horizontalHighlight);
        _resizeZones.Children.Add(_verticalHighlight);
        _root.Children.Add(_resizeZones);

        void AddZone(Border zone, string id)
        {
            zone.Background = clear;
            AutomationProperties.SetAutomationId(zone, "secondary-wall-resize-" + id);
            zone.PointerEntered += (_, e) =>
            {
                if (CanInteract() && e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) ShowResizeHighlight(zone);
            };
            zone.PointerExited += (_, _) =>
            {
                if (ReferenceEquals(zone, _hoveredResizeZone)) ShowResizeHighlight(null);
            };
            zone.Tapped += (_, e) =>
            {
                if (!CanInteract()) return;
                e.Handled = true;
                ShowStatus(ProductStrings.Get("Wall.SecondaryResizeUnavailable"), FeedbackKind.Information);
            };
            _resizeZones.Children.Add(zone);
        }
    }

    private void UpdateResizeZones(WallSettings settings)
    {
        var fullScreen = settings.FullScreen;
        var right = settings.AnchorCorner is AnchorCorner.TopRight or AnchorCorner.BottomRight;
        var bottom = settings.AnchorCorner is AnchorCorner.BottomLeft or AnchorCorner.BottomRight;
        var inset = settings.VisualStyle == WallVisualStyle.Win11 ? FloatingPanelFrame.WallInset : 0;
        var cornerSize = fullScreen ? FullscreenResizeGesture.CornerSizeDip : 14;
        var thickness = fullScreen ? FullscreenResizeGesture.EdgeThicknessDip : 8;
        _horizontalEdge.VerticalAlignment = _horizontalHighlight.VerticalAlignment = bottom ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        _verticalEdge.HorizontalAlignment = _verticalHighlight.HorizontalAlignment = right ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        _horizontalEdge.Height = _verticalEdge.Width = thickness;
        _horizontalEdge.Margin = new Thickness(cornerSize + inset, inset, cornerSize + inset, inset);
        _verticalEdge.Margin = new Thickness(inset, cornerSize + inset, inset, cornerSize + inset);
        _horizontalHighlight.Margin = _verticalHighlight.Margin = new Thickness(inset);
        PlaceCorner(_resizeCorners[0], ResizeZone.TopLeft, leftSide: true, topSide: true);
        PlaceCorner(_resizeCorners[1], ResizeZone.TopRight, leftSide: false, topSide: true);
        PlaceCorner(_resizeCorners[2], ResizeZone.BottomLeft, leftSide: true, topSide: false);
        PlaceCorner(_resizeCorners[3], ResizeZone.BottomRight, leftSide: false, topSide: false);
        _resizeZones.Visibility = _interactionEnabled && !settings.LayoutLocked ? Visibility.Visible : Visibility.Collapsed;
        ShowResizeHighlight(_resizeZones.Visibility == Visibility.Visible && _hoveredResizeZone?.Visibility == Visibility.Visible
            ? _hoveredResizeZone : null);

        void PlaceCorner(Border corner, ResizeZone zone, bool leftSide, bool topSide)
        {
            corner.Width = corner.Height = cornerSize;
            corner.Margin = new Thickness(inset);
            corner.HorizontalAlignment = leftSide ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            corner.VerticalAlignment = topSide ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            var visible = fullScreen ? FullscreenResizeGesture.IsEnabled(zone, settings.AnchorCorner)
                : leftSide == right && topSide == bottom;
            corner.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ShowResizeHighlight(Border? zone)
    {
        _hoveredResizeZone = zone;
        var horizontal = zone is not null && zone.VerticalAlignment == _horizontalEdge.VerticalAlignment;
        var vertical = zone is not null && zone.HorizontalAlignment == _verticalEdge.HorizontalAlignment;
        if (horizontal || vertical)
        {
            var accent = new SolidColorBrush(_colors.GetColorValue(UIColorType.Accent));
            _horizontalHighlight.Background = _verticalHighlight.Background = accent;
        }
        _horizontalHighlight.Visibility = horizontal ? Visibility.Visible : Visibility.Collapsed;
        _verticalHighlight.Visibility = vertical ? Visibility.Visible : Visibility.Collapsed;
    }
}
