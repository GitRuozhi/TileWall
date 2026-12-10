using TileWall.Core.Application;
using TileWall.Core.Configuration;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Shell.Interop;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private MenuStartView _menuStart = null!;
    private MenuStartStateStore? _menuStateStore;
    private Task? _menuStateWrite;
    private readonly Dictionary<string, MenuGroupExpansion> _secondaryMenuExpansions = new(StringComparer.OrdinalIgnoreCase);
    private bool _menuImagesActive;

    private void InitializeMenuStart()
    {
        var expansion = new MenuGroupExpansion();
        _menuStateStore = new(new LocalFileStore(), _session.DataRoot);
        try { expansion = _menuStateStore.Read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { AppLog.Warn("MenuStart", $"UI preference could not be read: {ex.GetType().Name}"); }
        _menuStart = new MenuStartView(Surface, _images, LaunchMember,
            () => OpenSearchFromMenu(ShowTransientStatus), () => Scale,
            () => !_windowClosing && !ShutdownStarted, expansion, SaveMenuExpansion);
        WallRoot.Children.Insert(1, _menuStart.Element);
        _puzzles.FrameChanged += UpdateMenuFrames;
    }

    private void RenderMenuStart(WallDocument document)
    {
        _menuStart.Render(document, _menuImagesActive);
        PositionMenuStart();
    }

    private void RefreshMenuStartStrings() => _menuStart.RefreshStrings();

    private void UpdateMenuFrames(string memberId, PuzzleFrame? frame, double progress)
    {
        if (_windowClosing || ShutdownStarted) return;
        _menuStart.UpdateFrame(memberId, frame);
        foreach (var wall in _secondaryWalls.Values)
            if (wall.IsVisible) wall.UpdateMenuFrame(memberId, frame);
    }

    private void SaveMenuExpansion(IReadOnlyList<string> ids)
    {
        if (_storageExecutor is not { } executor || _menuStateStore is not { } store) return;
        _menuStateWrite = executor.ExecuteAsync(() =>
        {
            try { store.Write(ids); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { AppLog.Warn("MenuStart", $"UI preference could not be saved: {ex.GetType().Name}"); }
            return true;
        });
    }

    internal IReadOnlyList<string> ReadSecondaryMenuExpansion(DisplayMonitor display)
    {
        var deviceName = display.DeviceName.Trim();
        if (deviceName.Length == 0)
        {
            AppLog.Warn("MenuStart", "Secondary UI preference has no display device name.");
            return _menuStart.ExpandedGroups;
        }
        if (_secondaryMenuExpansions.TryGetValue(deviceName, out var cached)) return cached.Expanded;

        var initial = new MenuGroupExpansion(_menuStart.ExpandedGroups);
        if (_menuStateStore is { } store)
        {
            try { initial = store.ReadSecondary(deviceName, initial.Expanded); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            { AppLog.Warn("MenuStart", $"Secondary UI preference could not be read: {ex.GetType().Name}"); }
        }
        _secondaryMenuExpansions[deviceName] = initial;
        return initial.Expanded;
    }

    internal void SaveSecondaryMenuExpansion(DisplayMonitor display, IReadOnlyList<string> ids)
    {
        var deviceName = display.DeviceName.Trim();
        if (deviceName.Length == 0)
        {
            AppLog.Warn("MenuStart", "Secondary UI preference has no display device name.");
            return;
        }
        var expansion = new MenuGroupExpansion(ids);
        _secondaryMenuExpansions[deviceName] = expansion;
        if (_storageExecutor is not { } executor || _menuStateStore is not { } store) return;
        _menuStateWrite = executor.ExecuteAsync(() =>
        {
            try { store.WriteSecondary(deviceName, expansion.Expanded); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { AppLog.Warn("MenuStart", $"Secondary UI preference could not be saved: {ex.GetType().Name}"); }
            return true;
        });
    }

    private async Task ShutdownMenuStartAsync()
    {
        _puzzles.FrameChanged -= UpdateMenuFrames;
        await _menuStart.ShutdownAsync();
        if (_menuStateWrite is { } write)
            try { await write; }
            catch (Exception ex) { AppLog.Warn("MenuStart", $"UI preference write did not finish: {ex.GetType().Name}"); }
    }

    private void SetMenuImagesActive(bool active)
    {
        if (_menuImagesActive == active) return;
        _menuImagesActive = active;
        if (_hasDocument) RenderMenuStart(Document);
    }

    private void PositionMenuStart()
    {
        if (_hasDocument && PresentedViewportSettings.MenuStart)
        {
            var clientWidth = (AppWindow.Size.Width - _frameWidth) / PrimaryDisplayScale;
            var menuWidth = Math.Clamp(clientWidth - WallViewportPolicy.SidebarWidthDip, 0, WallViewportPolicy.MenuWidthDip);
            _menuStart.Position(_sidebarAnchor, menuWidth,
                floating: PresentedViewportSettings.VisualStyle == WallVisualStyle.Win11);
        }
    }
}
