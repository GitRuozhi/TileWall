namespace TileWall;

public sealed partial class MainWindow
{
    private void UpdateVisibleWallFrames()
    {
        _puzzles.SetPreparationAllowed(!_windowClosing && !ShutdownStarted && _hasDocument && !_viewBlocked);
        var visible = new HashSet<string>(StringComparer.Ordinal);
        var animationVisible = new HashSet<string>(StringComparer.Ordinal);
        var animatePrimaryWeather = false;
        if (!_windowClosing && !ShutdownStarted && _hasDocument && !_viewBlocked)
        {
            if (AppWindow.IsVisible)
            {
                // A small presentation margin starts approaching carousels.
                var left = WallScroll.HorizontalOffset;
                var right = left + Math.Max(1, _scrollRegion.Width);
                var top = WallScroll.VerticalOffset;
                var bottom = top + Math.Max(1, _scrollRegion.Height);
                Surface.AddVisibleMembers(visible, left - _metrics.LaneWidth / 2, right + _metrics.LaneWidth / 2,
                    top - _metrics.Pitch, bottom + _metrics.Pitch);
                if (Surface.ImagesActive)
                {
                    Surface.AddVisibleMembers(animationVisible, left, right, top, bottom, includeRecent: false);
                    animatePrimaryWeather = true;
                }
            }
            Surface.SetWeatherAnimations(animatePrimaryWeather ? animationVisible : null);
            foreach (var wall in _secondaryWalls.Values) wall.AddVisibleMembers(visible, _metrics, animationVisible);
            UpdateRecentFrameDemand();
        }
        else
        {
            Surface.SetWeatherAnimations(null);
            foreach (var wall in _secondaryWalls.Values) wall.Surface.SetWeatherAnimations(null);
        }
        _puzzles.SetVisibleMembers(visible, animationVisible);
    }

    private void ConnectAnimatedWallFrames()
    {
        Surface.ResolveAnimatedPuzzleFrame = _puzzles.AnimatedFrameFor;
        _puzzles.AnimatedFrameChanged += (id, frame) =>
        {
            if (AppWindow.IsVisible) Surface.PresentAnimatedPuzzleFrame(id, frame);
            foreach (var wall in _secondaryWalls.Values)
                if (wall.IsVisible) wall.Surface.PresentAnimatedPuzzleFrame(id, frame);
        };
    }
}
