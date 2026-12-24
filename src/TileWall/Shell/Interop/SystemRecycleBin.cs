using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace TileWall.Shell.Interop;

internal static class SystemRecycleBin
{
    private const string ClassId = "{645FF040-5081-101B-9F08-00AA002F954E}";
    public const string ParsingName = "shell:RecycleBinFolder";

    public static bool IsIdentity(string? value) =>
        string.Equals(value, ParsingName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "::" + ClassId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "shell:::" + ClassId, StringComparison.OrdinalIgnoreCase);

    public static bool? IsFull()
    {
        var info = new QueryInfo { Size = checked((uint)Marshal.SizeOf<QueryInfo>()) };
        return SHQueryRecycleBin(null, ref info) == 0 ? info.Items > 0 : null;
    }

    public static int Empty(nint ownerHwnd) => SHEmptyRecycleBin(ownerHwnd, null, 0);

    public static string? StateIcon(bool full)
    {
        var name = full ? "full" : "empty";
        using var current = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\CLSID\" + ClassId + @"\DefaultIcon");
        using var registered = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + ClassId + @"\DefaultIcon");
        return current?.GetValue(name) as string ?? registered?.GetValue(name) as string;
    }

    // shellapi.h only applies byte packing on 32-bit Windows. TileWall ships x64 and arm64.
    [StructLayout(LayoutKind.Sequential)]
    private struct QueryInfo
    {
        public uint Size;
        public long Bytes, Items;
    }

    [DllImport("shell32.dll", EntryPoint = "SHQueryRecycleBinW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHQueryRecycleBin(string? root, ref QueryInfo info);

    [DllImport("shell32.dll", EntryPoint = "SHEmptyRecycleBinW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHEmptyRecycleBin(nint hwnd, string? rootPath, uint flags);
}
