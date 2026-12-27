using Microsoft.UI.Dispatching;
using TileWall.Core.LiveTiles;
using TileWall.Core.Shell;
using TileWall.Core.Wall;

namespace TileWall.ApplicationModel.LiveTiles;

/// <summary>Main-instance coordinator for Windows Live Tile snapshots, visible-only watching, and expiry timers.</summary>
internal sealed class LiveTileCoordinator : IDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _debounceTimer;
    private readonly DispatcherQueueTimer _expiryTimer;
    private readonly Dictionary<string, LiveTileSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _resolvedImages = new(StringComparer.Ordinal);

    private FileSystemWatcher? _wpnWatcher;
    private CancellationTokenSource? _refreshCts;
    private WallDocument? _document;
    private bool _visible;
    private bool _disposed;
    private long _refreshGeneration;

    internal event Action? Changed;
    internal Func<TileMember, string?>? ResolvePackagedAumid { get; set; }

    internal LiveTileCoordinator(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _debounceTimer = dispatcher.CreateTimer();
        _debounceTimer.Interval = TimeSpan.FromMilliseconds(400);
        _debounceTimer.IsRepeating = false;
        _debounceTimer.Tick += (_, _) => QueueRefresh();

        _expiryTimer = dispatcher.CreateTimer();
        _expiryTimer.IsRepeating = false;
        _expiryTimer.Tick += (_, _) => QueueRefresh();
    }

    internal LiveTileSnapshot? SnapshotFor(string memberId)
    {
        if (_document is not { Settings.LiveTilesEnabled: true }) return null;
        return _snapshots.TryGetValue(memberId, out var snap) && !snap.IsEmpty ? snap : null;
    }

    internal string? ResolveImagePath(string appIdentity, string? sourceUri)
    {
        if (string.IsNullOrWhiteSpace(sourceUri)) return null;
        var key = appIdentity + "\0" + sourceUri;
        if (_resolvedImages.TryGetValue(key, out var cached)) return cached;
        var resolved = LiveTileImageResolver.TryResolveLocalImagePath(appIdentity, sourceUri);
        if (_resolvedImages.Count < 512)
            _resolvedImages[key] = resolved;
        return resolved;
    }

    internal void Synchronize(WallDocument? document, bool visible)
    {
        if (_disposed) return;
        var wasVisible = _visible;
        var previousSettings = _document?.Settings;
        _document = document;
        _visible = visible;

        var enabled = document?.Settings.LiveTilesEnabled == true;
        if (!visible || !enabled)
        {
            StopWatching();
            CancelInFlightRefresh();
            if (!enabled && _snapshots.Count > 0)
            {
                _snapshots.Clear();
                _resolvedImages.Clear();
                Changed?.Invoke();
            }
            return;
        }

        EnsureWatching();
        var settingsChanged = previousSettings is null ||
            previousSettings.LiveTilesEnabled != document!.Settings.LiveTilesEnabled;
        if (!wasVisible || settingsChanged || _snapshots.Count == 0)
        {
            QueueRefresh();
        }
        else
        {
            // Prune snapshots for removed or individually disabled tiles immediately.
            PruneStaleSnapshots(document!);
            ScheduleDebouncedRefresh();
        }
    }

    internal void RefreshNow()
    {
        if (_disposed || !_visible || _document is not { Settings.LiveTilesEnabled: true }) return;
        QueueRefresh();
    }

    private void PruneStaleSnapshots(WallDocument document)
    {
        var eligibleIds = new HashSet<string>(
            document.Lanes.SelectMany(l => l.Groups).SelectMany(g => g.Members)
                .Where(LiveTileIdentityMatcher.IsEligibleTile)
                .Select(m => m.Id),
            StringComparer.Ordinal);
        var removed = false;
        foreach (var id in _snapshots.Keys.Where(id => !eligibleIds.Contains(id)).ToArray())
        {
            _snapshots.Remove(id);
            removed = true;
        }
        if (removed) Changed?.Invoke();
    }

    private void EnsureWatching()
    {
        if (_wpnWatcher is not null) return;
        var dir = Path.GetDirectoryName(WpnDatabaseLiveTileSource.DefaultDatabasePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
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
            AppLog.Trace("LiveTiles", $"WPN watcher skipped: {ex.Message}");
        }
    }

    private void StopWatching()
    {
        _debounceTimer.Stop();
        _expiryTimer.Stop();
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
        if (_disposed || !_visible || _document is not { Settings.LiveTilesEnabled: true } doc) return;
        CancelInFlightRefresh();

        var candidates = CollectEligibleCandidates(doc);
        if (candidates.Count == 0)
        {
            if (_snapshots.Count > 0)
            {
                _snapshots.Clear();
                Changed?.Invoke();
            }
            _expiryTimer.Stop();
            return;
        }

        var generation = Interlocked.Increment(ref _refreshGeneration);
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        var token = cts.Token;

        _ = Task.Run(() =>
        {
            try
            {
                var nowUtc = DateTimeOffset.UtcNow;
                var bootUtc = nowUtc.AddMilliseconds(-Environment.TickCount64);
                var wpnSnapshots = WpnDatabaseLiveTileSource.ReadSnapshots(
                    candidates, token, nowUtcOverride: nowUtc, bootUtcOverride: bootUtc);

                var merged = new Dictionary<string, LiveTileSnapshot>(wpnSnapshots, StringComparer.Ordinal);

                // Pre-resolve local image paths off the UI thread so rendering never blocks on PackageManager or disk checks.
                var resolvedImages = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var snap in merged.Values)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var entry in snap.Entries)
                    {
                        foreach (var binding in entry.Bindings)
                        {
                            ResolveBindingImages(snap.AppIdentity, binding, resolvedImages);
                        }
                    }
                }

                if (token.IsCancellationRequested) return;
                _dispatcher.TryEnqueue(() => ApplySnapshots(generation, merged, resolvedImages));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Trace("LiveTiles", $"Refresh failed gracefully: {ex.GetType().Name}: {ex.Message}");
            }
        }, token);
    }

    private static void ResolveBindingImages(
        string appIdentity,
        LiveTileBinding binding,
        Dictionary<string, string?> cache)
    {
        void Resolve(LiveTileImageNode? img)
        {
            if (img is null || string.IsNullOrWhiteSpace(img.Source)) return;
            var key = appIdentity + "\0" + img.Source;
            if (!cache.ContainsKey(key))
                cache[key] = LiveTileImageResolver.TryResolveLocalImagePath(appIdentity, img.Source);
        }
        void Walk(IReadOnlyList<LiveTileNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node is LiveTileImageNode img) Resolve(img);
                else if (node is LiveTileGroupNode group)
                    foreach (var sub in group.Subgroups) Walk(sub.Children);
            }
        }
        Resolve(binding.BackgroundImage);
        Resolve(binding.PeekImage);
        Walk(binding.Children);
    }

    private void ApplySnapshots(
        long generation,
        Dictionary<string, LiveTileSnapshot> nextSnapshots,
        Dictionary<string, string?> nextResolvedImages)
    {
        if (_disposed || !_visible || generation != _refreshGeneration ||
            _document is not { Settings.LiveTilesEnabled: true })
            return;

        _resolvedImages.Clear();
        foreach (var (k, v) in nextResolvedImages)
            _resolvedImages[k] = v;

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
        if (changed) Changed?.Invoke();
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

    private Dictionary<string, IReadOnlyList<string>> CollectEligibleCandidates(WallDocument document)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var member in document.Lanes.SelectMany(l => l.Groups).SelectMany(g => g.Members))
        {
            if (!LiveTileIdentityMatcher.IsEligibleTile(member) || member is not TileMember tile)
                continue;
            var ids = LiveTileIdentityMatcher.CollectCandidateHandlerIds(tile,
                resolvedPackagedAumid: ResolvePackagedAumid?.Invoke(tile));
            if (ids.Count > 0)
                map[tile.Id] = ids;
        }
        return map;
    }

    private static bool SnapshotEquivalent(LiveTileSnapshot left, LiveTileSnapshot right)
    {
        if (!string.Equals(left.AppIdentity, right.AppIdentity, StringComparison.OrdinalIgnoreCase)) return false;
        if (!Equals(left.Badge, right.Badge)) return false;
        if (left.Entries.Count != right.Entries.Count) return false;
        for (var i = 0; i < left.Entries.Count; i++)
        {
            var a = left.Entries[i];
            var b = right.Entries[i];
            if (a.Id != b.Id || a.ArrivalUtc != b.ArrivalUtc || a.Order != b.Order || a.Bindings.Count != b.Bindings.Count)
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
        _snapshots.Clear();
        _resolvedImages.Clear();
    }
}
