using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using TileWall.Core.Import;
using TileWall.Core.Shell;
using TileWall.Shell.Interop;
using Windows.Management.Deployment;

namespace TileWall.ApplicationModel;

/// <summary>The local install baseline and the bounded presentation of recent changes.</summary>
internal sealed partial class RecentAppsCatalog(string dataRoot)
{
    private const int VisibleCapacity = 64;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private static readonly StringComparer IdentityComparer = StringComparer.OrdinalIgnoreCase;

    private readonly string _dataRoot = Path.GetFullPath(dataRoot);
    private readonly SemaphoreSlim _observationGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Dictionary<string, NativeImportEntry> _desktopEntries = new(IdentityComparer);
    private readonly Dictionary<string, NativeImportEntry> _packageEntries = new(IdentityComparer);
    private Snapshot? _snapshot;
    private Snapshot? _savedSnapshot;
    private IReadOnlyList<NativeImportEntry> _visibleEntries = [];
    private DispatcherQueue? _dispatcher;
    private DispatcherQueueTimer? _expiry;
    private long _published;
    private long _applied;
    private int _displayDays = 7;

    public event Action? Changed;
    public IReadOnlyList<NativeImportEntry> VisibleEntries => _visibleEntries;

    /// <summary>Bounds the "recently added" presentation; storage keeps the 30-day baseline.</summary>
    public void SetDisplayDays(int days)
    {
        var clamped = Math.Clamp(days, 1, 30);
        if (_displayDays == clamped) return;
        _displayDays = clamped;
        if (_dispatcher is not null) _ = RunAsync(null);
    }

    public void Start(ShellMessageHost host, DispatcherQueue dispatcher, Action<bool, bool> requestSources)
    {
        if (_dispatcher is not null || _stopping.IsCancellationRequested) return;
        _dispatcher = dispatcher;
        _expiry = dispatcher.CreateTimer();
        _expiry.IsRepeating = false;
        _expiry.Tick += OnExpiry;
        _ = RestoreVisibleAsync();
        StartMonitors(host, requestSources);
    }

    public Task ObserveAsync(StartMenuCatalogSnapshot programs, IReadOnlyList<NativeImportEntry> apps,
        bool appsComplete, bool applicationsChanged, CancellationToken token) => RunAsync((now, operation) =>
    {
        var previous = _snapshot!;
        RefreshInstallHistory(now, appsComplete && (applicationsChanged || _appxHistoryThrough is null), operation);
        var packages = appsComplete ? ObservePackages(previous, apps, now, operation) : previous.Packages;
        var desktop = ObserveDesktop(previous, programs, apps, appsComplete, operation);
        operation.ThrowIfCancellationRequested();
        _snapshot = new Snapshot(CacheVersion, previous.PackagesReady || appsComplete,
            desktop.Ready, packages, desktop.Products);
    }, token);

    private Task RunAsync(Action<DateTimeOffset, CancellationToken>? observe, CancellationToken token = default) => Task.Run(async () =>
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, token);
        try
        {
            await _observationGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                _snapshot ??= _savedSnapshot = ReadSnapshot();
                var now = DateTimeOffset.UtcNow;
                observe?.Invoke(now, linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                var snapshot = DropExpired(_snapshot, now);
                _snapshot = snapshot;
                if (!SameSnapshot(_savedSnapshot, snapshot) && TrySaveSnapshot(snapshot))
                    _savedSnapshot = snapshot;
                Publish(snapshot, now);
            }
            finally { _observationGate.Release(); }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
    });

    private void OnExpiry(DispatcherQueueTimer sender, object args) => _ = RunAsync(null);

    public async Task StopAsync()
    {
        if (!_stopping.IsCancellationRequested)
        {
            _stopping.Cancel();
            StopMonitors();
            if (_expiry is { } timer)
            {
                timer.Stop();
                timer.Tick -= OnExpiry;
                _expiry = null;
            }
        }
        await _observationGate.WaitAsync().ConfigureAwait(false);
        _observationGate.Release();
    }

    private void Publish(Snapshot snapshot, DateTimeOffset now)
    {
        var recentDesktop = snapshot.Desktop.Where(product => product.RecentAt is not null)
            .Select(product => (product.RecentAt!.Value, Key: product.Registration.Key,
                Entry: _desktopEntries.GetValueOrDefault(product.Registration.Key)));
        var recentPackages = snapshot.Packages.Where(product => product.RecentAt is not null)
            .Select(product => (product.RecentAt!.Value, Key: product.AppId,
                Entry: _packageEntries.GetValueOrDefault(product.AppId)));
        var window = TimeSpan.FromDays(_displayDays);
        var recent = recentDesktop.Concat(recentPackages)
            .Where(item => item.Value >= now - window).ToArray();
        var seen = new HashSet<string>(IdentityComparer);
        var display = recent.Where(item => item.Entry is not null).OrderByDescending(item => item.Value)
            .ThenBy(item => item.Key, IdentityComparer).Select(item => item.Entry! with { RecentAt = item.Value })
            .Where(entry => seen.Add(entry.Identity!.Key)).Take(VisibleCapacity).ToArray();
        var delay = recent.Length == 0 ? TimeSpan.Zero : recent.Min(item => item.Value) + window - now;
        var expires = delay > TimeSpan.Zero ? now + delay : (DateTimeOffset?)null;
        if (!display.SequenceEqual(_visibleEntries)) TrySaveVisibleCache(display);
        var generation = ++_published;
        _dispatcher?.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_stopping.IsCancellationRequested || generation <= _applied) return;
            _applied = generation;
            if (_expiry is { } timer)
            {
                timer.Stop();
                if (expires is { } deadline)
                {
                    var remaining = deadline - DateTimeOffset.UtcNow;
                    timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(remaining.TotalMilliseconds, 1, window.TotalMilliseconds));
                    timer.Start();
                }
            }
            if (_visibleEntries.SequenceEqual(display)) return;
            _visibleEntries = display;
            Changed?.Invoke();
        });
    }

    private PackageObservation[] ObservePackages(Snapshot previous, IReadOnlyList<NativeImportEntry> apps,
        DateTimeOffset now, CancellationToken token)
    {
        var completed = _appxHistory.GroupBy(item => item.PackageFullName, IdentityComparer)
            .ToDictionary(group => group.Key, group => group.Max(item => item.CompletedAt), IdentityComparer);
        var installedByFullName = new Dictionary<string, DateTimeOffset>(IdentityComparer);
        var installedByFamily = new Dictionary<string, DateTimeOffset>(IdentityComparer);
        PackageManager? manager = null;
        try
        {
            manager = new PackageManager();
            foreach (var package in manager.FindPackagesForUser(string.Empty))
            {
                token.ThrowIfCancellationRequested();
                DateTimeOffset installedAt;
                string fullName;
                string familyName;
                try
                {
                    installedAt = package.InstalledDate;
                    fullName = package.Id.FullName;
                    familyName = package.Id.FamilyName;
                }
                catch (Exception ex) when (ex is COMException or ArgumentOutOfRangeException or InvalidOperationException)
                { continue; }

                if (installedAt == default) continue;
                var utc = installedAt.ToUniversalTime();
                if (!string.IsNullOrEmpty(fullName))
                    installedByFullName[fullName] = utc;
                if (!string.IsNullOrEmpty(familyName) &&
                    (!installedByFamily.TryGetValue(familyName, out var existing) || utc > existing))
                    installedByFamily[familyName] = utc;
            }
        }
        catch (Exception ex) when (SourceReadFailure(ex))
        { AppLog.Warn("RecentApps", $"Package install dates read deferred: {ex.GetType().Name}"); }

        var cutoff = now - Retention;
        var observed = new Dictionary<string, PackageObservation>(IdentityComparer);
        var entries = new Dictionary<string, NativeImportEntry>(IdentityComparer);
        foreach (var app in apps)
        {
            token.ThrowIfCancellationRequested();
            if (ReadPackageEntry(app) is not { } registration) continue;
            DateTimeOffset? timestamp = null;
            if (installedByFullName.TryGetValue(registration.FullName, out var installedAt) &&
                installedAt > cutoff && installedAt <= now)
                timestamp = installedAt;
            else if (installedByFamily.TryGetValue(registration.Family, out var familyInstalledAt) &&
                familyInstalledAt > cutoff && familyInstalledAt <= now)
                timestamp = familyInstalledAt;

            if (completed.TryGetValue(registration.FullName, out var historyAt) &&
                historyAt > cutoff && historyAt <= now &&
                (timestamp is null || historyAt > timestamp))
                timestamp = historyAt;

            observed[registration.AppId] = registration with { RecentAt = timestamp };
            entries[registration.AppId] = app with
            {
                Identity = app.Identity! with { AppsFolderApplicationId = registration.AppId },
            };
        }

        // An unavailable launch item does not prove that its package was removed.
        var presentFamilies = observed.Values.Select(item => item.Family).ToHashSet(IdentityComparer);
        var absentFamilies = new HashSet<string>(IdentityComparer);
        foreach (var prior in previous.Packages)
        {
            token.ThrowIfCancellationRequested();
            if (observed.ContainsKey(prior.AppId)) continue;
            if (!presentFamilies.Contains(prior.Family) && !absentFamilies.Contains(prior.Family))
            {
                try
                {
                    manager ??= new PackageManager();
                    if (manager.FindPackagesForUserWithPackageTypes(string.Empty, prior.Family, PackageTypes.Main)
                        .Any()) presentFamilies.Add(prior.Family);
                    else absentFamilies.Add(prior.Family);
                }
                catch (Exception ex) when (SourceReadFailure(ex))
                { presentFamilies.Add(prior.Family); }
            }
            if (presentFamilies.Contains(prior.Family)) observed.Add(prior.AppId, prior);
        }
        _packageEntries.Clear();
        foreach (var entry in entries) _packageEntries.Add(entry.Key, entry.Value);
        return observed.Values.OrderBy(item => item.AppId, IdentityComparer).ToArray();
    }

    private static PackageObservation? ReadPackageEntry(NativeImportEntry entry)
    {
        if (entry is not { Stale: false, Error: null, Directory: false, TargetIsDirectory: false,
                AppSource: { } source, PackageFullName: { } full, Identity: { } identity } ||
            entry.Availability == ImportTargetAvailability.Missing ||
            entry.Exclusion != StartMenuExclusion.None || identity.IsUrl) return null;
        var parts = full.Split('_');
        if (parts.Length != 5 || ParseVersion(parts[1]) is null) return null;
        var family = parts[0] + "_" + parts[4];
        var id = identity.AppsFolderApplicationId ?? source.ParsingName;
        var separator = id.LastIndexOf('\\');
        if (separator >= 0) id = id[(separator + 1)..];
        if (!id.StartsWith(family + "!", StringComparison.OrdinalIgnoreCase) || id.Length <= family.Length + 1) return null;
        return new(id, family, full, parts[1], null);
    }

    private static Version? ParseVersion(string? text)
    {
        if (Version.TryParse(text, out var version))
            return new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
        return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out var major) && major >= 0 ? new Version(major, 0, 0, 0) : null;
    }

    private static bool SourceReadFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or COMException or
            System.Security.SecurityException or System.ComponentModel.Win32Exception;

    private sealed record PackageObservation(string AppId, string Family, string FullName, string Version,
        DateTimeOffset? RecentAt);
}
