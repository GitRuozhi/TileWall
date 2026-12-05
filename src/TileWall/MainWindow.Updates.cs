using TileWall.Core.Updates;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private UpdateNoticeOverlay? _updateNotice;
    internal bool CanHostUpdateNotice => _hasDocument && !_viewBlocked && !_windowClosing && !ShutdownStarted;

    internal bool TryShowUpdateNotice(nint? requestedDisplay, UpdateNotice notice, Action open)
    {
        if (!CanShowExternalImportNotice || _contextMenuOpen || SecondaryContextMenuOpen ||
            _deferredGesturePress is not null || _drops.Count != 0 || _viewportTransition is not null) return false;
        if (requestedDisplay is { } display && _secondaryWalls.TryGetValue(display, out var wall) && wall.IsVisible)
            return wall.TryShowUpdateNotice(notice, open);
        if (!AppWindow.IsVisible || WallRoot.XamlRoot is null) return false;
        if (_updateNotice is null)
        {
            _updateNotice = new() { AllowDrop = true };
            _updateNotice.DragOver += OnWallDragOver;
            _updateNotice.Drop += OnWallDrop;
            _feedbackHost.Children.Add(_updateNotice);
        }
        _updateNotice.Show(notice, open);
        return true;
    }

    internal void ClearUpdateNotices()
    {
        _updateNotice?.Clear();
        foreach (var wall in _secondaryWalls.Values) wall.ClearUpdateNotice();
    }
}
