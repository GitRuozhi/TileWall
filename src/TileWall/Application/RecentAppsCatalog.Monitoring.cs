using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using TileWall.Core.Shell;
using TileWall.Shell.Interop;
using Windows.ApplicationModel;

namespace TileWall.ApplicationModel;

internal sealed partial class RecentAppsCatalog
{
    private readonly object _monitorGate = new();
    private readonly HashSet<RegistrationRoot> _dirtyRegistrationRoots = [.. RegistrationRoots];
    private readonly HashSet<string> _dirtyExecutables = new(IdentityComparer);
    private HashSet<string> _registeredExecutables = new(IdentityComparer);
    private readonly List<RegistryWatch> _registryWatches = [];
    private IDisposable? _programsWatch;
    private PackageCatalog? _packageCatalog;
    private Action<bool, bool>? _requestSources;
    private DispatcherQueueTimer? _sourceSettle;
    private bool _programsChanged, _appsChanged;

    public event Action<string>? PackageChanged;

    internal void NotifyExecutableChanges(IEnumerable<string> paths)
    {
        var pending = false;
        lock (_monitorGate)
            foreach (var path in paths)
                if (_registeredExecutables.Contains(path)) pending |= _dirtyExecutables.Add(path);
        if (pending) RequestSources(programs: false, apps: false);
    }

    private HashSet<string> TakeDirtyExecutables()
    {
        lock (_monitorGate)
        {
            var paths = _dirtyExecutables.ToHashSet(IdentityComparer);
            _dirtyExecutables.Clear();
            return paths;
        }
    }

    private void StartMonitors(ShellMessageHost host, Action<bool, bool> requestSources)
    {
        _requestSources = requestSources;
        _sourceSettle = _dispatcher!.CreateTimer();
        _sourceSettle.IsRepeating = false;
        _sourceSettle.Interval = TimeSpan.FromMilliseconds(750);
        _sourceSettle.Tick += FlushSourceChanges;
        var known = new KnownFolderPaths();
        var paths = new[] { known.UserPrograms, known.CommonPrograms }.OfType<string>().Distinct(IdentityComparer);
        _programsWatch = host.WatchShellItems(paths, recursively: true, _ => RequestSources(programs: true, apps: false));
        foreach (var root in RegistrationRoots)
            if (RegistryWatch.Open(root, () =>
                {
                    MarkRegistryDirty(root);
                    RequestSources(programs: false, apps: false);
                }) is { } watch) _registryWatches.Add(watch);
        try
        {
            var catalog = PackageCatalog.OpenForCurrentUser();
            _packageCatalog = catalog;
            catalog.PackageInstalling += OnPackageInstalling;
            catalog.PackageUpdating += OnPackageUpdating;
            catalog.PackageUninstalling += OnPackageUninstalling;
        }
        catch (Exception ex) when (SourceReadFailure(ex))
        { AppLog.Warn("RecentApps", $"Package notifications unavailable: {ex.GetType().Name}"); }
    }

    private void StopMonitors()
    {
        if (_sourceSettle is { } settle)
        {
            settle.Stop();
            settle.Tick -= FlushSourceChanges;
            _sourceSettle = null;
        }
        _programsWatch?.Dispose();
        _programsWatch = null;
        foreach (var watch in _registryWatches) watch.Dispose();
        _registryWatches.Clear();
        if (_packageCatalog is { } catalog)
        {
            catalog.PackageInstalling -= OnPackageInstalling;
            catalog.PackageUpdating -= OnPackageUpdating;
            catalog.PackageUninstalling -= OnPackageUninstalling;
            _packageCatalog = null;
        }
        _requestSources = null;
    }

    private void FlushSourceChanges(DispatcherQueueTimer sender, object args)
    {
        var programs = _programsChanged;
        var apps = _appsChanged;
        _programsChanged = _appsChanged = false;
        _requestSources?.Invoke(programs, apps);
    }

    private void RequestSources(bool programs, bool apps, string? packageFamily = null)
    {
        if (_stopping.IsCancellationRequested) return;
        _dispatcher?.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_stopping.IsCancellationRequested) return;
            if (packageFamily is not null) PackageChanged?.Invoke(packageFamily);
            _programsChanged |= programs;
            _appsChanged |= apps;
            if (_sourceSettle is { } settle)
            {
                settle.Stop();
                settle.Start();
            }
        });
    }

    private void OnPackageInstalling(PackageCatalog sender, PackageInstallingEventArgs args)
    {
        if (args.IsComplete && args.ErrorCode is null && !args.Package.IsFramework && !args.Package.IsResourcePackage)
            RequestSources(programs: false, apps: true, args.Package.Id.FamilyName);
    }

    private void OnPackageUpdating(PackageCatalog sender, PackageUpdatingEventArgs args)
    {
        if (!args.IsComplete || args.ErrorCode is not null || args.TargetPackage.IsFramework ||
            args.TargetPackage.IsResourcePackage || _stopping.IsCancellationRequested) return;
        RequestSources(programs: false, apps: true, args.TargetPackage.Id.FamilyName);
    }

    private void OnPackageUninstalling(PackageCatalog sender, PackageUninstallingEventArgs args)
    {
        if (args.IsComplete && args.ErrorCode is null && !args.Package.IsFramework && !args.Package.IsResourcePackage)
            RequestSources(programs: false, apps: true, args.Package.Id.FamilyName);
    }

    private IEnumerable<RegistrationRoot> DirtyRegistrationRoots()
    {
        RegistrationRoot[] roots;
        lock (_monitorGate) roots = _dirtyRegistrationRoots.ToArray();
        foreach (var root in roots)
        {
            lock (_monitorGate) _dirtyRegistrationRoots.Remove(root);
            yield return root;
        }
    }

    private void MarkRegistryDirty(RegistrationRoot root)
    { lock (_monitorGate) _dirtyRegistrationRoots.Add(root); }

    private sealed class RegistryWatch(RegistrationRoot root, Action changed) : IDisposable
    {
        private const uint ChangeName = 1, ChangeValue = 4, ThreadAgnostic = 0x10000000;
        private readonly AutoResetEvent _signal = new(false);
        private readonly object _sync = new();
        private RegisteredWaitHandle? _wait;
        private RegistryKey? _key;
        private bool _disposed;

        public static RegistryWatch? Open(RegistrationRoot root, Action changed)
        {
            var watch = new RegistryWatch(root, changed);
            if (watch.Arm()) return watch;
            watch.Dispose();
            return null;
        }

        private bool Arm()
        {
            try
            {
                _key?.Dispose();
                _signal.Reset();
                using var hive = RegistryKey.OpenBaseKey(root.Hive, root.View);
                _key = hive.OpenSubKey(UninstallPath);
                var watchSubtree = _key is not null;
                _key ??= hive.OpenSubKey(UninstallPath[..UninstallPath.LastIndexOf('\\')]);
                if (_key is null || RegNotifyChangeKeyValue(_key.Handle, watchSubtree,
                    ThreadAgnostic | ChangeName | (watchSubtree ? ChangeValue : 0), _signal.SafeWaitHandle, true) != 0) return false;
                _wait = ThreadPool.RegisterWaitForSingleObject(_signal, (_, _) => OnChanged(), null,
                    Timeout.Infinite, executeOnlyOnce: true);
                return true;
            }
            catch (Exception ex) when (SourceReadFailure(ex))
            {
                AppLog.Warn("RecentApps", $"Install registration notification unavailable: {ex.GetType().Name}");
                return false;
            }
        }

        private void OnChanged()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _wait = null;
                _ = Arm();
            }
            changed();
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _wait?.Unregister(null);
                _key?.Dispose();
                _signal.Dispose();
            }
        }

        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle hKey,
            [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, uint filter, SafeWaitHandle eventHandle,
            [MarshalAs(UnmanagedType.Bool)] bool asynchronous);
    }
}
