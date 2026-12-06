using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Shell.Interop;
using Windows.Graphics;

namespace TileWall;

public sealed partial class MainWindow
{
    private sealed class MicaDisplayState
    {
        internal MicaWallpaper.Frame? Frame;
        internal long CheckedRevision = -1;
        internal int PendingShows;
        internal MicaWallpaperRead? Read;
    }

    private sealed class MicaWallpaperRead(CancellationToken lifetime, long revision)
    {
        internal readonly CancellationTokenSource Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        internal readonly long Revision = revision;
        internal Task Work = Task.CompletedTask;
    }

    private readonly MicaWallpaper _micaWallpaper = new();
    private readonly CancellationTokenSource _micaWallpaperLifetime = new();
    private readonly Dictionary<RectInt32, MicaDisplayState> _micaDisplays = [];
    private (WallBackgroundMode Mode, bool Dark, bool Reduced)? _micaWallpaperAppearance;
    private bool _micaWallpaperQueued, _micaWallpaperRecheck;
    private long _micaWallpaperRevision;

    private bool AllowsSimulatedMica => Settings.BackgroundMode == WallBackgroundMode.Mica &&
        !_accessibilitySettings.HighContrast && _appearanceSettings.AdvancedEffectsEnabled;

    private RectInt32 PrimaryMicaBounds => new(_screenArea.Left, _screenArea.Top,
        _screenArea.Right - _screenArea.Left, _screenArea.Bottom - _screenArea.Top);

    private void ObserveMicaWallpaperAppearance(WallBackgroundMode mode)
    {
        var appearance = (mode, _themeDark, !AllowsSimulatedMica);
        if (_micaWallpaperAppearance == appearance) return;
        _micaWallpaperAppearance = appearance;
        RefreshMicaWallpaperEnvironment(displayChanged: false);
    }

    internal void RefreshMicaWallpaperEnvironment(bool displayChanged)
    {
        if (_appearanceStopping || _windowClosing) return;
        _micaWallpaperRevision++;
        foreach (var display in _micaDisplays.Values) display.Read?.Cancellation.Cancel();
        if (displayChanged && _micaDisplays.Count != 0)
        {
            _micaDisplays.Clear();
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_appearanceStopping || _windowClosing) return;
                UpdateBackgroundLayer();
                RefreshDialogAppearance();
                RefreshSecondaryAppearance();
            });
        }
        QueueMicaWallpaperRefresh(recheck: false);
    }

    internal void QueueMicaWallpaperRefresh(bool recheck)
    {
        if (_appearanceStopping || _windowClosing) return;
        if (!AllowsSimulatedMica && _micaDisplays.Count == 0) return;
        _micaWallpaperRecheck |= recheck;
        if (!_micaWallpaperQueued)
            _micaWallpaperQueued = DispatcherQueue.TryEnqueue(RefreshRequestedMicaDisplays);
    }

    private HashSet<RectInt32> VisibleMicaWallpaperDisplays()
    {
        var displays = new HashSet<RectInt32>();
        if (!AllowsSimulatedMica) return displays;
        if (AppWindow.IsVisible && _wallBackdrop.UseSimulatedMica) displays.Add(PrimaryMicaBounds);
        foreach (var wall in _secondaryWalls.Values)
            if (wall.NeedsSimulatedMica) displays.Add(wall.DisplayBounds);
        _dialogHost?.CollectMicaWallpaperDisplays(displays);
        return displays;
    }

    private void RefreshRequestedMicaDisplays()
    {
        _micaWallpaperQueued = false;
        var recheck = _micaWallpaperRecheck;
        _micaWallpaperRecheck = false;
        if (_appearanceStopping || _windowClosing) return;

        var requested = VisibleMicaWallpaperDisplays();
        foreach (var (bounds, display) in _micaDisplays)
        {
            if (!requested.Contains(bounds) && display.PendingShows == 0)
                display.Read?.Cancellation.Cancel();
        }
        foreach (var bounds in requested)
        {
            var display = GetMicaDisplay(bounds);
            // A repeat focus notification can use a source check already in progress.
            if (recheck && display.Read is null && display.PendingShows == 0) display.CheckedRevision = -1;
            if (display.Read is null && display.CheckedRevision != _micaWallpaperRevision)
                _ = ReadMicaWallpaper(bounds, display);
        }
    }

    private MicaDisplayState GetMicaDisplay(RectInt32 bounds)
    {
        if (!_micaDisplays.TryGetValue(bounds, out var display)) _micaDisplays.Add(bounds, display = new());
        return display;
    }

    internal async Task PrepareSimulatedMicaForShowAsync(DisplayMonitor target, CancellationToken token)
    {
        if (!AllowsSimulatedMica || _appearanceStopping || _windowClosing) return;
        var secondary = target.IsPrimary ? null : _secondaryWalls.GetValueOrDefault(target.Id);
        if (!target.IsPrimary && secondary is null) return;
        if (!(target.IsPrimary ? _wallBackdrop.UseSimulatedMica : secondary!.UsesSimulatedMica) && MicaController.IsSupported())
            return;

        var bounds = target.OuterBounds;
        var display = GetMicaDisplay(bounds);
        if (display.PendingShows == 0 && display.Read is null) display.CheckedRevision = -1;
        display.PendingShows++;
        try
        {
            while (AllowsSimulatedMica && !_appearanceStopping && !_windowClosing &&
                _micaDisplays.GetValueOrDefault(bounds) == display && display.CheckedRevision != _micaWallpaperRevision)
            {
                token.ThrowIfCancellationRequested();
                await (display.Read?.Work ?? ReadMicaWallpaper(bounds, display)).WaitAsync(token);
            }
            token.ThrowIfCancellationRequested();
            if (_appearanceStopping || _windowClosing || FindMicaWallpaperFrame(bounds) is null) return;
            if (target.IsPrimary && PrimaryMicaBounds.Equals(bounds))
            {
                UpdateBackgroundLayer();
                await CommitBackgroundAsync(token);
            }
            else if (secondary is not null && secondary.DisplayBounds.Equals(bounds))
                await secondary.CommitPreparedMicaWallpaperAsync(token);
        }
        finally
        {
            display.PendingShows--;
            if (display.PendingShows == 0 && display.Read is { } read && !VisibleMicaWallpaperDisplays().Contains(bounds))
                read.Cancellation.Cancel();
        }
    }

    internal void ReleaseMicaWallpaperSharedSource() => _micaWallpaper.ReleaseSharedSource();

    private Task ReadMicaWallpaper(RectInt32 bounds, MicaDisplayState display)
    {
        var read = new MicaWallpaperRead(_micaWallpaperLifetime.Token, _micaWallpaperRevision);
        display.Read = read;
        read.Work = CompleteMicaWallpaperReadAsync(bounds, display, read, _themeDark);
        TrackAppearanceWork(read.Work);
        return read.Work;
    }

    private async Task CompleteMicaWallpaperReadAsync(RectInt32 bounds, MicaDisplayState display,
        MicaWallpaperRead read, bool dark)
    {
        var token = read.Cancellation.Token;
        try
        {
            MicaWallpaper.Frame? frame;
            try { frame = await _micaWallpaper.ReadAsync(bounds, dark, display.Frame, display.PendingShows != 0, token); }
            catch (Exception ex) when (ex is COMException or IOException or ArgumentException or InvalidOperationException or OutOfMemoryException)
            {
                AppLog.Warn("MicaWallpaper", $"Wallpaper unavailable: {ex.GetType().Name}");
                frame = null;
            }

            if (token.IsCancellationRequested || _appearanceStopping || _windowClosing || !AllowsSimulatedMica ||
                read.Revision != _micaWallpaperRevision || dark != _themeDark ||
                _micaDisplays.GetValueOrDefault(bounds) != display ||
                display.PendingShows == 0 && !VisibleMicaWallpaperDisplays().Contains(bounds)) return;

            display.CheckedRevision = read.Revision;
            var reused = ReferenceEquals(display.Frame, frame);
            display.Frame = frame;
            if (BackdropTrace.Enabled)
                BackdropTrace.Write($"MicaWallpaper accepted x={bounds.X} y={bounds.Y} ready={frame is not null} reused={reused} dark={dark}");
            if (!reused) ApplyMicaWallpaperFrame(bounds);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            display.Read = null;
            read.Cancellation.Dispose();
            QueueMicaWallpaperRefresh(recheck: false);
        }
    }

    private void ApplyMicaWallpaperFrame(RectInt32 bounds)
    {
        if (PrimaryMicaBounds.Equals(bounds)) UpdateBackgroundLayer();
        if (_dialogHost?.NeedsSimulatedMica == true) RefreshDialogAppearance();
        foreach (var wall in _secondaryWalls.Values)
            if (wall.DisplayBounds.Equals(bounds)) SetSecondaryAppearance(wall);
    }

    private MicaWallpaper.Frame? FindMicaWallpaperFrame(RectInt32 display)
    {
        if (!AllowsSimulatedMica) return null;
        var frame = _micaDisplays.GetValueOrDefault(display)?.Frame;
        return frame is not null && frame.Identity.Dark == _themeDark ? frame : null;
    }
}
