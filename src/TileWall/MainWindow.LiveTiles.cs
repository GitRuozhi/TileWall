using TileWall.ApplicationModel;
using TileWall.ApplicationModel.LiveTiles;
using TileWall.Core.Configuration;
using TileWall.Core.Entries;
using TileWall.Core.Import;
using TileWall.Core.LiveTiles;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private LiveTileCoordinator? _liveTiles;

    internal void ConnectLiveTiles(LiveTileCoordinator liveTiles)
    {
        _liveTiles = liveTiles;
        liveTiles.ResolvePackagedAumid = ResolveMemberPackagedAumid;
        Surface.ResolveLiveTile = liveTiles.SnapshotFor;
        Surface.ResolveLiveTileImage = liveTiles.ResolveImagePath;
        liveTiles.Changed += () =>
        {
            if (!WeatherWallVisible) return;
            if (Surface.ImagesActive) Surface.RefreshLiveTiles();
            foreach (var wall in _secondaryWalls.Values)
                if (wall.IsVisible) wall.Surface.RefreshLiveTiles();
        };
    }

    private string? ResolveMemberPackagedAumid(TileMember member) =>
        ExtractAppsFolderKeyAumid(_session.AppsFolderLaunchKey(member.Id));

    private static string? ExtractAppsFolderKeyAumid(string? launchKey)
    {
        if (string.IsNullOrWhiteSpace(launchKey)) return null;
        const string prefix = "apps-folder:";
        if (!launchKey.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var colon = launchKey.IndexOf(':', prefix.Length);
        if (colon <= prefix.Length ||
            !int.TryParse(launchKey.AsSpan(prefix.Length, colon - prefix.Length), out var length) ||
            length <= 0 || colon + 1 + length > launchKey.Length)
            return null;
        return launchKey.Substring(colon + 1, length);
    }

    private IReadOnlyList<LiveTileAppMenuOption> ResolveLiveTileAppMenuOptions()
    {
        if (!_hasDocument || !Document.Settings.LiveTilesEnabled)
            return [];

        var byAumid = new Dictionary<string, LiveTileAppMenuOption>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in NativeImports.Snapshot(ImportPageSourceKind.InstalledApplications))
        {
            if (entry.Error is not null || entry.Stale || entry.Availability == ImportTargetAvailability.Missing)
                continue;
            var aumid =
                LiveTileIdentityMatcher.TryExtractPackagedAumid(entry.AppSource?.ParsingName) ??
                LiveTileIdentityMatcher.TryExtractPackagedAumid(entry.Target) ??
                LiveTileIdentityMatcher.TryExtractPackagedAumid(ExtractAppsFolderKeyAumid(entry.Identity?.StableAppsFolderLaunchKey));
            if (aumid is null || !LiveTileIdentityMatcher.SupportedMicrosoftAumids.Contains(aumid))
                continue;
            if (byAumid.ContainsKey(aumid))
                continue;
            var displayName = string.IsNullOrWhiteSpace(entry.Name) ? aumid : entry.Name.Trim();
            byAumid[aumid] = new LiveTileAppMenuOption(entry.Key, displayName, aumid);
        }

        return byAumid.Values
            .OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.AppUserModelId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private Task AddLiveTileAppAsync(string entryKey, string? groupId, int lane, SecondaryWallWindow? origin) =>
        QueueUserMutationAsync(async () =>
        {
            if (PersistenceInteractionBlocked || _modal || _viewBlocked || !_hasDocument) return;
            var entry = NativeImports.Snapshot(ImportPageSourceKind.InstalledApplications)
                .FirstOrDefault(candidate => string.Equals(candidate.Key, entryKey, StringComparison.Ordinal));
            if (entry is null || entry.Error is not null || entry.Stale || entry.Identity is null)
            {
                ReportWallStatus(ProductStrings.Get("Import.SourceChanged"), origin);
                return;
            }

            var current = Document;
            var identity = entry.Identity.Key;
            var appsFolderKey = entry.Identity.StableAppsFolderLaunchKey;
            var executor = _storageExecutor ?? throw new InvalidOperationException("Storage worker is unavailable.");
            var member = new TileMember
            {
                Id = $"tile-{Guid.NewGuid():N}",
                LocalBounds = MemberSizeRules.TileBounds(current.Settings.DefaultTileSize),
                TargetInput = entry.Target,
                SourceShortcutPath = entry.SourcePath,
                TargetDisplayName = entry.Name,
                RotationInterval = MemberPresentationRules.NewRotationInterval,
            };

            var targetGroupId = groupId is not null &&
                current.Lanes.SelectMany(l => l.Groups).Any(g => !g.IsAutomatic && g.Id == groupId)
                ? groupId
                : null;
            int? preferredLane = targetGroupId is null ? WallViewportPolicy.MapCreationLane(current, lane) : null;
            var plan = WallBatchPlanner.TryPlan(current, [member], targetGroupId, preferredLane,
                "live-" + member.Id, WorkWidthDip, WorkHeightDip, _metrics);
            if (plan.Proposal is not { } proposal)
            {
                ReportWallStatus(string.Format(ProductStrings.Get("Import.NoSpace"),
                    ProductStrings.WallRejectionReason(plan.Rejection)), origin);
                return;
            }

            var placedGroupId = proposal.Document.Lanes.SelectMany(l => l.Groups)
                .First(g => g.Members.Any(m => m.Id == member.Id)).Id;
            var existingGroup = current.Lanes.SelectMany(l => l.Groups)
                .FirstOrDefault(g => g.Id == placedGroupId);

            void RequireCurrent()
            {
                if (_windowClosing || ShutdownStarted || _persistenceAdmissionClosed || _viewBlocked ||
                    !ReferenceEquals(current, Document))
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
                    if (existingGroup is not null)
                    {
                        foreach (var other in existingGroup.Members)
                        {
                            if (other.Entry is not { } managedEntry) continue;
                            var evidence = ObserveManagedImportEntry(other, managedEntry, guarded, keys,
                                includeIdList: appsFolderKey is not null);
                            if (evidence.Identity.Key == identity ||
                                (appsFolderKey is not null && evidence.Identity.StableAppsFolderLaunchKey == appsFolderKey))
                                return (Change: (EntryChange?)null, Input: (string?)null, Hashes: hashes);
                            hashes.Add(other.Id, evidence.Hash);
                        }
                    }

                    var confirmed = NativeImports.Confirm(ImportPageSourceKind.InstalledApplications, entry.Key);
                    if (NativeImportCatalog.Facts(confirmed) != NativeImportCatalog.Facts(entry))
                        throw new ImportSourceChangedException("The installed application changed.");
                    return (Change: (EntryChange?)confirmed.CreateEntryChange(member.Id),
                        Input: (string?)(confirmed.SourcePath ?? confirmed.Target),
                        Hashes: hashes);
                });

                RequireCurrent();
                if (observation.Change is null)
                {
                    ReportWallStatus(ProductStrings.Get("Wall.AlreadyPinned"), origin);
                    return;
                }

                var placed = proposal.Document.EnumerateAllMembers().Single(item => item.Id == member.Id);
                var prepared = await PrepareAcceptedTargetImagesAsync([(placed, observation.Input, null)],
                    current.Generation, current.Settings, origin?.RasterizationScale ?? PrimaryDisplayScale,
                    RequireCurrent, CancellationToken.None);
                await RequireTargetSourcesCurrentAsync(prepared.Sources, prepared.IconObservations,
                    RequireCurrent, CancellationToken.None);
                await executor.ExecuteAsync(() =>
                {
                    var confirmed = NativeImports.Confirm(ImportPageSourceKind.InstalledApplications, entry.Key);
                    if (NativeImportCatalog.Facts(confirmed) != NativeImportCatalog.Facts(entry))
                        throw new ImportSourceChangedException("The installed application changed.");
                    return confirmed;
                });
                RequireCurrent();

                var error = await CommitProposalAsync(WithPreparedTargetImages(proposal, prepared.Members),
                    [observation.Change], preparedMedia: prepared.Assets,
                    expectedEntrySha256: observation.Hashes.Count > 0 ? observation.Hashes : null);
                if (error is not null) ReportWallStatus(error, origin);
            }
            catch (ImportSourceChangedException)
            {
                ReportWallStatus(ProductStrings.Get("Import.SourceChanged"), origin);
            }
        });

    private void SynchronizeLiveTiles(WallDocument document)
    {
        _liveTiles?.Synchronize(document, WeatherWallVisible);
    }
}
