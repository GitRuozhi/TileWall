using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using TileWall.Core.Notifications;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Shell.Interop;

namespace TileWall.ApplicationModel.Notifications;

/// <summary>Main-instance coordinator for native tile Windows Toast notifications (dual-channel, visible-only, strictly in-memory).</summary>
internal sealed class ToastNotificationCoordinator : IDisposable
{
    private sealed record TileIdentityInput(string MemberId, string? TargetInput, string? ManagedEntryPath, string? AppsFolderAumid);
    private sealed record CachedShortcutIdentity(string Path, long LastWriteTicks, string? Aumid, string? LinkedTargetPath);

    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _debounceTimer;
    private readonly DispatcherQueueTimer _expiryTimer;
    private readonly DispatcherQueueTimer _relativeTimeTimer;
    private readonly UserNotificationListenerToastSource _storeSource = new();
    private readonly Dictionary<string, ToastNotificationSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedShortcutIdentity> _shortcutCache = new(StringComparer.Ordinal);
    private readonly object _lookupSync = new();

    private IReadOnlyDictionary<string, string>? _startMenuExeToAumid;
    private IReadOnlyDictionary<string, string>? _registryExeToAumid;
    private IReadOnlySet<string>? _registeredHandlers;
    private FileSystemWatcher? _wpnWatcher;
    private CancellationTokenSource? _refreshCts;
    private WallDocument? _document;
    private bool _visible;
    private bool _disposed;
    private long _refreshGeneration;

    internal event Action? Changed;
    internal event Action? RelativeTimeTick;

    internal Func<TileMember, string?>? ResolveAppsFolderAumid { get; set; }
    internal Func<TileMember, string?>? ResolveManagedEntryPath { get; set; }

    internal ToastNotificationCoordinator(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;

        _debounceTimer = dispatcher.CreateTimer();
        _debounceTimer.Interval = TimeSpan.FromMilliseconds(350);
        _debounceTimer.IsRepeating = false;
        _debounceTimer.Tick += (_, _) => QueueRefresh();

        _expiryTimer = dispatcher.CreateTimer();
        _expiryTimer.IsRepeating = false;
        _expiryTimer.Tick += (_, _) => QueueRefresh();

        _relativeTimeTimer = dispatcher.CreateTimer();
        _relativeTimeTimer.Interval = TimeSpan.FromSeconds(30);
        _relativeTimeTimer.IsRepeating = true;
        _relativeTimeTimer.Tick += (_, _) =>
        {
            if (!_disposed && _visible && _snapshots.Count > 0)
                RelativeTimeTick?.Invoke();
        };
    }

    internal static bool IsPackagedBuild => UserNotificationListenerToastSource.IsPackagedBuild;

    internal StoreNotificationAccessState GetStoreAccessStatus() => _storeSource.GetAccessStatus();

    internal async Task<StoreNotificationAccessState> RequestStoreAccessAsync()
    {
        var state = await _storeSource.RequestAccessAsync();
        if (!_disposed && _visible && _document?.Settings.SystemNotificationsEnabled == true)
        {
            if (state == StoreNotificationAccessState.Allowed)
                _storeSource.SubscribeChanged(OnStoreNotificationChanged);
            QueueRefresh();
        }
        return state;
    }

    internal ToastNotificationSnapshot? SnapshotFor(string memberId)
    {
        if (_document is not { Settings.SystemNotificationsEnabled: true }) return null;
        return _snapshots.TryGetValue(memberId, out var snap) && !snap.IsEmpty ? snap : null;
    }

    /// <summary>Determines whether a tile target maps to a Windows notification-capable app (official AUMID or registered NotificationHandler).</summary>
    internal Task<bool> SupportsNotificationsAsync(
        TileMember tile,
        string? targetInput,
        string? shortcutPath,
        CancellationToken token = default)
    {
        var appsFolderAumid = ResolveAppsFolderAumid?.Invoke(tile);
        var managedEntryPath = shortcutPath ?? ResolveManagedEntryPath?.Invoke(tile);
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();

            // 1. Packaged MSIX/UWP AppsFolder target (always has "PFN!AppId")
            var normalizedTarget = targetInput?.Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(appsFolderAumid) && appsFolderAumid.Contains('!'))
                return true;
            if (!string.IsNullOrWhiteSpace(normalizedTarget) &&
                normalizedTarget.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase) &&
                normalizedTarget.Contains('!'))
                return true;

            // 2. Explicit .lnk PKEY_AppUserModel_ID or linked .exe target
            string? explicitAumid = appsFolderAumid;
            string? linkedTarget = null;
            if (!string.IsNullOrWhiteSpace(managedEntryPath) &&
                managedEntryPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                var observed = ShellItemCatalog.ReadShortcutNotificationIdentity(managedEntryPath);
                if (!string.IsNullOrWhiteSpace(observed.AppUserModelId))
                    return true;
                linkedTarget = observed.LinkedTargetPath;
            }

            // 3. Official Start Menu EXE->AUMID, HKCU AppUserModelId, or registered Windows NotificationHandler
            var (startMenuMap, registryMap) = EnsureOfficialIdentityLookups(token);
            var handlers = EnsureRegisteredHandlers();
            var normalizedExe = ToastIdentityMatcher.NormalizeExecutablePath(linkedTarget) ??
                                ToastIdentityMatcher.NormalizeExecutablePath(normalizedTarget);

            if (normalizedExe is not null)
            {
                if (startMenuMap.ContainsKey(normalizedExe) || registryMap.ContainsKey(normalizedExe))
                    return true;
                if (handlers.Contains(normalizedExe))
                    return true;
            }

            var keys = ToastIdentityMatcher.CollectCandidateKeys(
                targetInput: normalizedTarget,
                resolvedTargetPath: linkedTarget,
                explicitShortcutAumid: explicitAumid,
                startMenuExeToAumid: startMenuMap,
                registryExeToAumid: registryMap);
            foreach (var key in keys)
            {
                if (handlers.Contains(key))
                    return true;
            }
            return false;
        }, token);
    }

    private IReadOnlySet<string> EnsureRegisteredHandlers()
    {
        lock (_lookupSync)
        {
            if (_registeredHandlers is not null) return _registeredHandlers;
        }
        var loaded = WpnDatabaseToastSource.ReadRegisteredHandlers();
        lock (_lookupSync)
        {
            _registeredHandlers ??= loaded;
            return _registeredHandlers;
        }
    }

    internal void Synchronize(WallDocument? document, bool visible)
    {
        if (_disposed) return;
        var wasVisible = _visible;
        var previousSettings = _document?.Settings;
        _document = document;
        _visible = visible;

        var enabled = document?.Settings.SystemNotificationsEnabled == true;
        if (!visible || !enabled)
        {
            StopWatching();
            CancelInFlightRefresh();
            if (!enabled && _snapshots.Count > 0)
            {
                _snapshots.Clear();
                Changed?.Invoke();
            }
            return;
        }

        EnsureWatching();
        var collectionJustEnabled = previousSettings is null || !previousSettings.SystemNotificationsEnabled;
        if (!wasVisible || collectionJustEnabled || _snapshots.Count == 0)
        {
            QueueRefresh();
        }
        else
        {
            PruneRemovedMembers(document!);
            ScheduleDebouncedRefresh();
        }
    }

    internal void RefreshNow()
    {
        if (_disposed || !_visible || _document is not { Settings.SystemNotificationsEnabled: true }) return;
        QueueRefresh();
    }

    private void PruneRemovedMembers(WallDocument document)
    {
        var ids = new HashSet<string>(
            document.Lanes.SelectMany(l => l.Groups).SelectMany(g => g.Members)
                .OfType<TileMember>()
                .Where(m => !m.NotificationsMuted)
                .Select(m => m.Id),
            StringComparer.Ordinal);
        var removed = false;
        foreach (var id in _snapshots.Keys.Where(id => !ids.Contains(id)).ToArray())
        {
            _snapshots.Remove(id);
            removed = true;
        }
        if (removed)
        {
            UpdateRelativeTimeTimer();
            Changed?.Invoke();
        }
    }

    private void EnsureWatching()
    {
        if (UserNotificationListenerToastSource.IsPackagedBuild &&
            _storeSource.GetAccessStatus() == StoreNotificationAccessState.Allowed)
        {
            _storeSource.SubscribeChanged(OnStoreNotificationChanged);
        }

        if (_wpnWatcher is null)
        {
            var dir = Path.GetDirectoryName(WpnDatabaseToastSource.DefaultDatabasePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                try
                {
                    var watcher = new FileSystemWatcher(dir, "wpndatabase.db*")
                    {
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                        IncludeSubdirectories = false,
                        EnableRaisingEvents = true,
                    };
                    watcher.Changed += OnWpnFileChanged;
                    watcher.Created += OnWpnFileChanged;
                    watcher.Renamed += OnWpnFileChanged;
                    _wpnWatcher = watcher;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    AppLog.Trace("ToastNotifications", $"WPN watcher skipped: {ex.Message}");
                }
            }
        }
        UpdateRelativeTimeTimer();
    }

    private void StopWatching()
    {
        _debounceTimer.Stop();
        _expiryTimer.Stop();
        _relativeTimeTimer.Stop();
        _storeSource.UnsubscribeChanged();
        if (_wpnWatcher is not null)
        {
            try
            {
                _wpnWatcher.EnableRaisingEvents = false;
                _wpnWatcher.Changed -= OnWpnFileChanged;
                _wpnWatcher.Created -= OnWpnFileChanged;
                _wpnWatcher.Renamed -= OnWpnFileChanged;
                _wpnWatcher.Dispose();
            }
            catch (Exception) { }
            _wpnWatcher = null;
        }
    }

    private void OnStoreNotificationChanged()
    {
        if (_disposed || !_visible) return;
        _dispatcher.TryEnqueue(ScheduleDebouncedRefresh);
    }

    private void OnWpnFileChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed || !_visible) return;
        _dispatcher.TryEnqueue(ScheduleDebouncedRefresh);
    }

    private void ScheduleDebouncedRefresh()
    {
        if (_disposed || !_visible) return;
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private void CancelInFlightRefresh()
    {
        var previous = Interlocked.Exchange(ref _refreshCts, null);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
            previous.Dispose();
        }
    }

    private void QueueRefresh()
    {
        if (_disposed || !_visible || _document is not { Settings.SystemNotificationsEnabled: true } doc) return;
        CancelInFlightRefresh();

        var tileInputs = CollectTileInputs(doc);
        if (tileInputs.Count == 0)
        {
            if (_snapshots.Count > 0)
            {
                _snapshots.Clear();
                UpdateRelativeTimeTimer();
                Changed?.Invoke();
            }
            _expiryTimer.Stop();
            return;
        }

        var generation = Interlocked.Increment(ref _refreshGeneration);
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                var (startMenuMap, registryMap) = EnsureOfficialIdentityLookups(token);
                var memberCandidates = BuildMemberCandidates(tileInputs, startMenuMap, registryMap, token);
                if (memberCandidates.Count == 0)
                {
                    if (!token.IsCancellationRequested)
                        _dispatcher.TryEnqueue(() => ApplySnapshots(generation, new Dictionary<string, ToastNotificationSnapshot>(StringComparer.Ordinal)));
                    return;
                }

                var nowUtc = DateTimeOffset.UtcNow;
                var bootUtc = nowUtc.AddMilliseconds(-Environment.TickCount64);
                var merged = new Dictionary<string, ToastNotificationSnapshot>(StringComparer.Ordinal);

                // Primary channel: official Store MSIX UserNotificationListener when packaged & allowed.
                if (UserNotificationListenerToastSource.IsPackagedBuild &&
                    _storeSource.GetAccessStatus() == StoreNotificationAccessState.Allowed)
                {
                    var storeResults = await _storeSource.ReadSnapshotsAsync(memberCandidates, nowUtc, bootUtc, token);
                    foreach (var (id, snap) in storeResults)
                        merged[id] = snap;
                }

                // Fallback channel: non-Store builds, unauthorized Store builds, or tiles missed by Store listener.
                if (merged.Count < memberCandidates.Count)
                {
                    Dictionary<string, IReadOnlyList<string>> remaining;
                    if (merged.Count == 0)
                    {
                        remaining = memberCandidates;
                    }
                    else
                    {
                        remaining = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                        foreach (var (id, keys) in memberCandidates)
                            if (!merged.ContainsKey(id)) remaining[id] = keys;
                    }

                    var wpnResults = WpnDatabaseToastSource.ReadSnapshots(
                        remaining, token, nowUtcOverride: nowUtc, bootUtcOverride: bootUtc);
                    foreach (var (id, snap) in wpnResults)
                        merged.TryAdd(id, snap);
                }

                if (token.IsCancellationRequested) return;
                _dispatcher.TryEnqueue(() => ApplySnapshots(generation, merged));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Trace("ToastNotifications", $"Refresh degraded gracefully: {ex.GetType().Name}: {ex.Message}");
            }
        }, token);
    }

    private List<TileIdentityInput> CollectTileInputs(WallDocument document)
    {
        var list = new List<TileIdentityInput>();
        foreach (var member in document.Lanes.SelectMany(l => l.Groups).SelectMany(g => g.Members))
        {
            if (member is not TileMember tile || tile.NotificationsMuted) continue;
            var entryPath = ResolveManagedEntryPath?.Invoke(tile);
            var appsFolderAumid = ResolveAppsFolderAumid?.Invoke(tile);
            list.Add(new TileIdentityInput(tile.Id, tile.TargetInput, entryPath, appsFolderAumid));
        }
        return list;
    }

    private (IReadOnlyDictionary<string, string> StartMenu, IReadOnlyDictionary<string, string> Registry)
        EnsureOfficialIdentityLookups(CancellationToken token)
    {
        lock (_lookupSync)
        {
            if (_startMenuExeToAumid is not null && _registryExeToAumid is not null)
                return (_startMenuExeToAumid, _registryExeToAumid);
        }

        var startMenu = ShellItemCatalog.ScanStartMenuExecutableAumids(token);
        var registry = ReadHkcuAppUserModelIdExecutableMap();

        lock (_lookupSync)
        {
            _startMenuExeToAumid ??= startMenu;
            _registryExeToAumid ??= registry;
            return (_startMenuExeToAumid, _registryExeToAumid);
        }
    }

    private Dictionary<string, IReadOnlyList<string>> BuildMemberCandidates(
        List<TileIdentityInput> inputs,
        IReadOnlyDictionary<string, string> startMenuMap,
        IReadOnlyDictionary<string, string> registryMap,
        CancellationToken token)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            token.ThrowIfCancellationRequested();
            string? explicitAumid = input.AppsFolderAumid;
            string? linkedTarget = null;

            if (!string.IsNullOrWhiteSpace(input.ManagedEntryPath) &&
                input.ManagedEntryPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                var (lnkAumid, lnkTarget) = ReadCachedShortcutIdentity(input.MemberId, input.ManagedEntryPath);
                explicitAumid ??= lnkAumid;
                linkedTarget = lnkTarget;
            }

            var keys = ToastIdentityMatcher.CollectCandidateKeys(
                targetInput: input.TargetInput,
                resolvedTargetPath: linkedTarget,
                explicitShortcutAumid: explicitAumid,
                startMenuExeToAumid: startMenuMap,
                registryExeToAumid: registryMap);
            if (keys.Count > 0)
                result[input.MemberId] = keys;
        }
        return result;
    }

    private (string? Aumid, string? LinkedTargetPath) ReadCachedShortcutIdentity(string memberId, string shortcutPath)
    {
        long ticks = 0;
        try
        {
            if (!File.Exists(shortcutPath)) return (null, null);
            ticks = File.GetLastWriteTimeUtc(shortcutPath).Ticks;
        }
        catch (Exception) { return (null, null); }

        lock (_lookupSync)
        {
            if (_shortcutCache.TryGetValue(memberId, out var cached) &&
                string.Equals(cached.Path, shortcutPath, StringComparison.OrdinalIgnoreCase) &&
                cached.LastWriteTicks == ticks)
            {
                return (cached.Aumid, cached.LinkedTargetPath);
            }
        }

        var observed = ShellItemCatalog.ReadShortcutNotificationIdentity(shortcutPath);
        lock (_lookupSync)
        {
            _shortcutCache[memberId] = new CachedShortcutIdentity(shortcutPath, ticks, observed.AppUserModelId, observed.LinkedTargetPath);
        }
        return observed;
    }

    private static IReadOnlyDictionary<string, string> ReadHkcuAppUserModelIdExecutableMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Software\Classes\AppUserModelId");
            if (root is null) return map;
            foreach (var aumid in root.GetSubKeyNames())
            {
                if (string.IsNullOrWhiteSpace(aumid)) continue;
                try
                {
                    using var sub = root.OpenSubKey(aumid);
                    if (sub is null) continue;
                    // Some Win32 apps register IconUri pointing to their .exe or IconResource.
                    var iconUri = sub.GetValue("IconUri") as string;
                    var normalized = ToastIdentityMatcher.NormalizeExecutablePath(iconUri);
                    if (normalized is not null)
                        map.TryAdd(normalized, aumid.Trim());
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
        return map;
    }

    private void ApplySnapshots(long generation, Dictionary<string, ToastNotificationSnapshot> nextSnapshots)
    {
        if (_disposed || !_visible || generation != _refreshGeneration ||
            _document is not { Settings.SystemNotificationsEnabled: true })
            return;

        var changed = _snapshots.Count != nextSnapshots.Count;
        if (!changed)
        {
            foreach (var (id, next) in nextSnapshots)
            {
                if (!_snapshots.TryGetValue(id, out var prev) || !SnapshotEquivalent(prev, next))
                {
                    changed = true;
                    break;
                }
            }
        }

        _snapshots.Clear();
        foreach (var (id, snap) in nextSnapshots)
            _snapshots[id] = snap;

        ScheduleExpiryTimer();
        UpdateRelativeTimeTimer();
        if (changed) Changed?.Invoke();
    }

    private void UpdateRelativeTimeTimer()
    {
        if (!_disposed && _visible && _snapshots.Count > 0)
        {
            if (!_relativeTimeTimer.IsRunning) _relativeTimeTimer.Start();
        }
        else
        {
            _relativeTimeTimer.Stop();
        }
    }

    private void ScheduleExpiryTimer()
    {
        _expiryTimer.Stop();
        if (!_visible) return;
        DateTimeOffset? earliest = null;
        foreach (var snap in _snapshots.Values)
            if (snap.NextExpiryUtc is { } exp && (earliest is null || exp < earliest.Value))
                earliest = exp;
        if (earliest is null) return;
        var delay = earliest.Value - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(500);
        if (delay < TimeSpan.FromSeconds(1)) delay = TimeSpan.FromSeconds(1);
        if (delay > TimeSpan.FromHours(6)) delay = TimeSpan.FromHours(6);
        _expiryTimer.Interval = delay;
        _expiryTimer.Start();
    }

    private static bool SnapshotEquivalent(ToastNotificationSnapshot left, ToastNotificationSnapshot right)
    {
        if (!string.Equals(left.AppIdentity, right.AppIdentity, StringComparison.OrdinalIgnoreCase)) return false;
        if (left.TotalCount != right.TotalCount || left.Items.Count != right.Items.Count) return false;
        for (var i = 0; i < left.Items.Count; i++)
        {
            var a = left.Items[i];
            var b = right.Items[i];
            if (a.Id != b.Id || a.ArrivalUtc != b.ArrivalUtc || a.Title != b.Title || a.Body != b.Body)
                return false;
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatching();
        CancelInFlightRefresh();
        _storeSource.Dispose();
        _snapshots.Clear();
    }
}
