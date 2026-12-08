namespace TileWall.Core.Wall;

public static partial class WallLayoutEngine
{
    private readonly record struct DropGroupPosition(StartGroup Group, double Top, double Bottom);

    private static WallRejection CheckMemberDropSpace(List<List<StartGroup>> lanes, MoveMemberAction action,
        WallMember member, StartGroup source, int? sourceRows, int currentRows, WallMetrics metrics)
    {
        if (!IsLocalRect(action.TargetBounds) || action.TargetBounds.Size != member.LocalBounds.Size)
            return WallRejection.InvalidAction;

        var targetLane = action.LaneIndex;
        var targetIndex = action.GroupInsertIndex;
        if (action.TargetGroupId is { } targetId)
        {
            if (FindGroup(lanes, targetId) is not { } target) return WallRejection.ObjectNotFound;
            targetLane = target.Lane;
            var group = lanes[target.Lane][target.Group];
            if (group.IsRecentlyUsed) return WallRejection.InvalidAction;
            if (group.Members.Any(other => !ReferenceEquals(other, member) &&
                other.LocalBounds.Intersects(action.TargetBounds))) return WallRejection.NoSpace;

            var positions = DropGroupPositions(lanes, targetLane, source, sourceRows, metrics);
            targetIndex = positions.FindIndex(position => ReferenceEquals(position.Group, group));
            var position = positions[targetIndex];
            var limit = DropGap(positions, targetIndex + 1, currentRows, metrics).Bottom;
            return CheckMemberDropHeight(action, targetLane, position.Top, limit, metrics);
        }

        if (targetLane < 0 || targetLane >= MaxColumns) return WallRejection.InvalidAction;
        var targetPositions = DropGroupPositions(lanes, targetLane, source, sourceRows, metrics);
        if (targetIndex < 0 || targetIndex > targetPositions.Count) return WallRejection.InvalidAction;
        var (top, bottom) = DropGap(targetPositions, targetIndex, currentRows, metrics);
        return CheckMemberDropHeight(action, targetLane, top, bottom, metrics);
    }

    private static WallRejection CheckMemberDropHeight(MoveMemberAction action, int lane, double groupTop,
        double limit, WallMetrics metrics)
    {
        var membersTop = groupTop + metrics.TitleHeight + metrics.TitleToMembersGap;
        if (action.SnappedSlot is { } slot)
        {
            var memberTop = membersTop + metrics.MemberY(action.TargetBounds.Row);
            var row = WallMemberDropResolver.GridRow(memberTop, metrics);
            if (slot.LaneIndex != lane || slot.Bounds.Row != row ||
                slot.Bounds.Column != action.TargetBounds.Column || slot.Bounds.Size != action.TargetBounds.Size)
                return WallRejection.NoSpace;
        }
        return FitsDropHeight(membersTop, metrics.HeightOf(action.TargetBounds.Bottom), limit)
            ? WallRejection.None : WallRejection.NoSpace;
    }

    private static List<DropGroupPosition> DropGroupPositions(List<List<StartGroup>> lanes, int laneIndex,
        StartGroup source, int? sourceRows, WallMetrics metrics)
    {
        var positions = new List<DropGroupPosition>();
        if (laneIndex >= lanes.Count) return positions;
        var top = metrics.TopMargin;
        foreach (var group in lanes[laneIndex])
        {
            var originalRows = EffectiveGroupRows(group);
            var rows = ReferenceEquals(group, source) ? sourceRows : originalRows;
            if (rows is { } occupiedRows)
                positions.Add(new(group, top, top + GroupHeight(occupiedRows, metrics)));
            // Removing the dragged footprint makes space but leaves every other band at its original position.
            top += GroupHeight(originalRows, metrics) + metrics.GroupGap;
        }
        return positions;
    }

    private static (double Top, double Bottom) DropGap(IReadOnlyList<DropGroupPosition> positions,
        int insertIndex, int rows, WallMetrics metrics) =>
        (insertIndex == 0 ? metrics.TopMargin : positions[insertIndex - 1].Bottom + metrics.GroupGap,
            insertIndex == positions.Count ? metrics.WallHeight(rows) - metrics.Margin :
                positions[insertIndex].Top - metrics.GroupGap);

    private static bool FitsDropHeight(double top, double height, double bottom) => top + height <= bottom + 1e-8;
}
