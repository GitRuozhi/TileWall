using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TileWall.ApplicationModel;
using TileWall.Core.Configuration;
using TileWall.Core.Entries;
using TileWall.Core.Import;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private IReadOnlyList<RecentWallItem> _recentlyAddedItems = [];
    private Dictionary<string, NativeImportEntry> _recentlyAddedEntries = new(StringComparer.Ordinal);

    internal Task EnsureRecentlyAddedGroupAsync() => QueueUserMutationAsync(async () =>
    {
        if (!_hasDocument || _welcomeInitializationPending || Document.Settings.RecentlyAddedGroupInitialized) return;
        var current = Document;
        if (current.Lanes.SelectMany(lane => lane.Groups).Any(group => group.Kind == StartGroupKind.RecentlyAdded)) return;
        var recentlyUsed = current.Lanes.SelectMany((lane, index) => lane.Groups.Select((group, insertion) =>
            (Group: group, Lane: index, Index: insertion))).FirstOrDefault(item => item.Group.IsRecentlyUsed);
        var laneIndex = recentlyUsed.Lane;
        var insertion = recentlyUsed.Group is null || current.Settings.LayoutLocked
            ? current.Lanes[laneIndex].Groups.Count : recentlyUsed.Index + 1;
        var action = new AddRecentlyUsedGroupAction(current.Generation, $"group-{Guid.NewGuid():N}", laneIndex, insertion)
            { Kind = StartGroupKind.RecentlyAdded };
        var result = _session.Propose(action, WorkWidthDip, WorkHeightDip, _metrics);
        if (result.Proposal is not { } proposal) return;
        // A migration may make room for the marker only when all existing group
        // lane assignments and member cells stay intact.
        if (current.Lanes.Select((lane, index) => (lane, index)).Any(pair =>
            pair.lane.Groups.Any(group => pair.index >= proposal.Document.Lanes.Count ||
                !proposal.Document.Lanes[pair.index].Groups.Any(candidate => candidate == group)))) return;
        var error = await CommitProposalAsync(proposal);
        if (error is not null) AppLog.Warn("RecentlyAdded", error);
    });

    internal void UpdateRecentlyAddedEntries(IReadOnlyList<NativeImportEntry> entries)
    {
        if (_windowClosing || ShutdownStarted) return;
        var group = FindRecentlyAddedGroup();
        var rows = group?.AutomaticRows ?? AutoGroupRules.DefaultRecentlyAddedRows;
        var days = group?.AutomaticRetentionDays ?? AutoGroupRules.DefaultRecentlyAddedDays;
        var capacity = WallLayoutEngine.CellsPerLane * rows;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
        var next = new Dictionary<string, NativeImportEntry>(StringComparer.Ordinal);
        var items = new List<RecentWallItem>(Math.Min(entries.Count, capacity));
        foreach (var entry in entries)
        {
            if (items.Count == capacity) break;
            if (entry is not { Error: null, Stale: false, Directory: false, Identity: not null }) continue;
            if (entry.RecentAt is { } recentAt && recentAt < cutoff) continue;
            var id = "recently-added-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.Key)));
            if (!next.TryAdd(id, entry)) continue;
            var target = entry.Kind == NativeImportTarget.Shortcut && !entry.Identity.Key.StartsWith("opaque", StringComparison.Ordinal)
                ? entry.Identity.Target : entry.Target;
            var member = new TileMember
            {
                Id = id, LocalBounds = new(0, 0, 1, 1), TargetInput = target, SourceShortcutPath = entry.SourcePath,
                TargetDisplayName = entry.Name, Visual = new() { ShowTitle = false },
            };
            items.Add(new(member, new(items.Count % WallLayoutEngine.CellsPerLane,
                items.Count / WallLayoutEngine.CellsPerLane, 1, 1))
            {
                IsSeed = true, IsRecentlyAdded = true,
                SourceRevision = string.Join('\n', entry.Stamp, entry.Sha256, entry.PackageFullName, entry.CompanyStamp),
            });
        }
        var changed = !_recentlyAddedItems.SequenceEqual(items);
        _recentlyAddedEntries = next;
        if (!changed) return;
        _recentlyAddedItems = items;
        _searchIndex = null;
        RefreshAcceptedRecentUsage();
    }

    private StartGroup? FindRecentlyAddedGroup() =>
        _hasDocument ? Document.Lanes.SelectMany(lane => lane.Groups)
            .FirstOrDefault(group => group.Kind == StartGroupKind.RecentlyAdded) : null;

    private bool? CanPinWallMember(WallMember member)
    {
        if (member.Entry is not null && FindMember(member.Id) is not null) return false;
        if (_folderGroups?.TryResolveItem(member.Id, out var folderItem) == true)
        {
            if (!_folderGroups.IsSafeChildPath(folderItem.GroupId, folderItem.FullPath)) return false;
            var key = LaunchIdentityService.NormalizePath(folderItem.FullPath);
            return !Document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members)
                .Any(candidate => !string.IsNullOrWhiteSpace(candidate.TargetInput) &&
                    string.Equals(LaunchIdentityService.NormalizePath(candidate.TargetInput), key, StringComparison.OrdinalIgnoreCase));
        }
        var identity = _recentlyAddedEntries.GetValueOrDefault(member.Id)?.Identity?.Key ??
            _session.LaunchIdentityKey(member.Id);
        return identity is null ? null : FindPinnedWallMember(member) is null;
    }

    private WallMember? FindPinnedWallMember(WallMember member)
    {
        if (!_hasDocument) return null;
        var recent = _recentlyAddedEntries.GetValueOrDefault(member.Id)?.Identity;
        var identity = recent?.Key ?? _session.LaunchIdentityKey(member.Id);
        var appsFolderKey = recent?.StableAppsFolderLaunchKey ?? _session.AppsFolderLaunchKey(member.Id);
        if (identity is null) return null;
        return Document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members)
            .FirstOrDefault(candidate => _session.LaunchIdentityKey(candidate.Id) == identity ||
                appsFolderKey is not null && _session.AppsFolderLaunchKey(candidate.Id) == appsFolderKey);
    }

    private bool? CanAdminRecentlyAdded(WallMember member)
    {
        if (!_recentlyAddedEntries.TryGetValue(member.Id, out var entry)) return null;
        return entry.Kind is NativeImportTarget.Shortcut or NativeImportTarget.Path && !entry.Directory &&
            !string.IsNullOrWhiteSpace(entry.Target) && File.Exists(entry.Target);
    }

    private bool? CanLocateRecentlyAdded(WallMember member)
    {
        if (!_recentlyAddedEntries.TryGetValue(member.Id, out var entry)) return null;
        return entry.Kind switch
        {
            NativeImportTarget.Shortcut => !string.IsNullOrWhiteSpace(entry.SourcePath) && File.Exists(entry.SourcePath) &&
                !string.IsNullOrWhiteSpace(entry.Target) &&
                (File.Exists(entry.Target) || Directory.Exists(entry.Target)),
            NativeImportTarget.Path => !string.IsNullOrWhiteSpace(entry.Target) &&
                (File.Exists(entry.Target) || Directory.Exists(entry.Target)),
            _ => false,
        };
    }

    private void LaunchRecentlyAddedElevated(string id, NativeImportEntry entry, Action<string> reportFailure)
    {
        if (entry.Kind is not (NativeImportTarget.Shortcut or NativeImportTarget.Path) || entry.Directory ||
            string.IsNullOrWhiteSpace(entry.Target) || !File.Exists(entry.Target))
        {
            reportFailure(ProductStrings.Get("Wall.NoManagedEntry"));
            return;
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo(entry.Target) { UseShellExecute = true, Verb = "runas" });
            AutomaticHideRequested?.Invoke(0);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            reportFailure(ProductStrings.Get("Wall.ElevationDeclined"));
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            AppLog.Warn("RecentlyAddedLaunch", ex.GetType().Name);
            reportFailure(ProductStrings.Get("Wall.LaunchFailed"));
        }
    }

    private void RevealRecentlyAddedLocation(NativeImportEntry entry, SecondaryWallWindow? origin)
    {
        var target = entry.Kind switch
        {
            NativeImportTarget.Shortcut => string.IsNullOrWhiteSpace(entry.Target) ? null : entry.Target,
            NativeImportTarget.Path => entry.Target,
            _ => null,
        };
        var path = target is not null && (File.Exists(target) || Directory.Exists(target))
            ? target
            : entry.Kind == NativeImportTarget.Shortcut && entry.SourcePath is { } source && File.Exists(source) ? source : null;
        if (path is null)
        {
            ReportWallStatus(ProductStrings.Get("Wall.LocationFailed"), origin);
            return;
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo("explorer.exe",
                Directory.Exists(path) ? $"\"{path}\"" : $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            AppLog.Warn("RecentlyAddedLocation", ex.GetType().Name);
            ReportWallStatus(ProductStrings.Get("Wall.LocationFailed"), origin);
        }
    }

    private async Task LaunchRecentlyAddedAsync(string id, NativeImportEntry entry, Action<string> reportFailure)
    {
        try
        {
            var executor = _storageExecutor ?? throw new InvalidOperationException("Storage worker is unavailable.");
            var confirmed = await executor.ExecuteAsync(() => ConfirmRecentlyAdded(entry));
            if (_windowClosing || ShutdownStarted || _modal || _viewBlocked || PersistenceInteractionBlocked ||
                !IsCurrentRecentlyAdded(id, entry)) return;
            var start = confirmed.Kind == NativeImportTarget.Shell
                ? new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                    { UseShellExecute = true, ArgumentList = { confirmed.Target } }
                : new ProcessStartInfo(confirmed.Target) { UseShellExecute = true };
            using var process = Process.Start(start);
            AutomaticHideRequested?.Invoke(0);
        }
        catch (ImportSourceChangedException) { if (!ShutdownStarted) reportFailure(ProductStrings.Get("Import.SourceChanged")); }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or COMException or InvalidOperationException)
        {
            AppLog.Warn("RecentlyAddedLaunch", ex.GetType().Name);
            if (!ShutdownStarted) reportFailure(ProductStrings.Get("Wall.LaunchFailed"));
        }
    }

    private Task PinMemberToWallAsync(string id, SecondaryWallWindow? origin) => QueueUserMutationAsync(async () =>
    {
        if (_folderGroups?.TryResolveItem(id, out var folderItem) == true)
        {
            await PinFolderGroupItemAsync(id, folderItem, origin);
            return;
        }
        var recent = _recentlyAddedEntries.GetValueOrDefault(id);
        var seed = recent is null ? _session.FindRecentSeedSource(id) : null;
        var source = recent is null ? seed : _recentlyAddedItems.FirstOrDefault(item => item.Source.Id == id)?.Source;
        if (source is null || CanPinWallMember(source) != true) return;
        var current = Document;
        var identity = recent?.Identity?.Key ?? _session.LaunchIdentityKey(id);
        var appsFolderKey = recent?.Identity?.StableAppsFolderLaunchKey ?? _session.AppsFolderLaunchKey(id);
        if (identity is null) return;
        var executor = _storageExecutor ?? throw new InvalidOperationException("Storage worker is unavailable.");
        var member = new TileMember
        {
            Id = $"tile-{Guid.NewGuid():N}", LocalBounds = MemberSizeRules.TileBounds(current.Settings.DefaultTileSize),
            TargetInput = source.TargetInput, SourceShortcutPath = source.SourceShortcutPath,
            TargetDisplayName = source.TargetDisplayName ?? MemberPresentationRules.ResolveTitle(source),
            RotationInterval = MemberPresentationRules.NewRotationInterval,
        };
        var destination = current.Lanes.SelectMany(lane => lane.Groups).LastOrDefault(group => !group.IsAutomatic);
        var plan = WallBatchPlanner.TryPlan(current, [member], destination?.Id, null, "pin-" + member.Id,
            WorkWidthDip, WorkHeightDip, _metrics, appendOnly: true);
        if (plan.Proposal is not { } proposal)
        {
            ReportWallStatus(string.Format(ProductStrings.Get("Import.NoSpace"), ProductStrings.WallRejectionReason(plan.Rejection)), origin);
            return;
        }
        void RequireCurrent()
        {
            if (_windowClosing || ShutdownStarted || _persistenceAdmissionClosed || _viewBlocked || !ReferenceEquals(current, Document) ||
                (recent is not null ? !IsCurrentRecentlyAdded(id, recent) : _session.FindRecentSeedSource(id) is null))
                throw new ImportSourceChangedException("The source changed.");
        }
        try
        {
            var observation = await executor.ExecuteAsync(() =>
            {
                var files = new LocalFileStore();
                var guarded = new GuardedWallFiles(files, new WallStoragePaths(files, _session.DataRoot));
                var keys = ImportIdentities;
                var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var other in current.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members))
                {
                    if (other.Entry is not { } entry) continue;
                    var evidence = ObserveManagedImportEntry(other, entry, guarded, keys, includeIdList: appsFolderKey is not null);
                    if (evidence.Identity.Key == identity || appsFolderKey is not null && evidence.Identity.StableAppsFolderLaunchKey == appsFolderKey)
                        return (Change: (EntryChange?)null, Input: (string?)null, Hashes: hashes);
                    hashes.Add(other.Id, evidence.Hash);
                }
                if (recent is not null)
                {
                    var confirmed = ConfirmRecentlyAdded(recent);
                    return (Change: (EntryChange?)confirmed.CreateEntryChange(member.Id), Input: (string?)(confirmed.SourcePath ?? confirmed.Target), Hashes: hashes);
                }
                if (seed?.Entry is not { } seedEntry) throw new ImportSourceChangedException("The source changed.");
                var input = _session.ManagedEntryPath(seed) ?? throw new ImportSourceChangedException("The source changed.");
                var observed = ObserveManagedImportEntry(seed, seedEntry, guarded, keys);
                if (observed.Identity.Key != identity) throw new ImportSourceChangedException("The source changed.");
                hashes.Add(seed.Id, observed.Hash);
                return (Change: (EntryChange?)new EntryChange.CopyShortcut(member.Id, input, observed.Hash), Input: (string?)input, Hashes: hashes);
            });
            RequireCurrent();
            if (observation.Change is null) { ReportWallStatus(ProductStrings.Get("Wall.AlreadyPinned"), origin); return; }
            var placed = proposal.Document.EnumerateAllMembers().Single(item => item.Id == member.Id);
            var prepared = await PrepareAcceptedTargetImagesAsync([(placed, observation.Input, null)], current.Generation,
                current.Settings, origin?.RasterizationScale ?? PrimaryDisplayScale, RequireCurrent, CancellationToken.None);
            await RequireTargetSourcesCurrentAsync(prepared.Sources, prepared.IconObservations, RequireCurrent, CancellationToken.None);
            if (recent is { Kind: not NativeImportTarget.Shortcut })
                await executor.ExecuteAsync(() => ConfirmRecentlyAdded(recent));
            RequireCurrent();
            var error = await CommitProposalAsync(WithPreparedTargetImages(proposal, prepared.Members), [observation.Change],
                preparedMedia: prepared.Assets, expectedEntrySha256: observation.Hashes);
            if (error is not null) ReportWallStatus(error, origin);
        }
        catch (ImportSourceChangedException) { ReportWallStatus(ProductStrings.Get("Import.SourceChanged"), origin); }
    });

    private async Task PinFolderGroupItemAsync(string id, FolderItemResolution item, SecondaryWallWindow? origin)
    {
        if (_folderGroups?.IsSafeChildPath(item.GroupId, item.FullPath) != true ||
            !(item.IsDirectory ? Directory.Exists(item.FullPath) : File.Exists(item.FullPath)))
        {
            ReportWallStatus(ProductStrings.Get("Wall.EntryMissing"), origin);
            return;
        }
        var current = Document;
        var path = item.FullPath;
        var isShortcut = !item.IsDirectory && Path.GetExtension(path).ToLowerInvariant() is ".lnk" or ".url";
        var displayName = MemberPresentationRules.AutomaticTitle(path, targetIsFolder: item.IsDirectory);
        var member = new TileMember
        {
            Id = $"tile-{Guid.NewGuid():N}",
            LocalBounds = MemberSizeRules.TileBounds(current.Settings.DefaultTileSize),
            TargetInput = path,
            SourceShortcutPath = isShortcut ? path : null,
            TargetDisplayName = displayName,
            RotationInterval = MemberPresentationRules.NewRotationInterval,
        };
        var destination = current.Lanes.SelectMany(lane => lane.Groups).LastOrDefault(group => !group.IsAutomatic);
        var plan = WallBatchPlanner.TryPlan(current, [member], destination?.Id, null, "pin-" + member.Id,
            WorkWidthDip, WorkHeightDip, _metrics, appendOnly: true);
        if (plan.Proposal is not { } proposal)
        {
            ReportWallStatus(string.Format(ProductStrings.Get("Import.NoSpace"), ProductStrings.WallRejectionReason(plan.Rejection)), origin);
            return;
        }
        void RequireCurrent()
        {
            if (_windowClosing || ShutdownStarted || _persistenceAdmissionClosed || _viewBlocked ||
                !ReferenceEquals(current, Document) ||
                _folderGroups?.IsSafeChildPath(item.GroupId, path) != true ||
                !(item.IsDirectory ? Directory.Exists(path) : File.Exists(path)))
                throw new ImportSourceChangedException("The source changed.");
        }
        try
        {
            var executor = _storageExecutor ?? throw new InvalidOperationException("Storage worker is unavailable.");
            var change = await executor.ExecuteAsync<EntryChange>(() =>
            {
                if (isShortcut)
                {
                    var bytes = File.ReadAllBytes(path);
                    var hash = Convert.ToHexString(SHA256.HashData(bytes));
                    return new EntryChange.CopyShortcut(member.Id, path, hash);
                }
                return new EntryChange.CreateLink(member.Id, path);
            });
            RequireCurrent();
            var placed = proposal.Document.EnumerateAllMembers().Single(candidate => candidate.Id == member.Id);
            var prepared = await PrepareAcceptedTargetImagesAsync([(placed, path, null)], current.Generation,
                current.Settings, origin?.RasterizationScale ?? PrimaryDisplayScale, RequireCurrent, CancellationToken.None);
            await RequireTargetSourcesCurrentAsync(prepared.Sources, prepared.IconObservations, RequireCurrent, CancellationToken.None);
            RequireCurrent();
            var error = await CommitProposalAsync(WithPreparedTargetImages(proposal, prepared.Members), [change],
                preparedMedia: prepared.Assets);
            if (error is not null) ReportWallStatus(error, origin);
        }
        catch (ImportSourceChangedException) { ReportWallStatus(ProductStrings.Get("Import.SourceChanged"), origin); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { ReportWallStatus(ProductStrings.Get("Wall.EditFailed"), origin); }
    }

    private bool IsCurrentRecentlyAdded(string id, NativeImportEntry entry) =>
        _recentlyAddedEntries.TryGetValue(id, out var current) && NativeImportCatalog.Facts(current) == NativeImportCatalog.Facts(entry) &&
        Document.Lanes.Any(lane => lane.Groups.Any(group => group.Kind == StartGroupKind.RecentlyAdded));

    private NativeImportEntry ConfirmRecentlyAdded(NativeImportEntry entry)
    {
        if (entry.AppSource is not null)
        {
            var confirmed = NativeImports.Confirm(ImportPageSourceKind.InstalledApplications, entry.Key);
            if (NativeImportCatalog.Facts(confirmed) != NativeImportCatalog.Facts(entry))
                throw new ImportSourceChangedException("The installed application changed.");
            return confirmed;
        }
        var source = StartMenuImports.Snapshot.Sources.FirstOrDefault(item => item.Candidate.SourceKey == entry.Key);
        if (source is null || source.Stale || source.ErrorCode is not null || entry.Kind != NativeImportTarget.Shortcut ||
            source.Identity?.Key != entry.Identity?.Key || source.Candidate.FullPath != entry.SourcePath ||
            !StartMenuImportCoordinator.SnapshotRootMatches(source.Candidate, requireAvailable: true) ||
            StartMenuImportProjection.TargetAvailability(source.Identity) == ImportTargetAvailability.Missing ||
            entry.LinkedTargetPath is { } linked && !File.Exists(linked))
            throw new ImportSourceChangedException("The Start menu shortcut changed.");
        var (_, digest) = StartMenuImportScan.ReadSource(source.Candidate, CancellationToken.None);
        if (digest != source.SourceSha256 || digest != entry.Sha256)
            throw new ImportSourceChangedException("The Start menu shortcut changed.");
        return entry;
    }
}
