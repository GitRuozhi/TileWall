using Microsoft.UI.Xaml.Automation;
using TileWall.Core.Grid;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Resources;
using Windows.Foundation;

namespace TileWall.Views;

public sealed partial class WallSurface
{
    private sealed record RecentItemView(PuzzleMember Member, DipRect Area, PuzzleCanvasView View);

    private readonly Dictionary<string, RecentItemView> _recentViews = new(StringComparer.Ordinal);
    private string? _recentGroupId;

    internal Func<IReadOnlyList<RecentWallItem>>? ReadRecentItems { get; set; }
    internal Func<string, MemberTransition?>? ResolveRecentTransition { get; set; }
    internal event Action<int>? NewRecentlyUsedGroupRequested;
    internal event Action<string>? RemoveRecentlyUsedGroupRequested;

    internal static string? GroupTitle(StartGroup group) => group.IsRecentlyUsed
        ? ProductStrings.Get("Wall.RecentlyUsedGroup.Title") : group.Title;

    internal static IReadOnlyList<WallLane> AppendRecentlyUsedPreviewGroup(IReadOnlyList<WallLane> source)
    {
        WallLane[] lanes = source.Count == 0 ? [new() { Groups = [] }] : source.ToArray();
        var ids = lanes.SelectMany(lane => lane.Groups).Select(group => group.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var id = "preview-recently-used";
        while (ids.Contains(id)) id += "-";
        var group = new StartGroup
        {
            Id = id, Kind = StartGroupKind.RecentlyUsed, ReservedRows = RecentUsageRules.GroupRows, Members = [],
        };
        var lane = Math.Max(0, Array.FindLastIndex(lanes, candidate => candidate.Groups.Count != 0));
        lanes[lane] = lanes[lane] with { Groups = [.. lanes[lane].Groups, group] };
        return lanes;
    }

    internal bool IsRecentlyUsedGroup(string? groupId) => groupId is not null && groupId == _recentGroupId;

    internal void RefreshRecentlyUsedItems()
    {
        var group = _document?.Lanes.SelectMany(lane => lane.Groups).FirstOrDefault(group => group.IsRecentlyUsed);
        var placement = group is null ? null : Geometry?.Groups.FirstOrDefault(item => item.GroupId == group.Id);
        _recentGroupId = placement?.GroupId;
        if (placement is null || ReadRecentItems?.Invoke() is not { Count: > 0 } items)
        {
            ClearRecentItemViews();
            return;
        }

        var visibleIds = items.Where(item => item.IsSeed || _memberModels.ContainsKey(item.Source.Id))
            .Select(item => item.Source.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _recentViews.Keys.Where(id => !visibleIds.Contains(id)).ToArray()) RemoveRecentItemView(id);

        var membersY = placement.TitleBounds.Y + placement.TitleBounds.Height + _metrics.TitleToMembersGap;
        foreach (var item in items)
        {
            var source = item.IsSeed ? item.Source : _memberModels.GetValueOrDefault(item.Source.Id);
            if (source is null) continue;
            var cells = item.Bounds with { Column = 0, Row = 0 };
            var member = WallMemberVisualFactory.Project(source) with { LocalBounds = cells, Partitions = [cells] };
            if (member.Images.IconSeries is { } series && (series.Columns != cells.Width || series.Rows != cells.Height))
                member = member with { Images = member.Images with
                    { IconSeries = series with { Columns = cells.Width, Rows = cells.Height } } };
            if (!_recentViews.TryGetValue(source.Id, out var prior) ||
                !MemberPresentationRules.CanReuseVisualScene(prior.Member, member))
            {
                RemoveRecentItemView(source.Id);
                var transition = ResolveRecentTransition?.Invoke(source.Id);
                var view = WallMemberVisualFactory.Create(member, transition?.NextFrame, _metrics,
                    _renderScale, _document!.Settings.VisualStyle, (button, _) =>
                    {
                        AutomationProperties.SetAutomationId(button, $"recently-used-member-{source.Id}");
                        button.Click += (_, _) =>
                        {
                            if (CanInteractWithRecentItem(source.Id))
                                MemberInvoked?.Invoke(source.Id);
                        };
                        AttachMemberContextMenu(button, source, recentlyUsed: true,
                            canOpen: () => CanInteractWithRecentItem(source.Id));
                    });
                prior = new(member, default, view);
                if (transition is not null) view.UpdateTransition(transition);
                VisualCreationCount++;
            }
            var area = _metrics.MemberRect(item.Bounds, placement.Bounds.X, membersY);
            prior.View.SetTargetCommand(ResolveTargetCommand?.Invoke(source.Id));
            AddAt(prior.View, area);
            _recentViews[source.Id] = prior with { Member = member, Area = area };
        }
        UpdateRecentItemInteraction();
    }

    private bool CanInteractWithRecentItem(string id) =>
        _recentViews.TryGetValue(id, out var current) && current.View.IsHitTestVisible;

    private void UpdateRecentItemInteraction()
    {
        var dragging = _dragMemberId is not null || _dragGroupId is not null;
        var groupDragging = IsRecentlyUsedGroup(_dragGroupId);
        foreach (var (id, item) in _recentViews)
        {
            var matches = _searchNonMatches?.Contains(id) != true;
            var acceptsInput = !dragging && matches;
            if (!acceptsInput && item.View.IsHitTestVisible) item.View.StopTransientFeedback();
            item.View.IsHitTestVisible = acceptsInput;
            var dragOpacity = !dragging ? 1 : groupDragging ? 0 : 0.42;
            item.View.Opacity = dragOpacity * (matches ? 1 : UnmatchedSearchOpacity);
        }
    }

    internal void UpdateRecentFrame(string id, MemberTransition transition)
    {
        if (_recentViews.TryGetValue(id, out var recent)) recent.View.UpdateTransition(transition);
    }

    private void RemoveRecentItemView(string id)
    {
        if (!_recentViews.Remove(id, out var item)) return;
        item.View.StopTransientFeedback();
        Children.Remove(item.View);
    }

    private WallMemberVisualFactory.ButtonInteraction? RecentMemberInteractionAt(Point position)
    {
        foreach (var item in _recentViews.Values)
            if (item.View.IsHitTestVisible && Contains(item.Area, position))
                return item.View.InteractionAt(new(position.X - item.Area.X, position.Y - item.Area.Y));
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
