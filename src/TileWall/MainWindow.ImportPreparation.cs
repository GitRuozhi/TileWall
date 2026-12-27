using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using TileWall.ApplicationModel;
using TileWall.Core.Import;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Shell.Interop;

namespace TileWall;

public sealed partial class MainWindow
{
    private static readonly ImportPageSourceKind[] StartupNativeSources =
        [ImportPageSourceKind.InstalledApplications, ImportPageSourceKind.Desktop, ImportPageSourceKind.SystemFeatures];
    private readonly SemaphoreSlim _importIconSlot = new(1, 1);
    private readonly HashSet<ImportPageSourceKind> _startupImportSources = [];
    private readonly Dictionary<string, int> _pendingImportIcons = new(StringComparer.OrdinalIgnoreCase);
    private RecentAppsCatalog? _recentAppsCatalog;
    private ShellMessageHost? _importPreparationHost;
    private Task? _importPreparationWork;
    private Task? _importIconWork;
    private Task<WindowsStartImportSnapshot>? _windowsStartPreparation;
    private bool _startupPending, _programsPending, _applicationsPending, _recentAppsPending;
    private bool _windowsStartOpened;

    internal void ScheduleImportPreparation(ShellMessageHost host)
    {
        if (_recentAppsCatalog is not null || !_hasDocument || _viewBlocked || PersistenceInteractionBlocked ||
            _nativeImportLifetime.IsCancellationRequested) return;
        var catalog = _recentAppsCatalog = new RecentAppsCatalog(_session.DataRoot);
        catalog.SetDisplayDays(FindRecentlyAddedGroup()?.AutomaticRetentionDays ?? AutoGroupRules.DefaultRecentlyAddedDays);
        catalog.Changed += () => UpdateRecentlyAddedEntries(catalog.VisibleEntries);
        catalog.PackageChanged += NotifyFollowedPackageChanged;
        _importPreparationHost = host;
        _startupPending = true;
        QueueRecentAppsPreparation(programs: true, applications: true);
    }

    private void QueueRecentAppsPreparation(bool programs, bool applications)
    {
        if (_nativeImportLifetime.IsCancellationRequested) return;
        _programsPending |= programs;
        _applicationsPending |= applications;
        _recentAppsPending = true;
        if (_importPreparationWork is not { IsCompleted: false })
            _importPreparationWork = PrepareImportSourcesAsync(_nativeImportLifetime.Token);
    }

    private async Task PrepareImportSourcesAsync(CancellationToken token)
    {
        try
        {
            while (_recentAppsPending)
            {
                await WaitForImportIdleAsync(token);
                var startup = _startupPending;
                var programs = _programsPending;
                var applications = _applicationsPending;
                _startupPending = _programsPending = _applicationsPending = _recentAppsPending = false;
                var recent = _recentAppsCatalog!;
                if (startup)
                {
                    var host = _importPreparationHost!;
                    await PrepareSourceAsync("RecentAppsWatch", () =>
                    {
                        _recentAppsCatalog!.Start(host, DispatcherQueue, QueueRecentAppsPreparation);
                        return Task.CompletedTask;
                    });
                    await PrepareSourceAsync("RecentlyAddedGroup", EnsureRecentlyAddedGroupAsync);
                    await PrepareSourceAsync("WallIcons", () => InitializeFollowedIconsAsync(host, token));
                }
                token.ThrowIfCancellationRequested();
                var programsRead = programs ? StartMenuImports.RequestFactsAsync(afterCurrent: !startup) : Task.CompletedTask;
                if (startup) _startupImportSources.Add(ImportPageSourceKind.InstalledApplications);
                var appsRead = applications ? RequestNativeImportRefresh(ImportPageSourceKind.InstalledApplications,
                    refresh: !startup, afterCurrent: !startup) : null;
                if (startup)
                {
                    foreach (var kind in StartupNativeSources.Where(kind => kind != ImportPageSourceKind.InstalledApplications))
                    {
                        await WaitForImportIdleAsync(token);
                        _startupImportSources.Add(kind);
                        await PrepareSourceAsync(kind.ToString(), () => RequestNativeImportRefresh(kind));
                    }
                }
                if (appsRead is not null) await PrepareSourceAsync("InstalledApplications", () => appsRead);
                await PrepareSourceAsync("StartMenu", () => programsRead);
                token.ThrowIfCancellationRequested();
                var (entries, complete) = NativeImports.ObservedApplications();
                await PrepareSourceAsync("RecentlyAdded", () => recent.ObserveAsync(StartMenuImports.Snapshot, entries, complete, applications, token));
                if (startup)
                {
                    await WaitForImportIdleAsync(token);
                    await PrepareSourceAsync("WindowsStart", async () =>
                    {
                        var snapshot = await GetWindowsStartPreparationAsync(refresh: false, token);
                        QueueNativeImportIcons(snapshot.ToNativeEntries());
                    });
                    foreach (var kind in StartupNativeSources)
                        QueueNativeImportIcons(NativeImports.Snapshot(kind));
                }
                else if (applications && complete)
                    QueueNativeImportIcons(entries);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task WaitForImportIdleAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low,
                () => ready.TrySetResult(!WallPointerGestureActive && !_resizing &&
                    (!AppWindow.IsVisible || _viewportTransition is null))))
                throw new OperationCanceledException(token);
            if (await ready.Task.WaitAsync(token).ConfigureAwait(false)) return;
            await Task.Delay(65, token).ConfigureAwait(false);
        }
    }

    private Task<IReadOnlyList<NativeImportEntry>> RequestNativeImportRefresh(ImportPageSourceKind kind, bool refresh = false,
        bool afterCurrent = false)
    {
        if (!_nativeRefreshes.TryGetValue(kind, out var work) || work.IsCompleted && refresh)
            _nativeRefreshes[kind] = work = RefreshNativeSourceAsync(kind);
        else if (afterCurrent && !work.IsCompleted)
            _nativeRefreshes[kind] = work = RefreshNativeAfterCurrentAsync(kind, work);
        return work;
    }

    private async Task<IReadOnlyList<NativeImportEntry>> RefreshNativeAfterCurrentAsync(ImportPageSourceKind kind, Task existing)
    {
        await PrepareSourceAsync(kind.ToString(), () => existing);
        _nativeImportLifetime.Token.ThrowIfCancellationRequested();
        return await RefreshNativeSourceAsync(kind);
    }

    private async Task<WindowsStartImportSnapshot> ReadPreparedWindowsStartAsync(bool switched, CancellationToken token)
    {
        var refresh = switched && _windowsStartOpened;
        _windowsStartOpened = true;
        return await GetWindowsStartPreparationAsync(refresh, token);
    }

    private Task<WindowsStartImportSnapshot> GetWindowsStartPreparationAsync(bool refresh, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_windowsStartPreparation is not { } work || work.IsCompleted && (refresh || !work.IsCompletedSuccessfully))
            _windowsStartPreparation = work = new WindowsStartImportSource(NativeImports).ReadAsync(
                ProductStrings.Get("WindowsStartImport.Group"), _nativeImportLifetime.Token);
        return work.WaitAsync(token);
    }

    private int ImportPreviewIconEdge => Math.Clamp((int)Math.Ceiling(_metrics.WidthOf(1) * PrimaryDisplayScale), 1, 4096);

    private void QueueNativeImportIcons(IReadOnlyList<NativeImportEntry> entries)
    {
        if (_nativeImportLifetime.IsCancellationRequested) return;
        var edge = ImportPreviewIconEdge;
        foreach (var entry in entries)
            if (entry is { Error: null, Stale: false, Identity: not null })
                _pendingImportIcons[entry.SourcePath ?? entry.Target] = edge;
        if (_pendingImportIcons.Count != 0 && _importIconWork is not { IsCompleted: false })
            _importIconWork = DrainNativeImportIconsAsync(_nativeImportLifetime.Token);
    }

    private async Task DrainNativeImportIconsAsync(CancellationToken token)
    {
        while (_pendingImportIcons.Count != 0)
        {
            await WaitForImportIdleAsync(token);
            var (source, edge) = _pendingImportIcons.First();
            _pendingImportIcons.Remove(source);
            await PrepareImportIconAsync(() => _images.PrewarmImportSourceIconAsync(source, edge, token), token);
        }
    }

    private async Task<string?> PrewarmStartMenuIconAsync(StartMenuCachedSource source, string directory, CancellationToken token)
    {
        var candidate = source.Candidate.FullPath;
        var key = await PrepareImportIconAsync(() => _images.PrewarmPeIconsAsync(candidate,
            source.Identity?.IsUrl == false ? source.Identity.Target : null, source.LinkFields?.IconPath ?? source.UrlIconPath,
            source.LinkFields?.IconIndex ?? source.UrlIconIndex, source.SourceSha256, directory, token), token).ConfigureAwait(false);
        if (key is not null || token.IsCancellationRequested) return key;
        var edge = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => edge.TrySetResult(ImportPreviewIconEdge)))
        {
            var pixels = await edge.Task.WaitAsync(token).ConfigureAwait(false);
            await PrepareImportIconAsync(() => _images.PrewarmImportSourceIconAsync(candidate, pixels, token), token)
                .ConfigureAwait(false);
        }
        return null;
    }

    private async Task<T> PrepareImportIconAsync<T>(Func<Task<T>> prepare, CancellationToken token)
    {
        await _importIconSlot.WaitAsync(token).ConfigureAwait(false);
        try { return await prepare().ConfigureAwait(false); }
        finally { _importIconSlot.Release(); }
    }

    private static async Task PrepareSourceAsync(string source, Func<Task> prepare)
    {
        try { await prepare(); }
        catch (Exception error) when (ImportPreparationFailure(error))
        {
            if (error is not OperationCanceledException) AppLog.Warn("ImportPreparation", $"{source}: {error.GetType().Name}");
        }
    }

    private static bool ImportPreparationFailure(Exception error) => error is OperationCanceledException or IOException or
        UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or COMException or
        System.ComponentModel.Win32Exception;
}
