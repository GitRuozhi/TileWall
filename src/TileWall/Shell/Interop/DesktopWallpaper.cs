using System.Runtime.InteropServices;
using Windows.Graphics;

namespace TileWall.Shell.Interop;

internal enum DesktopWallpaperPosition
{
    Center = 0,
    Tile = 1,
    Stretch = 2,
    Fit = 3,
    Fill = 4,
    Span = 5,
}

internal static class DesktopWallpaper
{
    internal sealed record Snapshot(string MonitorId, string ImagePath, uint ColorRef,
        DesktopWallpaperPosition? Position, RectInt32? SpanBounds);

    internal static Snapshot? Read(RectInt32 target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            object instance = new DesktopWallpaperClass();
            try
            {
                if (instance is not IDesktopWallpaper desktop ||
                    desktop.GetMonitorDevicePathCount(out var count) != 0 ||
                    desktop.GetBackgroundColor(out var color) != 0) return null;

                DesktopWallpaperPosition? position = desktop.GetPosition(out var value) == 0 &&
                    Enum.IsDefined(value) ? value : null;
                var span = position == DesktopWallpaperPosition.Span;
                string? monitorId = null;
                MonitorRect? spanRect = null;
                var completeGeometry = true;
                for (uint index = 0; index < count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var id = ReadString(desktop.GetMonitorDevicePathAt(index, out var idBuffer), idBuffer);
                    if (string.IsNullOrEmpty(id))
                    {
                        completeGeometry = false;
                        continue;
                    }

                    var result = desktop.GetMonitorRect(id, out var rect);
                    if (result == 1) continue; // S_FALSE means the monitor is disconnected.
                    if (result != 0 || !rect.TryGetBounds(out var bounds))
                    {
                        completeGeometry = false;
                        continue;
                    }

                    if (bounds.Equals(target))
                    {
                        monitorId ??= id;
                        if (!span) break;
                    }

                    if (span) spanRect = spanRect is { } current ? current.Union(rect) : rect;
                }

                token.ThrowIfCancellationRequested();
                if (monitorId is null) return null;
                // An empty successful path denotes solid color. Query the requested monitor only.
                var path = ReadString(desktop.GetWallpaper(monitorId, out var pathBuffer), pathBuffer);
                if (path is null) return null;
                RectInt32? spanBounds = completeGeometry && spanRect is { } desktopRect &&
                    desktopRect.TryGetBounds(out var desktopBounds) ? desktopBounds : null;
                return new(monitorId, path, color, position, spanBounds);
            }
            finally { Marshal.ReleaseComObject(instance); }
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException)
        {
            return null;
        }
    }

    private static string? ReadString(int result, nint buffer)
    {
        try { return result == 0 ? Marshal.PtrToStringUni(buffer) : null; }
        finally { Marshal.FreeCoTaskMem(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorRect
    {
        internal int Left, Top, Right, Bottom;

        internal readonly MonitorRect Union(MonitorRect other) => new()
        {
            Left = Math.Min(Left, other.Left),
            Top = Math.Min(Top, other.Top),
            Right = Math.Max(Right, other.Right),
            Bottom = Math.Max(Bottom, other.Bottom),
        };

        internal readonly bool TryGetBounds(out RectInt32 bounds)
        {
            var width = (long)Right - Left;
            var height = (long)Bottom - Top;
            if (width is <= 0 or > int.MaxValue || height is <= 0 or > int.MaxValue)
            {
                bounds = default;
                return false;
            }
            bounds = new(Left, Top, (int)width, (int)height);
            return true;
        }
    }

    [ComImport, Guid("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD")]
    private class DesktopWallpaperClass { }

    // The unused setter signatures keep the native vtable order. The reader only calls getters.
    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopWallpaper
    {
        [PreserveSig] int SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitor,
            [MarshalAs(UnmanagedType.LPWStr)] string image);
        [PreserveSig] int GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitor, out nint image);
        [PreserveSig] int GetMonitorDevicePathAt(uint index, out nint monitor);
        [PreserveSig] int GetMonitorDevicePathCount(out uint count);
        [PreserveSig] int GetMonitorRect([MarshalAs(UnmanagedType.LPWStr)] string monitor, out MonitorRect bounds);
        [PreserveSig] int SetBackgroundColor(uint colorRef);
        [PreserveSig] int GetBackgroundColor(out uint colorRef);
        [PreserveSig] int SetPosition(DesktopWallpaperPosition position);
        [PreserveSig] int GetPosition(out DesktopWallpaperPosition position);
    }
}
