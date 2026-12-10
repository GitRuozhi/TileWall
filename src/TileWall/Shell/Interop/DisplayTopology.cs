using System.Globalization;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace TileWall.Shell.Interop;

internal sealed record DisplayMonitor(nint Id, bool IsPrimary, RectInt32 OuterBounds, RectInt32 WorkArea,
    string DeviceName = "");

internal readonly record struct DisplayGeometry(nint Id, RectInt32 Bounds, double Scale);

internal static class DisplayTopology
{
    private const uint OnlyActivePaths = 2;
    private const int InsufficientBuffer = 122;
    private const uint SourceMode = 1;
    private const uint GetTargetName = 2;

    internal static nint? MonitorAt(PointInt32 point)
    {
        var monitor = MonitorFromPoint(new Win32Api.InteropPoint { X = point.X, Y = point.Y }, 1);
        return monitor == 0 ? null : monitor;
    }

    // This process is per-monitor aware. Query the effective scale of the target
    // monitor so a hidden HWND can stay wherever Windows last positioned it.
    internal static double? RasterizationScale(nint monitor) =>
        monitor != 0 && GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96d : null;

    internal static DisplayGeometry? ReadPrimaryGeometry()
    {
        if (MonitorAt(default) is not { } id || ReadMonitor(id) is not { IsPrimary: true } monitor ||
            RasterizationScale(id) is not { } scale || MonitorAt(default) != id) return null;
        return new(id, monitor.OuterBounds, scale);
    }

    internal static DisplayMonitor? ResolveCommandMonitor(string selector)
    {
        var displays = ReadMonitors();
        var primary = displays.FirstOrDefault(display => display.IsPrimary);
        if (selector is "primary" or "all") return primary;
        if (selector == "cursor")
        {
            if (!Win32Api.GetCursorPos(out var cursor)) return primary;
            var monitor = MonitorFromPoint(cursor, 0);
            return displays.FirstOrDefault(display => display.Id == monitor) ?? primary;
        }
        return displays.FirstOrDefault(display => string.Equals(display.DeviceName, selector, StringComparison.Ordinal));
    }

    internal static string ListForCommandLine()
    {
        var displays = ReadMonitors()
            .Where(display => CommandMonitorNumber(display.DeviceName) != int.MaxValue)
            .OrderBy(display => CommandMonitorNumber(display.DeviceName))
            .ToArray();
        if (displays.Length == 0) return "No selectable displays.";
        return string.Join(Environment.NewLine, displays.Select(display =>
        {
            var bounds = display.OuterBounds;
            var primary = display.IsPrimary ? " primary" : "";
            return FormattableString.Invariant(
                $"{CommandMonitorNumber(display.DeviceName)} {display.DeviceName} {bounds.Width}x{bounds.Height} x={bounds.X} y={bounds.Y}{primary}");
        }));
    }

    private static int CommandMonitorNumber(string deviceName) =>
        deviceName.StartsWith("DISPLAY", StringComparison.Ordinal) &&
        int.TryParse(deviceName.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : int.MaxValue;

    internal static IReadOnlyList<DisplayMonitor> ReadMonitors()
    {
        var result = new List<DisplayMonitor>();
        bool Add(nint monitor, nint dc, nint clip, nint context)
        {
            if (ReadMonitor(monitor) is { } display) result.Add(display);
            return true;
        }
        return EnumDisplayMonitors(0, 0, Add, 0) ? result : [];
    }

    private static DisplayMonitor? ReadMonitor(nint monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref info) || info.Screen.Right <= info.Screen.Left || info.Screen.Bottom <= info.Screen.Top)
            return null;
        var name = info.DeviceName ?? string.Empty;
        if (name.StartsWith(@"\\.\", StringComparison.Ordinal)) name = name[4..];
        return new(monitor, (info.Flags & 1) != 0, info.Screen.Bounds, info.Work.Bounds, name);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorRect
    {
        internal int Left, Top, Right, Bottom;
        internal readonly RectInt32 Bounds => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        internal int Size;
        internal MonitorRect Screen, Work;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string? DeviceName;
    }

    private delegate bool MonitorCallback(nint monitor, nint dc, nint clip, nint context);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromPoint(Win32Api.InteropPoint point, uint flags);

    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint context);

    internal static bool TryRead(int primaryWidth, int primaryHeight, out string topology, out string primaryRotation)
    {
        topology = primaryRotation = string.Empty;
        // Windows can change the number of paths between the size query and the read.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(OnlyActivePaths, out var pathCount, out var modeCount) != 0 ||
                pathCount == 0 || modeCount == 0) return false;
            var paths = new DisplayPath[pathCount];
            var modes = new DisplayMode[modeCount];
            var error = QueryDisplayConfig(OnlyActivePaths, ref pathCount, paths, ref modeCount, modes, 0);
            if (error == InsufficientBuffer) continue;
            if (error != 0) return false;

            var targets = new List<string>();
            var primaryTargets = new List<string>();
            var rotations = new List<uint>();
            for (var index = 0; index < pathCount; index++)
            {
                var path = paths[index];
                if (path.Target.Available == 0 || path.Source.ModeIndex >= modeCount) return false;
                var mode = modes[path.Source.ModeIndex];
                if (mode.Type != SourceMode) return false;

                var name = new TargetName
                {
                    Header = new DeviceInfoHeader
                    {
                        Type = GetTargetName,
                        Size = (uint)Marshal.SizeOf<TargetName>(),
                        Adapter = path.Target.Adapter,
                        Id = path.Target.Id,
                    },
                };
                if (DisplayConfigGetDeviceInfo(ref name) != 0) return false;
                // Virtual or forced targets can have no monitor interface path. Their
                // adapter/target pair is usable for comparisons within this session.
                var target = string.IsNullOrEmpty(name.DevicePath)
                    ? FormattableString.Invariant($"target:{path.Target.Adapter.High:X8}:{path.Target.Adapter.Low:X8}:{path.Target.Id}")
                    : name.DevicePath.ToUpperInvariant();
                targets.Add(target);
                // The desktop coordinate origin identifies the primary source.
                if (mode.X != 0 || mode.Y != 0) continue;
                if (mode.Width != primaryWidth || mode.Height != primaryHeight) return false;
                primaryTargets.Add(target);
                rotations.Add(path.Target.Rotation);
            }

            if (primaryTargets.Count == 0) return false;
            topology = string.Join('\n', targets.Order(StringComparer.Ordinal)) + "\n\n" +
                string.Join('\n', primaryTargets.Order(StringComparer.Ordinal));
            primaryRotation = string.Join(',', rotations.Distinct().Order());
            return true;
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterId
    {
        internal uint Low;
        internal int High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SourcePath
    {
        internal AdapterId Adapter;
        internal uint Id, ModeIndex, Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TargetPath
    {
        internal AdapterId Adapter;
        internal uint Id, ModeIndex, Technology, Rotation, Scaling;
        internal uint RefreshNumerator, RefreshDenominator, ScanOrder;
        internal int Available;
        internal uint Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayPath
    {
        internal SourcePath Source;
        internal TargetPath Target;
        internal uint Flags;
    }

    // DISPLAYCONFIG_MODE_INFO has a 48-byte native union at byte 16. Only
    // DISPLAYCONFIG_SOURCE_MODE is used here, so no target-mode fields are projected.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct DisplayMode
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(16)] internal int Width;
        [FieldOffset(20)] internal int Height;
        [FieldOffset(28)] internal int X;
        [FieldOffset(32)] internal int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoHeader
    {
        internal uint Type, Size;
        internal AdapterId Adapter;
        internal uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetName
    {
        internal DeviceInfoHeader Header;
        internal uint Flags, Technology;
        internal ushort Manufacturer, Product;
        internal uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string DevicePath;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DisplayPath[] paths,
        ref uint modeCount, [Out] DisplayMode[] modes, nint topology);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref TargetName name);
}
