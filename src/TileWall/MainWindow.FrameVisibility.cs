namespace TileWall;

public sealed partial class MainWindow
{
    private void UpdateVisibleWallFrames()
    {
        _puzzles.SetPreparationAllowed(!_windowClosing && !ShutdownStarted && _hasDocument && !_viewBlocked);
        var visible = new HashSet<string>(StringComparer.Ordinal);
        if (!_windowClosing && !ShutdownStarted && _hasDocument && !_viewBlocked)
        {
            if (AppWindow.IsVisible)
            {
                // A small presentation margin starts approaching carousels.
                var left = WallScroll.HorizontalOffset - _metrics.LaneWidth / 2;
                var right = WallScroll.HorizontalOffset + Math.Max(1, _scrollRegion.Width) + _metrics.LaneWidth / 2;
                var top = WallScroll.VerticalOffset - _metrics.Pitch;
                var bottom = WallScroll.VerticalOffset + Math.Max(1, _scrollRegion.Height) + _metrics.Pitch;
                Surface.AddVisibleMembers(visible, left, right, top, bottom);
            }
            foreach (var wall in _secondaryWalls.Values) wall.AddVisibleMembers(visible, _metrics);
            UpdateRecentFrameDemand();
        }
        _puzzles.SetVisibleMembers(visible);
    }
}
