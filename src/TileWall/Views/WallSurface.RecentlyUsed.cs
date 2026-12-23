using Microsoft.UI.Xaml.Automation;
using TileWall.Core.Grid;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Resources;
using TileWall.Views.Feedback;
using Windows.Foundation;

namespace TileWall.Views;

public sealed partial class WallSurface
{
    private sealed record RecentItemView(PuzzleMember Member, DipRect Area, MemberTile Tile, string GroupId);

    private readonly Dictionary<string, RecentItemView> _recentViews = new(StringComparer.Ordinal);
    private string? _recentGroupId;
    private string? _recentlyAddedGroupId;

    internal Func<IReadOnlyList<RecentWallItem>>? ReadRecentItems { get; set; }
    internal Func<IReadOnlyList<RecentWallItem>>? ReadRecentlyAddedItems { get; set; }
    internal Func<string, MemberTransition?>? ResolveRecentTransition { get; set; }
    internal event Action<int>? NewRecentlyUsedGroupRequested;
    internal event Action<int>? NewRecentlyAddedGroupRequested;
    internal event Action<string>? RemoveRecentlyUsedGroupRequested;

    internal static string? GroupTitle(StartGroup group) => group.Kind switch
    {
        StartGroupKind.RecentlyUsed => ProductStrings.Get("Wall.RecentlyUsedGroup.Title"),
        StartGroupKind.RecentlyAdded => ProductStrings.Get("Wall.RecentlyAddedGroup.Title"),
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

    internal bool IsAutomaticGroup(string? groupId) => groupId is not null &&
        (groupId == _recentGroupId || groupId == _recentlyAddedGroupId);

    internal IReadOnlyList<RecentWallItem> ReadAutomaticItems(StartGroupKind kind) =>
        (kind == StartGroupKind.RecentlyUsed ? ReadRecentItems : ReadRecentlyAddedItems)?.Invoke() ?? [];

    internal void RefreshRecentlyUsedItems()
    {
        var automaticGroups = _document?.Lanes.SelectMany(lane => lane.Groups).Where(group => group.IsAutomatic).ToArray() ?? [];
        _recentGroupId = automaticGroups.FirstOrDefault(group => group.IsRecentlyUsed)?.Id;
        _recentlyAddedGroupId = automaticGroups.FirstOrDefault(group => group.Kind == StartGroupKind.RecentlyAdded)?.Id;
        if (Geometry is null || automaticGroups.Length == 0)
        {
            ClearRecentItemViews();
            return;
        }

        var visibleIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in automaticGroups)
            if (Geometry.Groups.FirstOrDefault(item => item.GroupId == group.Id) is { } placement)
                RefreshAutomaticItemViews(group.Kind, placement, visibleIds);
        foreach (var id in _recentViews.Keys.Where(id => !visibleIds.Contains(id)).ToArray()) RemoveRecentItemView(id);
        UpdateRecentItemInteraction();
    }

    private void RefreshAutomaticItemViews(StartGroupKind kind, GroupPlacement placement, HashSet<string> visibleIds)
    {
        var membersY = placement.TitleBounds.Y + placement.TitleBounds.Height + _metrics.TitleToMembersGap;
        foreach (var item in ReadAutomaticItems(kind))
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
            if (!_recentViews.TryGetValue(source.Id, out var prior) ||
                !MemberPresentationRules.CanReuseVisualScene(prior.Member, member))
            {
                RemoveRecentItemView(source.Id);
                var transition = ResolveRecentTransition?.Invoke(source.Id);
                var tile = new MemberTile(null, null, _metrics, _document!.Settings.VisualStyle, _renderScale,
                    hideWeatherLocation: false, shell: MemberTileShell.Grid, contentMode: MemberTileContentMode.Wall);
                tile.PartitionCreated += (button, _) =>
                {
                    AutomationProperties.SetAutomationId(button,
                        (item.IsRecentlyAdded ? "recently-added-member-" : "recently-used-member-") + source.Id);
                    button.Click += (_, _) =>
                    {
                        if (CanInteractWithRecentItem(source.Id)) MemberInvoked?.Invoke(source.Id);
                    };
                    AttachMemberContextMenu(button, source, recentlyUsed: true,
                        canOpen: () => CanInteractWithRecentItem(source.Id));
                };
                tile.Apply(member, title, ResolveTargetCommand?.Invoke(source.Id), null, area.Width, area.Height, true, null);
                if (transition?.NextFrame is { } next) tile.SetFrame(next);
                if (item.IsRecentlyAdded) tile.SetTooltipText(title);
                prior = new(member, area, tile, placement.GroupId);
                if (transition is not null) tile.UpdateTransition(transition);
                VisualCreationCount++;
            }
            else
            {
                prior.Tile.Apply(member, title, ResolveTargetCommand?.Invoke(source.Id), null,
                    area.Width, area.Height, true, null);
                if (item.IsRecentlyAdded) prior.Tile.SetTooltipText(title);
            }
            AddAt(prior.Tile.Root, area);
            _recentViews[source.Id] = prior with { Member = member, Area = area, GroupId = placement.GroupId };
        }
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
