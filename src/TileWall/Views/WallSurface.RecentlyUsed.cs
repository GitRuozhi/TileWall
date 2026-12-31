using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TileWall.ApplicationModel;
using TileWall.Core.Grid;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Resources;
using TileWall.Views.Feedback;
using Windows.Foundation;

namespace TileWall.Views;

public sealed partial class WallSurface
{
    private sealed record RecentItemView(PuzzleMember Member, DipRect Area, MemberTile Tile, string GroupId, bool IsFolderGroup);

    private readonly Dictionary<string, RecentItemView> _recentViews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Border> _folderPlaceholders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _automaticGroupIds = new(StringComparer.Ordinal);
    private string? _recentGroupId;
    private string? _recentlyAddedGroupId;

    internal Func<IReadOnlyList<RecentWallItem>>? ReadRecentItems { get; set; }
    internal Func<IReadOnlyList<RecentWallItem>>? ReadRecentlyAddedItems { get; set; }
    internal Func<string, IReadOnlyList<RecentWallItem>>? ReadFolderGroupItems { get; set; }
    internal Func<string, FolderGroupSnapshot?>? ResolveFolderGroupSnapshot { get; set; }
    internal Func<string, MemberTransition?>? ResolveRecentTransition { get; set; }
    internal event Action<int>? NewRecentlyUsedGroupRequested;
    internal event Action<int>? NewRecentlyAddedGroupRequested;
    internal event Action<int>? NewFolderGroupRequested;
    internal event Action<string>? RetryFolderGroupRequested;
    internal event Action<string>? RebindFolderGroupRequested;
    internal event Action<string>? RemoveRecentlyUsedGroupRequested;

    internal static string? GroupTitle(StartGroup group) => group.Kind switch
    {
        StartGroupKind.RecentlyUsed => ProductStrings.Get("Wall.RecentlyUsedGroup.Title"),
        StartGroupKind.RecentlyAdded => ProductStrings.Get("Wall.RecentlyAddedGroup.Title"),
        StartGroupKind.Folder => FolderGroupRules.DefaultDisplayTitle(group.Folder?.Path ?? string.Empty),
        _ => group.Title,
    };

    internal static IReadOnlyList<WallLane> AppendAutomaticPreviewGroup(IReadOnlyList<WallLane> source, StartGroupKind kind)
    {
        WallLane[] lanes = source.Count == 0 ? [new() { Groups = [] }] : source.ToArray();
        var ids = lanes.SelectMany(lane => lane.Groups).Select(group => group.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var id = kind == StartGroupKind.RecentlyUsed ? "preview-recently-used" : "preview-recently-added";
        while (ids.Contains(id)) id += "-";
        var group = new StartGroup { Id = id, Kind = kind, Members = [] };
        var lane = Math.Max(0, Array.FindLastIndex(lanes, candidate => candidate.Groups.Count != 0));
        lanes[lane] = lanes[lane] with { Groups = [.. lanes[lane].Groups, group with { ReservedRows = group.AutomaticRows }] };
        return lanes;
    }

    internal static IReadOnlyList<WallLane> InsertAutomaticPreviewGroups(IReadOnlyList<WallLane> source, WallDocument original,
        bool includeRecentlyUsed, bool includeRecentlyAdded, bool singleColumn)
    {
        bool Wanted(StartGroup group) =>
            includeRecentlyUsed && group.IsRecentlyUsed ||
            includeRecentlyAdded && group.Kind == StartGroupKind.RecentlyAdded;

        WallLane[] lanes = source.Count == 0 ? [new() { Groups = [] }] : source.ToArray();
        var ids = lanes.SelectMany(lane => lane.Groups).Select(group => group.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        StartGroup PreviewCopy(StartGroup group)
        {
            var id = group.IsRecentlyUsed ? "preview-recently-used" : "preview-recently-added";
            while (!ids.Add(id)) id += "-";
            return group with { Id = id, Members = [], ReservedRows = group.AutomaticRows };
        }

        var placedRecentlyUsed = !includeRecentlyUsed;
        var placedRecentlyAdded = !includeRecentlyAdded;

        if (singleColumn)
        {
            var flat = lanes[0].Groups.ToList();
            var originalGroups = original.Lanes.SelectMany(lane => lane.Groups).ToArray();
            for (var index = 0; index < originalGroups.Length; index++)
            {
                var group = originalGroups[index];
                if (!Wanted(group)) continue;
                var insertAt = flat.Count;
                for (var next = index + 1; next < originalGroups.Length; next++)
                {
                    var found = flat.FindIndex(candidate => string.Equals(candidate.Id, originalGroups[next].Id, StringComparison.Ordinal));
                    if (found >= 0) { insertAt = found; break; }
                }
                flat.Insert(insertAt, PreviewCopy(group));
                if (group.IsRecentlyUsed) placedRecentlyUsed = true;
                else placedRecentlyAdded = true;
            }
            lanes[0] = lanes[0] with { Groups = flat };
        }
        else
        {
            var laneCount = Math.Min(lanes.Length, original.Lanes.Count);
            for (var laneIndex = 0; laneIndex < laneCount; laneIndex++)
            {
                var originalLane = original.Lanes[laneIndex];
                if (!originalLane.Groups.Any(Wanted)) continue;
                var hasProjected = lanes[laneIndex].Groups.Count > 0;
                var onlyAutomatic = originalLane.Groups.All(group => group.IsAutomatic);
                if (!hasProjected && !onlyAutomatic) continue;

                var projectedById = lanes[laneIndex].Groups.ToDictionary(group => group.Id, StringComparer.Ordinal);
                var rebuilt = new List<StartGroup>(lanes[laneIndex].Groups.Count + 2);
                foreach (var group in originalLane.Groups)
                {
                    if (Wanted(group))
                    {
                        rebuilt.Add(PreviewCopy(group));
                        if (group.IsRecentlyUsed) placedRecentlyUsed = true;
                        else placedRecentlyAdded = true;
                    }
                    else if (projectedById.Remove(group.Id, out var projected))
                    {
                        rebuilt.Add(projected);
                    }
                }
                foreach (var remaining in lanes[laneIndex].Groups)
                    if (projectedById.ContainsKey(remaining.Id)) rebuilt.Add(remaining);
                lanes[laneIndex] = lanes[laneIndex] with { Groups = rebuilt };
            }
        }

        IReadOnlyList<WallLane> result = lanes;
        if (!placedRecentlyUsed) result = AppendAutomaticPreviewGroup(result, StartGroupKind.RecentlyUsed);
        if (!placedRecentlyAdded) result = AppendAutomaticPreviewGroup(result, StartGroupKind.RecentlyAdded);
        return result;
    }

    internal bool IsAutomaticGroup(string? groupId) => groupId is not null && _automaticGroupIds.Contains(groupId);

    internal IReadOnlyList<RecentWallItem> ReadAutomaticItems(StartGroup group) => group.Kind switch
    {
        StartGroupKind.RecentlyUsed => ReadRecentItems?.Invoke() ?? [],
        StartGroupKind.RecentlyAdded => ReadRecentlyAddedItems?.Invoke() ?? [],
        StartGroupKind.Folder => ReadFolderGroupItems?.Invoke(group.Id) ?? [],
        _ => [],
    };

    internal IReadOnlyList<RecentWallItem> ReadAutomaticItems(StartGroupKind kind) =>
        (kind == StartGroupKind.RecentlyUsed ? ReadRecentItems : ReadRecentlyAddedItems)?.Invoke() ?? [];

    internal RecentWallItem? FindAutomaticItem(string memberId, out bool isFolderGroup)
    {
        isFolderGroup = false;
        if (ReadRecentItems?.Invoke().FirstOrDefault(item => item.Source.Id == memberId) is { } recent)
            return recent;
        if (ReadRecentlyAddedItems?.Invoke().FirstOrDefault(item => item.Source.Id == memberId) is { } added)
            return added;
        if (_document is not null && ReadFolderGroupItems is not null)
        {
            foreach (var group in _document.Lanes.SelectMany(lane => lane.Groups))
            {
                if (group.Kind != StartGroupKind.Folder) continue;
                if (ReadFolderGroupItems(group.Id).FirstOrDefault(item => item.Source.Id == memberId) is { } folderItem)
                {
                    isFolderGroup = true;
                    return folderItem;
                }
            }
        }
        return null;
    }

    internal void RefreshRecentlyUsedItems()
    {
        var automaticGroups = _document?.Lanes.SelectMany(lane => lane.Groups).Where(group => group.IsAutomatic).ToArray() ?? [];
        _automaticGroupIds.Clear();
        foreach (var group in automaticGroups) _automaticGroupIds.Add(group.Id);
        _recentGroupId = automaticGroups.FirstOrDefault(group => group.IsRecentlyUsed)?.Id;
        _recentlyAddedGroupId = automaticGroups.FirstOrDefault(group => group.Kind == StartGroupKind.RecentlyAdded)?.Id;
        if (Geometry is null || automaticGroups.Length == 0)
        {
            ClearRecentItemViews();
            return;
        }

        var visibleIds = new HashSet<string>(StringComparer.Ordinal);
        var activePlaceholders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in automaticGroups)
            if (Geometry.Groups.FirstOrDefault(item => item.GroupId == group.Id) is { } placement)
                RefreshAutomaticItemViews(group, placement, visibleIds, activePlaceholders);
        foreach (var id in _recentViews.Keys.Where(id => !visibleIds.Contains(id)).ToArray()) RemoveRecentItemView(id);
        foreach (var id in _folderPlaceholders.Keys.Where(id => !activePlaceholders.Contains(id)).ToArray()) RemoveFolderPlaceholder(id);
        UpdateRecentItemInteraction();
    }

    private void RefreshAutomaticItemViews(StartGroup group, GroupPlacement placement,
        HashSet<string> visibleIds, HashSet<string> activePlaceholders)
    {
        var membersY = placement.TitleBounds.Y + placement.TitleBounds.Height + _metrics.TitleToMembersGap;
        var isFolder = group.Kind == StartGroupKind.Folder;
        var items = ReadAutomaticItems(group);

        if (isFolder && items.Count == 0 && ResolveFolderGroupSnapshot?.Invoke(group.Id) is { } snapshot &&
            snapshot.Status is FolderGroupStatus.Empty or FolderGroupStatus.Missing or FolderGroupStatus.Unavailable)
        {
            ShowFolderPlaceholder(group, placement, membersY, snapshot);
            activePlaceholders.Add(group.Id);
            return;
        }

        foreach (var item in items)
        {
            var source = item.IsSeed ? item.Source : _memberModels.GetValueOrDefault(item.Source.Id);
            if (source is null) continue;
            visibleIds.Add(source.Id);
            var cells = item.Bounds with { Column = 0, Row = 0 };
            var member = WallMemberVisualFactory.Project(source) with { LocalBounds = cells, Partitions = [cells] };
            if (member.Images.IconSeries is { } series && (series.Columns != cells.Width || series.Rows != cells.Height))
                member = member with { Images = member.Images with
                    { IconSeries = series with { Columns = cells.Width, Rows = cells.Height } } };
            var area = _metrics.MemberRect(item.Bounds, placement.Bounds.X, membersY);
            var title = WallMemberVisualFactory.ResolveTitle(source);
            if (!_recentViews.TryGetValue(source.Id, out var prior))
            {
                var transition = ResolveRecentTransition?.Invoke(source.Id);
                var tile = new MemberTile(null, null, _metrics, _document!.Settings.VisualStyle, _renderScale,
                    hideWeatherLocation: false, shell: MemberTileShell.Grid, contentMode: MemberTileContentMode.Wall);
                tile.PartitionCreated += (button, _) =>
                {
                    var prefix = isFolder ? "folder-group-member-" : item.IsRecentlyAdded ? "recently-added-member-" : "recently-used-member-";
                    AutomationProperties.SetAutomationId(button, prefix + source.Id);
                    button.Click += (_, _) =>
                    {
                        if (CanInteractWithRecentItem(source.Id)) MemberInvoked?.Invoke(source.Id);
                    };
                    AttachMemberContextMenu(button, source, recentlyUsed: true,
                        canOpen: () => CanInteractWithRecentItem(source.Id));
                };
                tile.Apply(member, title, ResolveTargetCommand?.Invoke(source.Id), null, area.Width, area.Height, true, null);
                if (transition is not null) tile.UpdateTransition(transition);
                prior = new(member, area, tile, placement.GroupId, isFolder);
                if (item.IsRecentlyAdded || isFolder) tile.SetTooltipText(title);
                VisualCreationCount++;
            }
            else
            {
                prior.Tile.Apply(member, title, ResolveTargetCommand?.Invoke(source.Id), null,
                    area.Width, area.Height, true, null);
                if (item.IsRecentlyAdded || isFolder) prior.Tile.SetTooltipText(title);
            }
            AddAt(prior.Tile.Root, area);
            _recentViews[source.Id] = prior with { Member = member, Area = area, GroupId = placement.GroupId, IsFolderGroup = isFolder };
        }
    }

    private void ShowFolderPlaceholder(StartGroup group, GroupPlacement placement, double membersY, FolderGroupSnapshot snapshot)
    {
        RemoveFolderPlaceholder(group.Id);
        var messageKey = snapshot.Status switch
        {
            FolderGroupStatus.Missing => "AutoGroup.FolderMissing",
            FolderGroupStatus.Unavailable => "AutoGroup.FolderUnavailable",
            _ => "AutoGroup.FolderEmpty",
        };
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(12, 8, 12, 8),
        };
        content.Children.Add(new TextBlock
        {
            Text = ProductStrings.Get(messageKey),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
        });
        if (snapshot.Status == FolderGroupStatus.Missing)
        {
            var rebind = new Button { Content = ProductStrings.Get("AutoGroup.RebindFolder"), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAutomationId(rebind, "folder-rebind-" + group.Id);
            rebind.Click += (_, _) => RebindFolderGroupRequested?.Invoke(group.Id);
            content.Children.Add(rebind);
        }
        else if (snapshot.Status == FolderGroupStatus.Unavailable)
        {
            var retry = new Button { Content = ProductStrings.Get("AutoGroup.RetryFolder"), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAutomationId(retry, "folder-retry-" + group.Id);
            retry.Click += (_, _) => RetryFolderGroupRequested?.Invoke(group.Id);
            content.Children.Add(retry);
        }

        var height = Math.Max(48, placement.Bounds.Y + placement.Bounds.Height - membersY);
        var area = new DipRect(placement.Bounds.X, membersY, placement.Bounds.Width, height);
        var box = new Border
        {
            CornerRadius = WallCorners,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 128, 128, 128)),
            Child = content,
        };
        AutomationProperties.SetAutomationId(box, "folder-placeholder-" + group.Id);
        AddAt(box, area);
        _folderPlaceholders[group.Id] = box;
    }

    private void RemoveFolderPlaceholder(string groupId)
    {
        if (!_folderPlaceholders.Remove(groupId, out var box)) return;
        Children.Remove(box);
    }

    private bool CanInteractWithRecentItem(string id) =>
        _recentViews.TryGetValue(id, out var current) && current.Tile.Root.IsHitTestVisible;

    private void UpdateRecentItemInteraction()
    {
        var dragging = _dragMemberId is not null || _dragGroupId is not null;
        foreach (var (id, item) in _recentViews)
        {
            var matches = _searchNonMatches?.Contains(id) != true;
            var acceptsInput = !dragging && matches;
            if (!acceptsInput && item.Tile.Root.IsHitTestVisible) item.Tile.View?.StopTransientFeedback();
            item.Tile.Root.IsHitTestVisible = acceptsInput;
            var dragOpacity = !dragging ? 1 : item.GroupId == _dragGroupId ? 0 : 0.42;
            item.Tile.Root.Opacity = dragOpacity * (matches ? 1 : UnmatchedSearchOpacity);
        }
        foreach (var (groupId, box) in _folderPlaceholders)
        {
            box.IsHitTestVisible = !dragging;
            box.Opacity = !dragging ? 1 : groupId == _dragGroupId ? 0 : 0.42;
        }
    }

    internal void UpdateRecentFrame(string id, MemberTransition transition)
    {
        if (_recentViews.TryGetValue(id, out var recent)) recent.Tile.UpdateTransition(transition);
    }

    private void RemoveRecentItemView(string id)
    {
        if (!_recentViews.Remove(id, out var item)) return;
        item.Tile.View?.StopTransientFeedback();
        item.Tile.Release();
        Children.Remove(item.Tile.Root);
    }

    private WallMemberVisualFactory.ButtonInteraction? RecentMemberInteractionAt(Point position)
    {
        foreach (var item in _recentViews.Values)
            if (item.Tile.Root.IsHitTestVisible && Contains(item.Area, position))
                return item.Tile.View?.InteractionAt(new(position.X - item.Area.X, position.Y - item.Area.Y));
        return null;
    }

    private void ClearRecentItemViews()
    {
        foreach (var id in _recentViews.Keys.ToArray()) RemoveRecentItemView(id);
        foreach (var id in _folderPlaceholders.Keys.ToArray()) RemoveFolderPlaceholder(id);
    }

    internal void AddVisibleMembers(HashSet<string> ids, double left, double right, double top, double bottom,
        bool includeRecent = true)
    {
        if (Geometry is null) return;
        foreach (var member in Geometry.Groups.SelectMany(group => group.Members))
            if (IsVisible(member.Bounds)) ids.Add(member.MemberId);
        if (includeRecent)
            foreach (var (id, item) in _recentViews)
                if (IsVisible(item.Area)) ids.Add(id);

        bool IsVisible(DipRect area) => area.X < right && area.X + area.Width > left && area.Y < bottom && area.Y + area.Height > top;
    }

    internal bool HasContentBelow(double bottom) => _recentViews.Values.Any(item => item.Area.Y + item.Area.Height > bottom) ||
        Geometry?.Groups.Any(group => group.TitleBounds.Y + group.TitleBounds.Height > bottom ||
            group.Members.Any(member => member.Bounds.Y + member.Bounds.Height > bottom)) == true;
}
