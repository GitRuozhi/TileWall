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
            if (!token.IsCancellationRequested && (_pendingIconSources.Count > 0 || _recycleIconPending ||
                !ReferenceEquals(_iconBoundDocument, Document))) ScheduleFollowedIconWork();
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
        if (_followedIconFacts.Count > 0)
        {
            var live = groups.Values.SelectMany(group => group).Select(member =>
                FollowedIconObservationCache.Key(member.Images.FollowedIcon!, member.Images.IconSeries!))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var key in _followedIconFacts.Keys.Where(key => !live.Contains(key)).ToArray())
                _followedIconFactsDirty |= _followedIconFacts.Remove(key);
        }
        _followedIconGroups = groups;
        var recycleCandidates = members.Where(member => SystemRecycleBin.IsIdentity(member.TargetInput)).ToArray();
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
        if (!_recycleIconMembers.SetEquals(recycleIds))
        {
            _recycleIconMembers = recycleIds;
            _recycleIconPending = _recycleIconMembers.Count > 0;
            if (_recycleIconFull is { } full && _recycleIconFrames.TryGetValue(full, out var prepared))
                _puzzles.SetSystemRecycleBinIcon(_recycleIconMembers, prepared);
            else _puzzles.SetSystemRecycleBinIcon(_recycleIconMembers, null);
        }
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
            _followedIconWatches.Add(directory, host.WatchShellItems([directory],
                recursively: SystemRecycleBin.IsIdentity(directory), changed => FollowedShellChanged(directory, changed)));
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
        if (full is not { } state || full == _recycleIconFull) return;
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
        var stamp = await Task.Run(() => WallImageService.ObserveFollowedIcon(observation), token);
        if (stamp is not null && stamp == observation.Observation &&
            group.All(member => CurrentIconObservation(key, member).Observation == stamp)) return;
        var scale = Scale;
        var width = group.Max(member => IconWidth(member, scale));
        var height = group.Max(member => IconHeight(member, scale));
        var prepared = await _images.RefreshFollowedIconSeriesAsync(group[0], observation, width, height, token);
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
    private static bool SameIconPixels(AutomaticIconSeries old, AutomaticIconSeries next) =>
        old.Frames.Count == next.Frames.Count && old.Frames.Zip(next.Frames).All(frames =>
            frames.First.Media == frames.Second.Media && frames.First.Width == frames.Second.Width &&
            frames.First.Height == frames.Second.Height);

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
