using System.Runtime.InteropServices;

namespace TileWall.Shell.Interop;

internal readonly record struct ShellItemChange(string? FirstPath, string? SecondPath, uint Event)
{
    public bool UpdatedDirectory => (Event & 0x00001000) != 0;
}

public sealed partial class ShellMessageHost
{
    private const int InterruptLevel = 0x0001;
    private const int ShellLevel = 0x0002;
    private const int RecursiveInterrupt = 0x1000;
    private const int NewDelivery = 0x8000;
    private const int DiskEvents = 0x0002381f;
    private const int AttributeChange = 0x00000800;
    private const int UpdateImage = 0x00008000;
    private const uint FileSystemPath = 0x80058000;
    private const uint FirstShellWatchMessage = 0x8340;
    private uint _nextShellWatchMessage = FirstShellWatchMessage;
    private readonly Dictionary<uint, ShellWatch> _shellWatches = [];

    // Call and dispose on the host thread. Windows requires one entry per registration.
    internal IDisposable WatchShellItems(IEnumerable<string> paths, bool recursively, Action<ShellItemChange> changed,
        bool watchImageUpdates = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_nextShellWatchMessage >= 0xc000) _nextShellWatchMessage = FirstShellWatchMessage;
        while (_shellWatches.ContainsKey(_nextShellWatchMessage)) _nextShellWatchMessage++;
        var message = _nextShellWatchMessage++;
        var registrations = new List<uint>();
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (SHParseDisplayName(path, IntPtr.Zero, out var pidl, 0, out _) < 0 || pidl == IntPtr.Zero) continue;
            try
            {
                var entry = new ChangeEntry { Pidl = pidl, Recursive = recursively };
                var sources = NewDelivery | ShellLevel | InterruptLevel | (recursively ? RecursiveInterrupt : 0);
                var id = SHChangeNotifyRegister(Hwnd, sources, DiskEvents | AttributeChange, message, 1, ref entry);
                if (id != 0) registrations.Add(id);
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
        }
        if (watchImageUpdates)
        {
            var globalEntry = new ChangeEntry { Pidl = IntPtr.Zero, Recursive = false };
            var id = SHChangeNotifyRegister(Hwnd, NewDelivery | ShellLevel, UpdateImage, message, 1, ref globalEntry);
            if (id != 0) registrations.Add(id);
        }
        var watch = new ShellWatch(this, message, registrations, changed);
        _shellWatches.Add(message, watch);
        return watch;
    }

    private bool DispatchShellItemChange(uint message, IntPtr change, IntPtr sender)
    {
        if (!_shellWatches.TryGetValue(message, out var watch)) return false;
        var memory = SHChangeNotification_Lock(change, unchecked((uint)sender.ToInt64()), out var items, out var evt);
        if (memory == IntPtr.Zero) return true;
        ShellItemChange result;
        try
        {
            if ((evt & UpdateImage) != 0)
            {
                // SHCNE_UPDATEIMAGE carries an image-list index rather than a PIDL pointer.
                result = new(null, null, evt);
            }
            else
            {
                if (items == IntPtr.Zero) return true;
                result = new(ReadPath(Marshal.ReadIntPtr(items)), ReadPath(Marshal.ReadIntPtr(items, IntPtr.Size)), evt);
            }
        }
        finally { SHChangeNotification_Unlock(memory); }
        watch.Changed(result);
        return true;
    }

    private static string? ReadPath(IntPtr pidl)
    {
        if (pidl == IntPtr.Zero) return null;
        if (SHGetNameFromIDList(pidl, FileSystemPath, out var name) < 0 || name == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(name); }
        finally { Marshal.FreeCoTaskMem(name); }
    }

    private void DisposeShellWatches()
    {
        foreach (var watch in _shellWatches.Values.ToArray()) watch.Dispose();
    }

    private sealed class ShellWatch(ShellMessageHost owner, uint message, List<uint> registrations,
        Action<ShellItemChange> changed) : IDisposable
    {
        public Action<ShellItemChange> Changed { get; } = changed;
        public void Dispose()
        {
            if (!ReferenceEquals(owner._shellWatches.GetValueOrDefault(message), this)) return;
            owner._shellWatches.Remove(message);
            foreach (var id in registrations) SHChangeNotifyDeregister(id);
            registrations.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChangeEntry
    {
        public IntPtr Pidl;
        [MarshalAs(UnmanagedType.Bool)] public bool Recursive;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr bind, out IntPtr pidl, uint mask, out uint attributes);
    [DllImport("shell32.dll")]
    private static extern int SHGetNameFromIDList(IntPtr pidl, uint sigdn, out IntPtr name);
    [DllImport("shell32.dll")]
    private static extern uint SHChangeNotifyRegister(IntPtr window, int sources, int events, uint message, int count,
        ref ChangeEntry entry);
    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHChangeNotifyDeregister(uint registration);
    [DllImport("shell32.dll")]
    private static extern IntPtr SHChangeNotification_Lock(IntPtr change, uint sender, out IntPtr items, out uint evt);
    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHChangeNotification_Unlock(IntPtr memory);
}
