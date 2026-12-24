using System.Text.Json;
using TileWall.Core.Configuration;
using TileWall.Core.Shell;
using TileWall.Core.Storage;

namespace TileWall.ApplicationModel;

internal sealed partial class RecentAppsCatalog
{
    private const int CacheVersion = 2;
    private const int VisibleCacheVersion = 1;
    private const int MaximumRecordCount = 50000;
    private const int MaximumFileBytes = 16 * 1024 * 1024;
    private const int MaximumVisibleBytes = 4 * 1024 * 1024;

    /// <summary>Publishes the last display list before the slower source scan finishes.</summary>
    internal async Task RestoreVisibleAsync()
    {
        try
        {
            var cached = await Task.Run(ReadVisibleCache, _stopping.Token).ConfigureAwait(false);
            if (cached.Count == 0 || _stopping.IsCancellationRequested) return;
            var now = DateTimeOffset.UtcNow;
            var cutoff = now - TimeSpan.FromDays(_displayDays);
            var display = cached
                .Where(item => item.RecentAt >= cutoff && item.RecentAt <= now)
                .OrderByDescending(item => item.RecentAt)
                .Select(item => item.Entry with { RecentAt = item.RecentAt })
                .Take(VisibleCapacity).ToArray();
            if (display.Length == 0) return;
            _dispatcher?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_stopping.IsCancellationRequested || _published != 0 || _visibleEntries.Count != 0) return;
                _visibleEntries = display;
                Changed?.Invoke();
            });
        }
        catch (Exception ex) when (SourceReadFailure(ex) || ex is JsonException)
        { AppLog.Warn("RecentApps", $"Cached recently added display ignored: {ex.GetType().Name}"); }
    }

    private IReadOnlyList<VisibleEntry> ReadVisibleCache()
    {
        try
        {
            var paths = new WallStoragePaths(new LocalFileStore(), _dataRoot);
            var path = paths.Under("Cache", "RecentApps", "visible.json");
            paths.Guard(path);
            if (!File.Exists(path)) return [];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < 1 or > MaximumVisibleBytes) return [];
            var saved = JsonSerializer.Deserialize<VisibleCache>(stream);
            paths.Guard(path);
            if (saved is not { Version: VisibleCacheVersion, Entries.Count: > 0 and <= VisibleCapacity } ||
                saved.Entries.Any(item => item is null || item.Entry is null || item.Entry.Identity is null ||
                    !ValidRequiredText(item.Entry.Name) || !ValidRequiredText(item.Entry.Key)))
                return [];
            return saved.Entries;
        }
        catch (Exception ex) when (SourceReadFailure(ex) || ex is JsonException) { return []; }
    }

    private bool TrySaveVisibleCache(IReadOnlyList<NativeImportEntry> display)
    {
        string? temporary = null;
        try
        {
            var entries = display.Where(entry => entry.RecentAt is not null)
                .Select(entry => new VisibleEntry(entry, entry.RecentAt!.Value)).ToArray();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new VisibleCache(VisibleCacheVersion, entries));
            if (bytes.Length > MaximumVisibleBytes) return false;
            var paths = new WallStoragePaths(new LocalFileStore(), _dataRoot);
            var path = paths.Under("Cache", "RecentApps", "visible.json");
            paths.Guard(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            paths.Guard(path);
            temporary = paths.Under("Cache", "RecentApps", Guid.NewGuid().ToString("N") + ".visible.tmp");
            paths.Guard(temporary);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            paths.Guard(temporary);
            paths.Guard(path);
            File.Move(temporary, path, overwrite: true);
            temporary = null;
            return true;
        }
        catch (Exception ex) when (SourceReadFailure(ex))
        { AppLog.Warn("RecentApps", $"Cached recently added display write deferred: {ex.GetType().Name}"); }
        finally
        {
            if (temporary is not null)
                try
                {
                    new WallStoragePaths(new LocalFileStore(), _dataRoot).Guard(temporary);
                    File.Delete(temporary);
                }
                catch (Exception ex) when (SourceReadFailure(ex)) { }
        }
        return false;
    }

    private sealed record VisibleCache(int Version, IReadOnlyList<VisibleEntry> Entries);
    private sealed record VisibleEntry(NativeImportEntry Entry, DateTimeOffset RecentAt);

    private Snapshot ReadSnapshot()
    {
        try
        {
            var paths = new WallStoragePaths(new LocalFileStore(), _dataRoot);
            var path = paths.Under("Cache", "RecentApps", "index.json");
            paths.Guard(path);
            if (!File.Exists(path)) return EmptySnapshot();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < 1 or > MaximumFileBytes) return EmptySnapshot();
            var saved = JsonSerializer.Deserialize<Snapshot>(stream);
            paths.Guard(path);
            if (saved is { Version: 1 or CacheVersion, Packages.Length: <= MaximumRecordCount, Desktop.Length: <= MaximumRecordCount } &&
                saved.Packages.All(item => item is not null && ValidRequiredText(item.AppId) && ValidRequiredText(item.Family) &&
                    ValidRequiredText(item.FullName) && ParseVersion(item.Version) is not null) &&
                saved.Desktop.All(item => item is { Registration: { } registration } &&
                    RegistrationRoots.Contains(registration.Root) && ValidRequiredText(registration.Subkey) &&
                    ValidRequiredText(registration.DisplayName) && ValidOptionalText(registration.UninstallDirectory)) &&
                saved.Packages.Select(item => item.AppId).Distinct(IdentityComparer).Count() == saved.Packages.Length &&
                saved.Desktop.Select(item => item.Registration.Key).Distinct(IdentityComparer).Count() == saved.Desktop.Length)
            {
                if (saved.Version == CacheVersion) return saved;
                // In v1 RecentAt was a discovery timestamp. Keep the install identities and
                // versions, and let Windows history re-establish the recent events.
                return saved with
                {
                    Packages = saved.Packages.Select(item => item with { RecentAt = null }).ToArray(),
                    Desktop = saved.Desktop.Select(item => item with { RecentAt = null }).ToArray(),
                };
            }
        }
        catch (Exception ex) when (SourceReadFailure(ex) || ex is JsonException)
        { AppLog.Warn("RecentApps", $"Install snapshot rebuild required: {ex.GetType().Name}"); }
        return EmptySnapshot();
    }

    private bool TrySaveSnapshot(Snapshot snapshot)
    {
        string? temporary = null;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
            if (bytes.Length > MaximumFileBytes) return false;
            var paths = new WallStoragePaths(new LocalFileStore(), _dataRoot);
            var path = paths.Under("Cache", "RecentApps", "index.json");
            paths.Guard(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            paths.Guard(path);
            temporary = paths.Under("Cache", "RecentApps", Guid.NewGuid().ToString("N") + ".tmp");
            paths.Guard(temporary);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            paths.Guard(temporary);
            paths.Guard(path);
            File.Move(temporary, path, overwrite: true);
            temporary = null;
            return true;
        }
        catch (Exception ex) when (SourceReadFailure(ex))
        { AppLog.Warn("RecentApps", $"Install snapshot write deferred: {ex.GetType().Name}"); }
        finally
        {
            if (temporary is not null)
                try
                {
                    new WallStoragePaths(new LocalFileStore(), _dataRoot).Guard(temporary);
                    File.Delete(temporary);
                }
                catch (Exception ex) when (SourceReadFailure(ex)) { }
        }
        return false;
    }

    private static bool ValidRequiredText(string? value) => value is { Length: > 0 and <= 32768 } && !value.Contains('\0');
    private static bool ValidOptionalText(string? value) => value is null || (value.Length <= 32768 && !value.Contains('\0'));

    private static Snapshot DropExpired(Snapshot snapshot, DateTimeOffset now)
    {
        var upperBound = DateTimeOffset.UtcNow;
        if (upperBound < now) upperBound = now;
        var cutoff = now - Retention;
        var desktop = snapshot.Desktop.Select(item => item.RecentAt <= cutoff || item.RecentAt > upperBound
            ? item with { RecentAt = null } : item).ToArray();
        var packages = snapshot.Packages.Select(item => item.RecentAt <= cutoff || item.RecentAt > upperBound
            ? item with { RecentAt = null } : item).ToArray();
        return snapshot with { Desktop = desktop, Packages = packages };
    }

    private static bool SameSnapshot(Snapshot? left, Snapshot right) => left is not null &&
        left.Version == right.Version && left.PackagesReady == right.PackagesReady && left.DesktopReady == right.DesktopReady &&
        left.Packages.SequenceEqual(right.Packages) && left.Desktop.SequenceEqual(right.Desktop);

    private static Snapshot EmptySnapshot() => new(CacheVersion, false, false, [], []);

    private sealed record Snapshot(int Version, bool PackagesReady, bool DesktopReady,
        PackageObservation[] Packages, DesktopObservation[] Desktop);
}
