namespace TileWall;

public sealed partial class MainWindow
{
    private void UpdateVisibleWallFrames()
    {
        _puzzles.SetPreparationAllowed(!_windowClosing && !ShutdownStarted && _hasDocument && !_viewBlocked);
        var visible = new HashSet<string>(StringComparer.Ordinal);
        var animationVisible = new HashSet<string>(StringComparer.Ordinal);
        var displayScales = new HashSet<double>();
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
                    displayScales.Add(Scale);
                    _menuStart.RefreshImageScale();
                    Surface.AddVisibleMembers(animationVisible, left, right, top, bottom, includeRecent: true);
                    animatePrimaryWeather = true;
                }
            }
            Surface.SetWeatherAnimations(animatePrimaryWeather ? animationVisible : null);
            Surface.SetLiveTileAnimations(animatePrimaryWeather ? animationVisible : null);
            Surface.SetToastNotificationAnimations(animatePrimaryWeather ? animationVisible : null);
            foreach (var wall in _secondaryWalls.Values)
            {
                if (wall.IsVisible) displayScales.Add(wall.RasterizationScale);
                wall.AddVisibleMembers(visible, _metrics, animationVisible);
                wall.Surface.SetLiveTileAnimations(wall.IsVisible ? animationVisible : null);
                wall.Surface.SetToastNotificationAnimations(wall.IsVisible ? animationVisible : null);
            }
            if (_hasDocument)
            {
                SynchronizeLiveTiles(Document);
                SynchronizeToastNotifications(Document);
            }
        }
        else
        {
            Surface.SetWeatherAnimations(null);
            Surface.SetLiveTileAnimations(null);
            Surface.SetToastNotificationAnimations(null);
            foreach (var wall in _secondaryWalls.Values)
            {
                wall.Surface.SetWeatherAnimations(null);
                wall.Surface.SetLiveTileAnimations(null);
                wall.Surface.SetToastNotificationAnimations(null);
            }
            _liveTiles?.Synchronize(_hasDocument ? Document : null, visible: false);
            _toastNotifications?.Synchronize(_hasDocument ? Document : null, visible: false);
        }
        _puzzles.SetDisplayScales(displayScales);
        _puzzles.SetVisibleMembers(visible, animationVisible);
        ObserveWallIconVisibility(visible);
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
