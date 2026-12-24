using Microsoft.UI.Dispatching;
using TileWall.ApplicationModel;
using TileWall.Core.Entries;
using TileWall.Core.Imaging;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Shell.Interop;

namespace TileWall;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, IDisposable> _followedIconWatches = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Dictionary<string, HashSet<string>>> _followedIconsByDirectory =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingIconSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (FollowedIconSource Binding, AutomaticIconSeries Series)> _iconObservations =
        new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _followedIconFacts = new(StringComparer.Ordinal);
    private FollowedIconObservationCache? _followedIconCache;
    private readonly Dictionary<bool, PreparedAutomaticIconSeries> _recycleIconFrames = [];
    private readonly Dictionary<string, RecycleIconIdentity> _recycleIconIdentities = new(StringComparer.Ordinal);
    private Dictionary<string, WallMember[]> _followedIconGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WallMember> _pendingDualThemeBackfill = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dualThemeBackfillAttempted = new(StringComparer.Ordinal);
    private HashSet<string> _recycleIconMembers = new(StringComparer.Ordinal);
    private ShellMessageHost? _followedIconHost;
    private DispatcherQueueTimer? _followedIconWake;
    private CancellationTokenSource? _followedIconLifetime;
    private WallDocument? _iconBoundDocument;
    private Task? _followedIconWork;
    private bool _recycleIconPending, _recycleIconVisible, _followedIconFactsDirty;
    private bool? _recycleIconFull;

    private sealed record RecycleIconIdentity(ManagedEntryReference? Entry, string? Input, bool Matches);

    internal async Task InitializeFollowedIconsAsync(ShellMessageHost host, CancellationToken token)
    {
        if (_followedIconLifetime is not null || _windowClosing || ShutdownStarted) return;
        _followedIconHost = host;
        _followedIconLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _followedIconWake = DispatcherQueue.CreateTimer();
        _followedIconWake.IsRepeating = false;
        _followedIconWake.Tick += (_, _) => StartFollowedIconWork();
        host.TaskbarCreated += RestoreFollowedIconWatches;
        StartFollowedIconWork();
        if (_followedIconWork is { } work) await work;
    }

    private void ObserveWallIconVisibility(IReadOnlySet<string> visible)
    {
        if (_followedIconLifetime is null || ShutdownStarted) return;
        var recycleVisible = visible.Overlaps(_recycleIconMembers);
        if (recycleVisible && !_recycleIconVisible) _recycleIconPending = true;
        _recycleIconVisible = recycleVisible;
        if (_recycleIconPending || !ReferenceEquals(_iconBoundDocument, Document)) ScheduleFollowedIconWork();
    }

    internal void NotifyFollowedPackageChanged(string? family)
    {
        if (_followedIconLifetime is null || ShutdownStarted) return;
        foreach (var (key, members) in _followedIconGroups)
            if (members[0].Images.FollowedIcon is { Kind: FollowedIconKind.Package } source &&
                (string.IsNullOrEmpty(family) || source.Source.AsSpan("shell:AppsFolder\\".Length)
                    .StartsWith(family + "!", StringComparison.OrdinalIgnoreCase)))
                _pendingIconSources.Add(key);
        if (_pendingIconSources.Count != 0) ScheduleFollowedIconWork();
    }

    private void RestoreFollowedIconWatches()
    {
        foreach (var watch in _followedIconWatches.Values) watch.Dispose();
        _followedIconWatches.Clear();
        _iconBoundDocument = null;
        _pendingIconSources.UnionWith(_followedIconGroups.Keys);
        _recycleIconPending = _recycleIconMembers.Count > 0;
        ScheduleFollowedIconWork();
    }

    private void ScheduleFollowedIconWork()
    {
        if (_followedIconWake is not { } wake || ShutdownStarted) return;
        if (wake.IsRunning) return;
        wake.Interval = TimeSpan.FromMilliseconds(250);
        wake.Start();
    }

    private void StartFollowedIconWork()
    {
        if (_followedIconLifetime is not { IsCancellationRequested: false } lifetime ||
            _followedIconWork is { IsCompleted: false } || ShutdownStarted || !_hasDocument || _viewBlocked) return;
        _followedIconWork = RunFollowedIconWorkAsync(lifetime.Token);
    }

    private async Task RunFollowedIconWorkAsync(CancellationToken token)
    {
        await Task.Yield();
        try
        {
            if (_followedIconCache is null)
            {
                _followedIconCache = new(_session.DataRoot);
                _followedIconFacts = await Task.Run(_followedIconCache.Read, token);
            }
            if (!ReferenceEquals(_iconBoundDocument, Document)) await SyncFollowedIconSourcesAsync(token);
            var keys = _pendingIconSources.ToArray();
            _pendingIconSources.Clear();
            if (_recycleIconPending)
            {
                _recycleIconPending = false;
                await RefreshRecycleBinIconAsync(token);
            }
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                if (!_followedIconGroups.TryGetValue(key, out var group)) continue;
                if (!CanAcceptFollowedIconWrite)
                {
                    _pendingIconSources.Add(key);
                    continue;
                }
                try { await RefreshBoundIconAsync(key, group, token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                    InvalidOperationException or System.Runtime.InteropServices.COMException)
                { AppLog.Warn("FollowedIcon", ex.GetType().Name); }
            }
            if (_pendingDualThemeBackfill.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                if (CanAcceptFollowedIconWrite)
                {
                    var batch = _pendingDualThemeBackfill.Values.ToArray();
                    _pendingDualThemeBackfill.Clear();
                    try { await BackfillDualThemeIconsAsync(batch, token); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                        InvalidOperationException or System.Runtime.InteropServices.COMException)
                    { AppLog.Warn("DualThemeBackfill", ex.GetType().Name); }
                }
            }
            if (_followedIconFactsDirty)
            {
                _followedIconFactsDirty = false;
                var snapshot = new Dictionary<string, string>(_followedIconFacts, StringComparer.Ordinal);
                await Task.Run(() => _followedIconCache.Publish(snapshot), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { AppLog.Warn("FollowedIcon", ex.GetType().Name); }
        finally
        {
            _followedIconWork = null;
            if (!token.IsCancellationRequested && (_pendingIconSources.Count > 0 || _pendingDualThemeBackfill.Count > 0 ||
                _recycleIconPending || !ReferenceEquals(_iconBoundDocument, Document))) ScheduleFollowedIconWork();
        }
    }

    private async Task SyncFollowedIconSourcesAsync(CancellationToken token)
    {
        var document = Document;
        var members = document.EnumerateAllMembers().Where(IsAutomaticIconMember).ToArray();
        var groups = members.Where(member => member.ResourceOrigin == MemberResourceOrigin.Local &&
                member.Images is { IconSeries: not null, FollowedIcon: not null })
            .GroupBy(member => FollowedIconKey(member.Images.FollowedIcon!), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, group) in groups)
            if (!_followedIconGroups.TryGetValue(key, out var previous) || group.Any(member =>
                !previous.Any(old => SameFollowedIconMember(old, member)))) _pendingIconSources.Add(key);
        foreach (var key in _iconObservations.Keys.Except(groups.Keys, StringComparer.OrdinalIgnoreCase).ToArray())
            _iconObservations.Remove(key);
        var backfillCandidates = document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members)
            .Where(member => IsEligibleForDualThemeBackfill(member) &&
                (_images.HasBundledLightVariant(member.Images.IconSeries!.Identity) ||
                 IsLegacyWebsiteBackfillCandidate(member) ||
                 member.Images.FollowedIcon is null && IsLegacyPackageBackfillCandidate(member)))
            .ToArray();
        if (_followedIconFacts.Count > 0)
        {
            var live = groups.Values.SelectMany(group => group).Select(member =>
                FollowedIconObservationCache.Key(member.Images.FollowedIcon!, member.Images.IconSeries!))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var member in backfillCandidates)
                live.Add(DualThemeBackfillFactKey(member));
            foreach (var key in _followedIconFacts.Keys.Where(key => !live.Contains(key)).ToArray())
                _followedIconFactsDirty |= _followedIconFacts.Remove(key);
        }
        _pendingDualThemeBackfill.Clear();
        foreach (var member in backfillCandidates)
        {
            var attemptKey = DualThemeBackfillAttemptKey(member);
            if (_dualThemeBackfillAttempted.Contains(attemptKey) ||
                _followedIconFacts.ContainsKey(DualThemeBackfillFactKey(member)))
                continue;
            _pendingDualThemeBackfill[member.Id] = member;
        }
        _followedIconGroups = groups;
        var recycleCandidates = members.Where(member =>
            member.Images.IsResponsiveEnabled &&
            member.Images.IconSource is IconSourcePreference.Auto or IconSourcePreference.Shell &&
            SystemRecycleBin.IsIdentity(member.TargetInput)).ToArray();
        foreach (var id in _recycleIconIdentities.Keys.Except(recycleCandidates.Select(member => member.Id)).ToArray())
            _recycleIconIdentities.Remove(id);
        foreach (var member in recycleCandidates)
        {
            if (_recycleIconIdentities.TryGetValue(member.Id, out var prior) &&
                prior.Entry == member.Entry && prior.Input == member.TargetInput) continue;
            var path = _session.ManagedEntryPath(member);
            var matches = path is not null && await Task.Run(() =>
                IsVerifiedSystemRecycleBin(path), token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(document, Document)) return;
            _recycleIconIdentities[member.Id] = new(member.Entry, member.TargetInput, matches);
        }
        var recycleIds = _recycleIconIdentities.Where(pair => pair.Value.Matches)
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        var recycleMembersChanged = !_recycleIconMembers.SetEquals(recycleIds);
        if (recycleMembersChanged)
        {
            _recycleIconMembers = recycleIds;
            _recycleIconPending = _recycleIconMembers.Count > 0;
        }
        if (_recycleIconMembers.Count > 0 && _recycleIconFull is { } full &&
            _recycleIconFrames.TryGetValue(full, out var prepared))
            _puzzles.SetSystemRecycleBinIcon(_recycleIconMembers, prepared);
        else if (recycleMembersChanged)
            _puzzles.SetSystemRecycleBinIcon(_recycleIconMembers, null);
        _iconBoundDocument = document;
        UpdateFollowedIconWatches();
    }

    private void UpdateFollowedIconWatches()
    {
        if (_followedIconHost is not { } host) return;
        var index = new Dictionary<string, Dictionary<string, HashSet<string>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, group) in _followedIconGroups)
        foreach (var path in group.SelectMany(member => WallImageService.IconDependencyPaths(CurrentIconObservation(key, member)))
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetDirectoryName(path) is not { } directory) continue;
            if (!index.TryGetValue(directory, out var sources))
                index.Add(directory, sources = new(StringComparer.OrdinalIgnoreCase));
            if (!sources.TryGetValue(path, out var keys))
                sources.Add(path, keys = new(StringComparer.OrdinalIgnoreCase));
            keys.Add(key);
        }
        _followedIconsByDirectory = index;
        var directories = index.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_recycleIconMembers.Count > 0) directories.Add(SystemRecycleBin.ParsingName);
        foreach (var directory in _followedIconWatches.Keys.Except(directories, StringComparer.OrdinalIgnoreCase).ToArray())
        {
            _followedIconWatches[directory].Dispose();
            _followedIconWatches.Remove(directory);
        }
        foreach (var directory in directories)
        {
            if (_followedIconWatches.ContainsKey(directory)) continue;
            var isRecycle = SystemRecycleBin.IsIdentity(directory);
            _followedIconWatches.Add(directory, host.WatchShellItems([directory],
                recursively: isRecycle, changed => FollowedShellChanged(directory, changed),
                watchImageUpdates: isRecycle));
        }
    }

    private void FollowedShellChanged(string directory, ShellItemChange change)
    {
        if (ShutdownStarted) return;
        if (SystemRecycleBin.IsIdentity(directory)) _recycleIconPending = true;
        else if (_followedIconsByDirectory.TryGetValue(directory, out var sources))
        {
            if (change.UpdatedDirectory || change.FirstPath is null && change.SecondPath is null)
            {
                foreach (var keys in sources.Values) _pendingIconSources.UnionWith(keys);
                _recentAppsCatalog?.NotifyExecutableChanges(sources.Keys);
            }
            else
            {
                var paths = new List<string>(2);
                if (change.FirstPath is { } first && sources.TryGetValue(first, out var before))
                {
                    _pendingIconSources.UnionWith(before);
                    paths.Add(first);
                }
                if (change.SecondPath is { } second && sources.TryGetValue(second, out var after))
                {
                    _pendingIconSources.UnionWith(after);
                    paths.Add(second);
                }
                if (paths.Count > 0) _recentAppsCatalog?.NotifyExecutableChanges(paths);
            }
        }
        if (_recycleIconPending || _pendingIconSources.Count > 0) ScheduleFollowedIconWork();
    }

    private async Task RefreshRecycleBinIconAsync(CancellationToken token)
    {
        if (_recycleIconMembers.Count == 0) return;
        var full = await Task.Run(SystemRecycleBin.IsFull, token);
        if (full is not { } state) return;
        if (state == _recycleIconFull)
        {
            if (_recycleIconFrames.TryGetValue(state, out var existing))
                _puzzles.SetSystemRecycleBinIcon(_recycleIconMembers, existing);
            return;
        }
        if (!_recycleIconFrames.TryGetValue(state, out var prepared))
        {
            prepared = await _images.PrepareSystemRecycleBinIconAsync(state, token);
            if (prepared is null) return;
            _recycleIconFrames[state] = prepared;
        }
        token.ThrowIfCancellationRequested();
        if (_recycleIconPending) return;
        _recycleIconFull = state;
        _puzzles.SetSystemRecycleBinIcon(_recycleIconMembers, prepared);
    }

    private async Task RefreshBoundIconAsync(string key, WallMember[] group, CancellationToken token)
    {
        var observation = CurrentIconObservation(key, group[0]);
        var effectiveObservation = observation;
        if (observation.Kind == FollowedIconKind.Shortcut &&
            group.Length == 1 &&
            await Task.Run(() => _images.ResolvePreferredShortcutIconSource(group[0], observation.Source), token) is { } preferred &&
            !string.Equals(preferred, observation.Source, StringComparison.OrdinalIgnoreCase))
        {
            effectiveObservation = observation with { Source = preferred, Observation = null };
        }
        var stamp = await Task.Run(() => WallImageService.ObserveFollowedIcon(effectiveObservation), token);
        if (ReferenceEquals(effectiveObservation, observation) &&
            stamp is not null && stamp == observation.Observation &&
            group.All(member => CurrentIconObservation(key, member).Observation == stamp)) return;
        var scale = Scale;
        var width = group.Max(member => IconWidth(member, scale));
        var height = group.Max(member => IconHeight(member, scale));
        var prepared = await _images.RefreshFollowedIconSeriesAsync(group[0], effectiveObservation, width, height, token);
        token.ThrowIfCancellationRequested();
        if (prepared?.FollowedIcon is not { } refreshed || prepared.SourceStillCurrent?.Invoke() != true) return;
        if (_pendingIconSources.Contains(key) || !CanAcceptFollowedIconWrite)
        { _pendingIconSources.Add(key); return; }
        var document = Document;
        var previous = group.ToDictionary(member => member.Id, StringComparer.Ordinal);
        var changes = new Dictionary<string, AutomaticIconSeries>(StringComparer.Ordinal);
        foreach (var member in document.EnumerateAllMembers())
        {
            if (!previous.TryGetValue(member.Id, out var old) || !SameFollowedIconMember(old, member)) continue;
            if (SameIconPixels(member.Images.IconSeries!, prepared.Series))
            {
                var bound = member.Images.FollowedIcon!;
                if (bound with { Observation = refreshed.Observation } == refreshed &&
                    refreshed.Observation is { } refreshedStamp)
                {
                    var cacheKey = FollowedIconObservationCache.Key(bound, member.Images.IconSeries!);
                    if (_followedIconFacts.GetValueOrDefault(cacheKey) != refreshedStamp)
                    {
                        _followedIconFacts[cacheKey] = refreshedStamp;
                        _followedIconFactsDirty = true;
                    }
                }
                continue;
            }
            var bounds = member.LocalBounds;
            changes.Add(member.Id, AutomaticIconSeriesRules.SelectForSize(prepared.Series, bounds.Width, bounds.Height,
                IconWidth(member, scale), IconHeight(member, scale)));
        }
        if (changes.Count > 0)
        {
            var next = document with
            {
                Generation = checked(document.Generation + 1),
                Lanes = document.Lanes.Select(lane => lane with
                {
                    Groups = lane.Groups.Select(start => start with
                    {
                        Members = start.Members.Select(member => changes.TryGetValue(member.Id, out var series)
                            ? member with { Images = member.Images with { IconSeries = series, FollowedIcon = refreshed } }
                            : member).ToArray(),
                    }).ToArray(),
                }).ToArray(),
            };
            var proposal = new WallProposal(next, WallLayoutEngine.Measure(next, _metrics));
            var error = await CommitProposalAsync(proposal, preparedMedia: prepared.Assets, background: true,
                prepareFormalMedia: false, followedIconRefresh: true);
            if (error is not null) { AppLog.Warn("FollowedIconSave", error); return; }
        }
        _iconObservations[key] = (refreshed, prepared.Series);
        UpdateFollowedIconWatches();
    }

    private async Task BackfillDualThemeIconsAsync(WallMember[] batch, CancellationToken token)
    {
        var scale = Scale;
        var upgrades = new Dictionary<string, (WallMember Original, AutomaticIconSeries Series,
            FollowedIconSource? Followed, Func<bool>? StillCurrent, IReadOnlyList<PreparedMediaAsset> Assets)>(StringComparer.Ordinal);

        foreach (var member in batch)
        {
            token.ThrowIfCancellationRequested();
            if (!IsEligibleForDualThemeBackfill(member)) continue;
            var series = member.Images.IconSeries!;
            var attemptKey = DualThemeBackfillAttemptKey(member);
            if (_dualThemeBackfillAttempted.Contains(attemptKey)) continue;

            if (_images.HasBundledLightVariant(series.Identity))
            {
                var lightAsset = await _images.TryPrepareBundledLightMediaAssetAsync(series.Identity, token);
                if (lightAsset is null)
                {
                    _dualThemeBackfillAttempted.Add(attemptKey);
                    continue;
                }
                var reference = series.Frames[Math.Clamp(series.SelectedFrame, 0, series.Frames.Count - 1)];
                var (w, h) = _images.TryResolveBundledLightAsset(series.Identity, out _, out _, out _, out _,
                    out var sourceWidth, out var sourceHeight)
                    ? (sourceWidth ?? reference.Width, sourceHeight ?? reference.Height)
                    : (reference.Width, reference.Height);
                var upgraded = series with
                {
                    LightFrames = [new AutomaticIconFrame(lightAsset.Reference, w, h)],
                    LightSelectedFrame = 0,
                };
                upgrades[member.Id] = (member, upgraded, member.Images.FollowedIcon, null, [lightAsset]);
            }
            else if (IsLegacyWebsiteBackfillCandidate(member))
            {
                var width = IconWidth(member, scale);
                var height = IconHeight(member, scale);
                var entryPath = _session.ManagedEntryPath(member) ?? member.TargetInput;
                var probeMember = member with { Images = member.Images with { IconSeries = null, FollowedIcon = null } };
                var prepared = await _images.PrepareAutomaticIconSeriesAsync(probeMember, entryPath, width, height, token);
                token.ThrowIfCancellationRequested();
                if (prepared is null || prepared.Series.LightFrames is not { Count: > 0 } ||
                    prepared.SourceStillCurrent?.Invoke() == false)
                {
                    _dualThemeBackfillAttempted.Add(attemptKey);
                    continue;
                }
                var bounds = member.LocalBounds;
                var sized = AutomaticIconSeriesRules.SelectForSize(prepared.Series, bounds.Width, bounds.Height, width, height);
                upgrades[member.Id] = (member, sized, prepared.FollowedIcon, prepared.SourceStillCurrent, prepared.Assets);
            }
            else if (member.Images.FollowedIcon is null && IsLegacyPackageBackfillCandidate(member))
            {
                var width = IconWidth(member, scale);
                var height = IconHeight(member, scale);
                var entryPath = _session.ManagedEntryPath(member);
                var prepared = await _images.RefreshLegacyPackageDualThemeAsync(member, entryPath, width, height, token);
                token.ThrowIfCancellationRequested();
                if (prepared is null || prepared.SourceStillCurrent?.Invoke() == false)
                {
                    _dualThemeBackfillAttempted.Add(attemptKey);
                    continue;
                }
                if (prepared.Series.LightFrames is not { Count: > 0 })
                {
                    _dualThemeBackfillAttempted.Add(attemptKey);
                    if (prepared.FollowedIcon?.Observation is { } obs)
                    {
                        var factKey = DualThemeBackfillFactKey(member);
                        if (_followedIconFacts.GetValueOrDefault(factKey) != obs)
                        {
                            _followedIconFacts[factKey] = obs;
                            _followedIconFactsDirty = true;
                        }
                    }
                    continue;
                }
                var bounds = member.LocalBounds;
                var sized = AutomaticIconSeriesRules.SelectForSize(prepared.Series, bounds.Width, bounds.Height, width, height);
                upgrades[member.Id] = (member, sized, prepared.FollowedIcon, prepared.SourceStillCurrent, prepared.Assets);
            }
        }

        if (upgrades.Count == 0) return;
        token.ThrowIfCancellationRequested();
        if (!CanAcceptFollowedIconWrite)
        {
            foreach (var member in batch) _pendingDualThemeBackfill[member.Id] = member;
            return;
        }

        var document = Document;
        var accepted = new Dictionary<string, (AutomaticIconSeries Series, FollowedIconSource? Followed)>(StringComparer.Ordinal);
        var assetsBySha = new Dictionary<string, PreparedMediaAsset>(StringComparer.Ordinal);
        var observedUpdates = new List<(string Key, FollowedIconSource Binding, AutomaticIconSeries Series)>();

        foreach (var member in document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members))
        {
            if (!upgrades.TryGetValue(member.Id, out var upgrade)) continue;
            if (!IsEligibleForDualThemeBackfill(member) || !SameFollowedIconMember(upgrade.Original, member)) continue;
            if (upgrade.StillCurrent?.Invoke() == false) continue;
            if (SameIconPixels(member.Images.IconSeries!, upgrade.Series))
            {
                _dualThemeBackfillAttempted.Add(DualThemeBackfillAttemptKey(member));
                continue;
            }
            accepted[member.Id] = (upgrade.Series, upgrade.Followed ?? member.Images.FollowedIcon);
            foreach (var asset in upgrade.Assets)
                assetsBySha.TryAdd(asset.Reference.Sha256, asset);
            if (upgrade.Followed is { } binding)
                observedUpdates.Add((FollowedIconKey(binding), binding, upgrade.Series));
        }

        if (accepted.Count == 0) return;
        var next = document with
        {
            Generation = checked(document.Generation + 1),
            Lanes = document.Lanes.Select(lane => lane with
            {
                Groups = lane.Groups.Select(start => start with
                {
                    Members = start.Members.Select(member => accepted.TryGetValue(member.Id, out var change)
                        ? member with { Images = member.Images with { IconSeries = change.Series, FollowedIcon = change.Followed } }
                        : member).ToArray(),
                }).ToArray(),
            }).ToArray(),
        };
        var proposal = new WallProposal(next, WallLayoutEngine.Measure(next, _metrics));
        var error = await CommitProposalAsync(proposal, preparedMedia: assetsBySha.Values.ToArray(), background: true,
            prepareFormalMedia: false, followedIconRefresh: true);
        if (error is not null)
        {
            AppLog.Warn("DualThemeBackfillSave", error);
            return;
        }
        foreach (var (id, upgrade) in upgrades)
            if (accepted.ContainsKey(id))
                _dualThemeBackfillAttempted.Add(DualThemeBackfillAttemptKey(upgrade.Original));
        if (observedUpdates.Count > 0)
        {
            foreach (var (key, binding, series) in observedUpdates)
                _iconObservations[key] = (binding, series);
            UpdateFollowedIconWatches();
        }
    }

    private FollowedIconSource CurrentIconObservation(string key, WallMember member)
    {
        var bound = member.Images.FollowedIcon!;
        var series = member.Images.IconSeries!;
        if (_iconObservations.TryGetValue(key, out var observed) && SameIconPixels(series, observed.Series))
            return observed.Binding;
        if (_followedIconFacts.Count > 0 && _followedIconFacts.TryGetValue(
            FollowedIconObservationCache.Key(bound, series), out var stamp)) return bound with { Observation = stamp };
        return bound;
    }

    private bool IsVerifiedSystemRecycleBin(string path)
    {
        try
        {
            var before = PeIconResourceReader.ResourceFileStamp(path);
            if (_session.LinkFiles.Read(path) is not { HasIdList: true, ShellIdListHash: { } hash }) return false;
            var expected = ShellItemCatalog.ReadForLink(SystemRecycleBin.ParsingName).Identity;
            return LaunchIdentityService.ForShellIdList(hash).Key == expected.Key &&
                before == PeIconResourceReader.ResourceFileStamp(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Runtime.InteropServices.COMException)
        { return false; }
    }

    private int IconWidth(WallMember member, double scale) =>
        Math.Max(1, (int)Math.Ceiling(_metrics.WidthOf(member.LocalBounds.Width) * scale));
    private int IconHeight(WallMember member, double scale) =>
        Math.Max(1, (int)Math.Ceiling(_metrics.HeightOf(member.LocalBounds.Height) * scale));

    private static string FollowedIconKey(FollowedIconSource source) =>
        $"{source.Kind}|{source.Source}|{(source.Kind == FollowedIconKind.Resource ? source.ResourceIndex : null)}";
    private static bool IsAutomaticIconMember(WallMember member) =>
        member is TileMember or PuzzleMember && member.Images.Kind == MemberImageSourceKind.Automatic;
    private static bool SameFollowedIconMember(WallMember old, WallMember current) =>
        old.Id == current.Id && old.ResourceOrigin == current.ResourceOrigin && old.Entry == current.Entry &&
        old.TargetInput == current.TargetInput && old.SourceShortcutPath == current.SourceShortcutPath &&
        old.Images.FollowedIcon == current.Images.FollowedIcon &&
        AutomaticIconSeriesRules.SameSeries(old.Images.IconSeries, current.Images.IconSeries);
    private static bool IsEligibleForDualThemeBackfill(WallMember member) =>
        member is TileMember &&
        member.ResourceOrigin == MemberResourceOrigin.Local &&
        member.Images.Kind == MemberImageSourceKind.Automatic &&
        member.Images.ResponsiveMode == ResponsiveAppearanceMode.Auto &&
        member.Images.IconSource == IconSourcePreference.Auto &&
        member.Images.AutoAppearance != false &&
        member.Images.IconSeries is { LightFrames: null };

    private bool IsLegacyWebsiteBackfillCandidate(WallMember member) =>
        member.Images.IconSeries?.Identity is { } id &&
        !id.StartsWith("website:", StringComparison.Ordinal) &&
        member.TargetInput is { } input &&
        Uri.TryCreate(input, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" &&
        _images.HasBundledLightVariant("website:" + uri.Host);

    private static bool IsLegacyPackageBackfillCandidate(WallMember member) =>
        member.Images.IconSeries?.Identity is { } id &&
        (id.StartsWith("package:", StringComparison.Ordinal) ||
         member.TargetInput?.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase) == true ||
         id.StartsWith("protocol-logo:", StringComparison.Ordinal) ||
         member.Entry?.Kind == ManagedEntryKind.Url &&
         member.TargetInput is { } uriInput && Uri.TryCreate(uriInput, UriKind.Absolute, out var uri) &&
         !uri.IsFile && uri.Scheme is not ("http" or "https") ||
         member.Entry?.Kind == ManagedEntryKind.Lnk &&
         (id.StartsWith("shell-", StringComparison.Ordinal) ||
          id.StartsWith("browser-logo:", StringComparison.Ordinal)));

    private static string DualThemeBackfillAttemptKey(WallMember member) =>
        $"{member.Id}|{member.Images.IconSeries?.Identity}|{member.Entry?.ObjectId}|{member.TargetInput}";

    private static string DualThemeBackfillFactKey(WallMember member) =>
        "dual-backfill-v2:" + DualThemeBackfillAttemptKey(member);

    private static bool SameIconPixels(AutomaticIconSeries old, AutomaticIconSeries next) =>
        SameIconFrameList(old.Frames, next.Frames) &&
        SameIconFrameList(old.LightFrames, next.LightFrames);

    private static bool SameIconFrameList(IReadOnlyList<AutomaticIconFrame>? left, IReadOnlyList<AutomaticIconFrame>? right)
    {
        if (left is null || left.Count == 0) return right is null || right.Count == 0;
        if (right is null || left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (left[i].Media != right[i].Media || left[i].Width != right[i].Width || left[i].Height != right[i].Height)
                return false;
        }
        return true;
    }

    private async Task StopFollowedIconsAsync()
    {
        if (_followedIconLifetime is not { } lifetime) return;
        if (_followedIconHost is { } host) host.TaskbarCreated -= RestoreFollowedIconWatches;
        _followedIconWake?.Stop();
        foreach (var watch in _followedIconWatches.Values) watch.Dispose();
        _followedIconWatches.Clear();
        lifetime.Cancel();
        if (_followedIconWork is { } work) await work;
        lifetime.Dispose();
        _followedIconLifetime = null;
    }
}
