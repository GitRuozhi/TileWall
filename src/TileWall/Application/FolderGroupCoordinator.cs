using System.Diagnostics.CodeAnalysis;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Dispatching;
using TileWall.Core.Imaging;
using TileWall.Core.Shell;
using TileWall.Core.Wall;

namespace TileWall.ApplicationModel;

internal enum FolderGroupStatus
{
    Loading = 0,
    Ready = 1,
    Empty = 2,
    Missing = 3,
    Unavailable = 4,
}

internal sealed record FolderGroupSnapshot(
    string GroupId,
    string FolderPath,
    FolderGroupStatus Status,
    IReadOnlyList<RecentWallItem> Items,
    string? Diagnostic = null,
    int? RequiredRows = null);

internal sealed record FolderItemResolution(
    string GroupId,
    string FolderPath,
    string FullPath,
    bool IsDirectory,
    bool IsCloudPlaceholder);

/// <summary>Read-only directory observer and projection coordinator shared by all Folder automatic groups.</summary>
internal sealed class FolderGroupCoordinator : IDisposable
{
    private const int MaxEnumeratedEntries = 5000;
    private const int DebounceMilliseconds = 450;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;

    private sealed record ScannedEntry(FolderEntryFact Fact, bool IsCloudPlaceholder);

    private sealed record FolderScanResult(
        FolderGroupStatus RawStatus,
        IReadOnlyList<ScannedEntry> Entries,
        string? Diagnostic,
        long Revision,
        bool ShowHidden = false);

    private sealed class GroupBinding(string groupId, string normalizedPath, FolderGroupConfig config, int displayRows)
    {
        public string GroupId { get; } = groupId;
        public string NormalizedPath { get; set; } = normalizedPath;
        public FolderGroupConfig Config { get; set; } = config;
        public int DisplayRows { get; set; } = displayRows;
    }

    private sealed class PathWatchState(string normalizedPath) : IDisposable
    {
        public string NormalizedPath { get; } = normalizedPath;
        public HashSet<string> GroupIds { get; } = new(StringComparer.Ordinal);
        public FileSystemWatcher? Watcher { get; set; }
        public DispatcherQueueTimer? DebounceTimer { get; set; }
        public CancellationTokenSource? ScanCts { get; set; }
        public long ScanVersion { get; set; }
        public bool Dirty { get; set; }
        public FolderScanResult? LastScan { get; set; }

        public void DisposeWatcher()
        {
            if (Watcher is null) return;
            try
            {
                Watcher.EnableRaisingEvents = false;
                Watcher.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            Watcher = null;
        }

        public void Dispose()
        {
            if (DebounceTimer is { } timer)
            {
                timer.Stop();
                DebounceTimer = null;
            }
            if (ScanCts is { } cts)
            {
                cts.Cancel();
                cts.Dispose();
                ScanCts = null;
            }
            DisposeWatcher();
        }
    }

    private readonly DispatcherQueue _dispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, GroupBinding> _groups = new(StringComparer.Ordinal);
    private readonly List<string> _groupOrder = [];
    private readonly Dictionary<string, PathWatchState> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FolderGroupSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FolderItemResolution> _itemResolutions = new(StringComparer.Ordinal);
    private long _scanRevision;
    private bool _wallVisible = true;
    private bool _disposed;

    internal FolderGroupCoordinator(DispatcherQueue dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
    }

    internal event Action? Changed;

    internal void SyncGroups(WallDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_disposed) return;

        var activeGroups = document.Lanes
            .SelectMany(lane => lane.Groups)
            .Where(group => group.Kind == StartGroupKind.Folder && group.Folder is not null)
            .ToArray();

        var activeIds = new HashSet<string>(StringComparer.Ordinal);
        var nextOrder = new List<string>(activeGroups.Length);
        var pathsToScan = new HashSet<PathWatchState>(ReferenceEqualityComparer.Instance);
        var changed = false;

        foreach (var group in activeGroups)
        {
            activeIds.Add(group.Id);
            nextOrder.Add(group.Id);

            var config = group.Folder!;
            var normalized = FolderGroupRules.NormalizeFolderPath(config.Path);
            if (normalized is null)
            {
                if (_groups.Remove(group.Id, out var removedBinding))
                    DetachGroupFromPath(group.Id, removedBinding.NormalizedPath);
                var invalidSnapshot = new FolderGroupSnapshot(group.Id, config.Path, FolderGroupStatus.Unavailable, [], "Invalid folder path.");
                if (_snapshots.GetValueOrDefault(group.Id) != invalidSnapshot)
                {
                    _snapshots[group.Id] = invalidSnapshot;
                    changed = true;
                }
                continue;
            }

            if (_groups.TryGetValue(group.Id, out var existing))
            {
                var pathChanged = !StringComparer.OrdinalIgnoreCase.Equals(existing.NormalizedPath, normalized);
                var configChanged = existing.Config != config || existing.DisplayRows != group.AutomaticRows;
                if (pathChanged)
                {
                    DetachGroupFromPath(group.Id, existing.NormalizedPath);
                    existing.NormalizedPath = normalized;
                    existing.Config = config;
                    existing.DisplayRows = group.AutomaticRows;
                    var state = AttachGroupToPath(group.Id, normalized);
                    changed |= ProjectFromState(existing, state);
                    if (state.LastScan is null || state.Dirty) pathsToScan.Add(state);
                }
                else if (configChanged)
                {
                    existing.Config = config;
                    existing.DisplayRows = group.AutomaticRows;
                    if (_paths.TryGetValue(normalized, out var state))
                        changed |= ProjectFromState(existing, state);
                }
            }
            else
            {
                var binding = new GroupBinding(group.Id, normalized, config, group.AutomaticRows);
                _groups.Add(group.Id, binding);
                var state = AttachGroupToPath(group.Id, normalized);
                changed |= ProjectFromState(binding, state);
                if (state.LastScan is null || state.Dirty) pathsToScan.Add(state);
            }
        }

        foreach (var staleId in _groups.Keys.Where(id => !activeIds.Contains(id)).ToArray())
        {
            if (_groups.Remove(staleId, out var stale))
                DetachGroupFromPath(staleId, stale.NormalizedPath);
            if (_snapshots.Remove(staleId)) changed = true;
        }
        foreach (var staleSnapshotId in _snapshots.Keys.Where(id => !activeIds.Contains(id)).ToArray())
            if (_snapshots.Remove(staleSnapshotId)) changed = true;

        if (!_groupOrder.SequenceEqual(nextOrder, StringComparer.Ordinal))
        {
            _groupOrder.Clear();
            _groupOrder.AddRange(nextOrder);
            changed = true;
        }

        if (changed)
        {
            RebuildItemResolutions();
            Changed?.Invoke();
        }

        foreach (var state in pathsToScan)
        {
            if (_wallVisible) StartScan(state);
            else state.Dirty = true;
        }
    }

    internal void SetWallVisible(bool visible)
    {
        if (_disposed || _wallVisible == visible) return;
        _wallVisible = visible;
        if (!visible)
        {
            foreach (var state in _paths.Values)
            {
                if (state.DebounceTimer is { IsRunning: true } timer)
                {
                    timer.Stop();
                    state.Dirty = true;
                }
            }
            return;
        }

        foreach (var state in _paths.Values)
        {
            if (state.Dirty || state.LastScan is null ||
                state.LastScan.RawStatus is FolderGroupStatus.Missing or FolderGroupStatus.Unavailable)
            {
                state.Dirty = false;
                StartScan(state);
            }
        }
    }

    internal void RetryGroup(string groupId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(groupId) || !_groups.TryGetValue(groupId, out var binding)) return;
        if (!_paths.TryGetValue(binding.NormalizedPath, out var state)) return;
        state.Dirty = false;
        state.DisposeWatcher();
        StartScan(state);
    }

    internal FolderGroupSnapshot? GetSnapshot(string groupId) =>
        string.IsNullOrWhiteSpace(groupId) ? null : _snapshots.GetValueOrDefault(groupId);

    internal int? MeasureRequiredRowsForConfig(string groupId, FolderGroupConfig config)
    {
        if (string.IsNullOrWhiteSpace(groupId) || config is null) return null;
        var normalized = FolderGroupRules.NormalizeFolderPath(config.Path);
        if (normalized is null) return 1;
        if (!_paths.TryGetValue(normalized, out var state) || state.LastScan is not { } scan)
            return null;
        if (scan.RawStatus != FolderGroupStatus.Ready) return 1;
        var facts = new List<FolderEntryFact>(scan.Entries.Count);
        foreach (var entry in scan.Entries) facts.Add(entry.Fact);
        return FolderGroupRules.MeasureRequiredRows(facts, config, DateTimeOffset.Now, showHiddenOverride: scan.ShowHidden);
    }

    internal IReadOnlyList<RecentWallItem> GetAllItems()
    {
        if (_groupOrder.Count == 0) return [];
        var items = new List<RecentWallItem>();
        foreach (var groupId in _groupOrder)
            if (_snapshots.TryGetValue(groupId, out var snapshot) && snapshot.Items.Count > 0)
                items.AddRange(snapshot.Items);
        return items;
    }

    internal bool TryResolveItem(string memberId, [NotNullWhen(true)] out FolderItemResolution? resolution)
    {
        if (!string.IsNullOrWhiteSpace(memberId) && _itemResolutions.TryGetValue(memberId, out resolution))
            return true;
        resolution = null;
        return false;
    }

    internal bool IsSafeChildPath(string groupId, string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(groupId) || !_groups.TryGetValue(groupId, out var binding)) return false;
        var normalizedCandidate = FolderGroupRules.NormalizeFolderPath(candidatePath);
        if (normalizedCandidate is null) return false;
        var parent = Path.GetDirectoryName(normalizedCandidate);
        if (string.IsNullOrEmpty(parent)) return false;
        var normalizedParent = FolderGroupRules.NormalizeFolderPath(parent);
        return normalizedParent is not null &&
            StringComparer.OrdinalIgnoreCase.Equals(normalizedParent, binding.NormalizedPath);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        foreach (var state in _paths.Values) state.Dispose();
        _paths.Clear();
        _groups.Clear();
        _groupOrder.Clear();
        _snapshots.Clear();
        _itemResolutions.Clear();
        _lifetime.Dispose();
    }

    private PathWatchState AttachGroupToPath(string groupId, string normalizedPath)
    {
        if (!_paths.TryGetValue(normalizedPath, out var state))
        {
            state = new PathWatchState(normalizedPath);
            _paths.Add(normalizedPath, state);
            EnsureWatcher(state);
        }
        state.GroupIds.Add(groupId);
        return state;
    }

    private void DetachGroupFromPath(string groupId, string normalizedPath)
    {
        if (!_paths.TryGetValue(normalizedPath, out var state)) return;
        state.GroupIds.Remove(groupId);
        if (state.GroupIds.Count == 0)
        {
            state.Dispose();
            _paths.Remove(normalizedPath);
        }
    }

    private void EnsureWatcher(PathWatchState state)
    {
        if (_disposed || state.Watcher is not null) return;
        FileSystemWatcher? watcher = null;
        try
        {
            if (!Directory.Exists(state.NormalizedPath)) return;
            watcher = new FileSystemWatcher(state.NormalizedPath)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                    NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
            };
            watcher.Created += (_, _) => OnWatcherEvent(state);
            watcher.Deleted += (_, _) => OnWatcherEvent(state);
            watcher.Changed += (_, _) => OnWatcherEvent(state);
            watcher.Renamed += (_, _) => OnWatcherEvent(state);
            watcher.Error += (_, _) => OnWatcherError(state);
            watcher.EnableRaisingEvents = true;
            state.Watcher = watcher;
            watcher = null;
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            AppLog.Info("FolderGroup", $"Watcher unavailable for '{state.NormalizedPath}': {ex.GetType().Name}");
        }
        finally
        {
            watcher?.Dispose();
        }
    }

    private void OnWatcherEvent(PathWatchState state)
    {
        if (_disposed || _lifetime.IsCancellationRequested) return;
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_disposed || !_paths.TryGetValue(state.NormalizedPath, out var current) || !ReferenceEquals(current, state))
                return;
            if (!_wallVisible)
            {
                state.Dirty = true;
                return;
            }
            ScheduleDebouncedScan(state);
        });
    }

    private void OnWatcherError(PathWatchState state)
    {
        if (_disposed || _lifetime.IsCancellationRequested) return;
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_disposed || !_paths.TryGetValue(state.NormalizedPath, out var current) || !ReferenceEquals(current, state))
                return;
            state.DisposeWatcher();
            if (!_wallVisible)
            {
                state.Dirty = true;
                return;
            }
            ScheduleDebouncedScan(state);
        });
    }

    private void ScheduleDebouncedScan(PathWatchState state)
    {
        if (state.DebounceTimer is null)
        {
            var timer = _dispatcher.CreateTimer();
            timer.IsRepeating = false;
            timer.Interval = TimeSpan.FromMilliseconds(DebounceMilliseconds);
            timer.Tick += (_, _) =>
            {
                if (_disposed || !_paths.TryGetValue(state.NormalizedPath, out var current) || !ReferenceEquals(current, state))
                    return;
                if (!_wallVisible)
                {
                    state.Dirty = true;
                    return;
                }
                state.Dirty = false;
                StartScan(state);
            };
            state.DebounceTimer = timer;
        }
        state.DebounceTimer.Stop();
        state.DebounceTimer.Start();
    }

    private void StartScan(PathWatchState state)
    {
        if (_disposed) return;
        state.DebounceTimer?.Stop();
        state.Dirty = false;
        if (state.ScanCts is { } prior)
        {
            prior.Cancel();
            prior.Dispose();
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        state.ScanCts = cts;
        var token = cts.Token;
        var version = ++state.ScanVersion;
        var path = state.NormalizedPath;
        _ = RunScanAsync(state, path, version, token);
    }

    private async Task RunScanAsync(PathWatchState state, string path, long version, CancellationToken token)
    {
        FolderScanResult result;
        try
        {
            var revision = Interlocked.Increment(ref _scanRevision);
            result = await Task.Run(() => ScanDirectory(path, revision, token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            result = new FolderScanResult(FolderGroupStatus.Unavailable, [], ex.Message,
                Interlocked.Increment(ref _scanRevision));
        }

        if (_disposed || token.IsCancellationRequested || _lifetime.IsCancellationRequested) return;
        _dispatcher.TryEnqueue(() => ApplyScanResult(state, version, result));
    }

    private void ApplyScanResult(PathWatchState state, long version, FolderScanResult result)
    {
        if (_disposed || version != state.ScanVersion ||
            !_paths.TryGetValue(state.NormalizedPath, out var current) || !ReferenceEquals(current, state))
            return;

        state.LastScan = result;
        if (result.RawStatus == FolderGroupStatus.Ready) EnsureWatcher(state);
        else state.DisposeWatcher();

        var changed = false;
        foreach (var groupId in state.GroupIds.ToArray())
            if (_groups.TryGetValue(groupId, out var binding))
                changed |= ProjectFromState(binding, state);

        if (changed)
        {
            RebuildItemResolutions();
            Changed?.Invoke();
        }
    }

    private bool ProjectFromState(GroupBinding binding, PathWatchState state)
    {
        FolderGroupSnapshot next;
        if (state.LastScan is not { } scan)
        {
            next = new(binding.GroupId, binding.NormalizedPath, FolderGroupStatus.Loading, [], RequiredRows: null);
        }
        else if (scan.RawStatus != FolderGroupStatus.Ready)
        {
            next = new(binding.GroupId, binding.NormalizedPath, scan.RawStatus, [], scan.Diagnostic, RequiredRows: 1);
        }
        else
        {
            var byPath = new Dictionary<string, ScannedEntry>(scan.Entries.Count, StringComparer.OrdinalIgnoreCase);
            var facts = new List<FolderEntryFact>(scan.Entries.Count);
            foreach (var entry in scan.Entries)
            {
                byPath[entry.Fact.FullPath] = entry;
                facts.Add(entry.Fact);
            }

            var now = DateTimeOffset.Now;
            var requiredRows = FolderGroupRules.MeasureRequiredRows(
                facts,
                binding.Config,
                now,
                showHiddenOverride: scan.ShowHidden);
            var layout = FolderGroupRules.LayoutItems(
                facts,
                binding.Config,
                binding.DisplayRows,
                now,
                showHiddenOverride: scan.ShowHidden);
            if (layout.Count == 0)
            {
                next = new(binding.GroupId, binding.NormalizedPath, FolderGroupStatus.Empty, [], RequiredRows: 1);
            }
            else
            {
                var items = new List<RecentWallItem>(layout.Count);
                foreach (var placed in layout)
                {
                    var fact = placed.Entry;
                    var isCloud = byPath.TryGetValue(fact.FullPath, out var scanned) && scanned.IsCloudPlaceholder;
                    var isImageTile = !fact.IsDirectory && !isCloud && FolderGroupRules.IsRasterImageFileName(fact.Name);
                    var member = new TileMember
                    {
                        Id = MemberIdFor(binding.GroupId, fact.FullPath),
                        LocalBounds = new(0, 0, 1, 1),
                        Entry = null,
                        TargetInput = fact.FullPath,
                        TargetDisplayName = fact.DisplayName,
                        ResourceOrigin = MemberResourceOrigin.Local,
                        Images = isImageTile
                            ? new() { Kind = MemberImageSourceKind.Single, Path = fact.FullPath }
                            : new() { Kind = MemberImageSourceKind.Automatic },
                        ImageDisplay = isImageTile
                            ? new() { Mode = ImageDisplayMode.Fill }
                            : new(),
                    };
                    var revision = $"{fact.ModifiedUtc.UtcTicks}:{fact.SizeBytes}:{(fact.IsDirectory ? 'D' : 'F')}:{(isCloud ? 'C' : 'L')}";
                    items.Add(new RecentWallItem(member, placed.Bounds)
                    {
                        IsSeed = true,
                        SourceRevision = revision,
                    });
                }
                next = new(binding.GroupId, binding.NormalizedPath, FolderGroupStatus.Ready, items, RequiredRows: requiredRows);
            }
        }

        if (_snapshots.TryGetValue(binding.GroupId, out var existing) && SnapshotsEqual(existing, next))
            return false;
        _snapshots[binding.GroupId] = next;
        return true;
    }

    private void RebuildItemResolutions()
    {
        _itemResolutions.Clear();
        foreach (var groupId in _groupOrder)
        {
            if (!_groups.TryGetValue(groupId, out var binding) ||
                !_snapshots.TryGetValue(groupId, out var snapshot) ||
                snapshot.Items.Count == 0 ||
                !_paths.TryGetValue(binding.NormalizedPath, out var state) ||
                state.LastScan is not { RawStatus: FolderGroupStatus.Ready } scan)
                continue;

            var byPath = new Dictionary<string, ScannedEntry>(scan.Entries.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in scan.Entries) byPath[entry.Fact.FullPath] = entry;

            foreach (var item in snapshot.Items)
            {
                if (item.Source.TargetInput is not { } fullPath) continue;
                var found = byPath.TryGetValue(fullPath, out var scanned);
                _itemResolutions[item.Source.Id] = new(
                    groupId,
                    binding.NormalizedPath,
                    fullPath,
                    found && scanned!.Fact.IsDirectory,
                    found && scanned!.IsCloudPlaceholder);
            }
        }
    }

    private static bool ReadExplorerShowHidden()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", writable: false);
            return key?.GetValue("Hidden") is int value && value == 1;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static FolderScanResult ScanDirectory(string normalizedPath, long revision, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var showHidden = ReadExplorerShowHidden();
        try
        {
            var root = new DirectoryInfo(normalizedPath);
            if (!root.Exists)
            {
                var status = normalizedPath.StartsWith(@"\\", StringComparison.Ordinal)
                    ? FolderGroupStatus.Unavailable
                    : FolderGroupStatus.Missing;
                return new(status, [], null, revision);
            }

            // Support OneDrive cloud directories (non-symlink reparse points return null from ResolveLinkTarget)
            // while still detecting broken symlinks and symlink loops safely.
            var rootAttrs = root.Attributes;
            if ((rootAttrs & FileAttributes.ReparsePoint) != 0)
            {
                try
                {
                    var target = root.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null && !target.Exists)
                        return new(FolderGroupStatus.Missing, [], null, revision);
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
                {
                    return new(FolderGroupStatus.Missing, [], null, revision);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    return new(FolderGroupStatus.Unavailable, [], ex.Message, revision);
                }
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                AttributesToSkip = 0,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
            };

            var entries = new List<ScannedEntry>();
            var count = 0;
            foreach (var info in root.EnumerateFileSystemInfos("*", options))
            {
                if ((count & 63) == 0) token.ThrowIfCancellationRequested();
                if (count >= MaxEnumeratedEntries) break;

                FileAttributes attrs;
                try { attrs = info.Attributes; }
                catch (Exception ex) when (IsFileSystemFailure(ex)) { continue; }

                // Always inspect IsDirectory BEFORE checking .lnk/.url extension.
                var isDirectory = (attrs & FileAttributes.Directory) != 0;
                var isHidden = (attrs & FileAttributes.Hidden) != 0;
                var isSystem = (attrs & FileAttributes.System) != 0;
                var isCloudPlaceholder = (attrs & (RecallOnDataAccess | RecallOnOpen | FileAttributes.Offline)) != 0;
                var isShortcut = !isDirectory && FolderGroupRules.IsShortcutName(info.Name, isDirectory: false);
                var displayName = isShortcut ? Path.GetFileNameWithoutExtension(info.Name) : info.Name;
                if (string.IsNullOrEmpty(displayName)) displayName = info.Name;

                long sizeBytes = 0;
                if (!isDirectory && info is FileInfo file)
                {
                    try { sizeBytes = file.Length; }
                    catch (Exception ex) when (IsFileSystemFailure(ex)) { sizeBytes = 0; }
                }

                DateTimeOffset modifiedUtc;
                try { modifiedUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero); }
                catch (Exception ex) when (ex is ArgumentOutOfRangeException || IsFileSystemFailure(ex))
                { modifiedUtc = DateTimeOffset.UnixEpoch; }

                var firstLetter = FolderGroupRules.ResolveFirstLetterBucket(displayName);
                entries.Add(new ScannedEntry(
                    new FolderEntryFact(
                        info.FullName,
                        info.Name,
                        displayName,
                        isDirectory,
                        isShortcut,
                        isHidden,
                        isSystem,
                        sizeBytes,
                        modifiedUtc,
                        firstLetter),
                    isCloudPlaceholder));
                count++;
            }

            return new(FolderGroupStatus.Ready, entries, null, revision, showHidden);
        }
        catch (OperationCanceledException) { throw; }
        catch (DirectoryNotFoundException)
        {
            return new(FolderGroupStatus.Missing, [], null, revision);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            AppLog.Info("FolderGroup", $"Scan failed for '{normalizedPath}': {ex.GetType().Name}");
            return new(FolderGroupStatus.Unavailable, [], ex.Message, revision);
        }
    }

    private static string MemberIdFor(string groupId, string fullPath)
    {
        var hash = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant()))).ToLowerInvariant()[..24];
        return $"folder-item:{groupId}:{hash}";
    }

    private static bool SnapshotsEqual(FolderGroupSnapshot left, FolderGroupSnapshot right)
    {
        if (left.GroupId != right.GroupId || left.Status != right.Status ||
            left.Diagnostic != right.Diagnostic ||
            left.RequiredRows != right.RequiredRows ||
            !StringComparer.OrdinalIgnoreCase.Equals(left.FolderPath, right.FolderPath) ||
            left.Items.Count != right.Items.Count)
            return false;
        for (var index = 0; index < left.Items.Count; index++)
        {
            var a = left.Items[index];
            var b = right.Items[index];
            if (a.Bounds != b.Bounds || a.SourceRevision != b.SourceRevision ||
                a.Source.Id != b.Source.Id || a.Source.TargetInput != b.Source.TargetInput ||
                a.Source.TargetDisplayName != b.Source.TargetDisplayName)
                return false;
        }
        return true;
    }

    private static bool IsFileSystemFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;
}
