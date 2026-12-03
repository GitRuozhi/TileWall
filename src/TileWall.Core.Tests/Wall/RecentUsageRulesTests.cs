using TileWall.Core.Grid;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Wall;

public sealed class RecentUsageRulesTests
{
    [Fact]
    public void RecentUsagePromotesSortsAndCountsDemotionBeforeExpiration()
    {
        var now = new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero);
        var identities = new[] { "a", "b", "c", "d", "older" }.ToDictionary(id => id, id => id);
        var wall = WallDocument.Empty(1, 12) with
        {
            Lanes = [new() { Groups = identities.Keys.Select(MemberGroup).ToArray() }],
        };
        var launched = new[] { new RecentLaunch("older", "older", now.AddMinutes(-1)) };
        IReadOnlyList<RecentUsageEntry> activity = RecentUsageRules.Update([], identities, launched, null, now, false);
        foreach (var id in new[] { "a", "b", "c", "d" })
        {
            for (var index = 0; index < 3; index++)
            {
                now = now.AddMinutes(1);
                activity = RecentUsageRules.Update(activity, identities, [new(id, id, now)], null, now, false);
                if (index == 0) Assert.False(activity.Single(entry => entry.Identity == id).IsMedium);
            }
        }
        var recent = RecentUsageRules.Project(wall with { RecentUsage = activity }, identities, now);
        Assert.Equal(new[] { "d", "c", "b", "a", "older" }, recent.Select(item => item.Source.Id));
        Assert.Equal(new GridRect(0, 0, 2, 2), recent[0].Bounds);
        Assert.Equal(new GridRect(6, 0, 1, 1), recent[3].Bounds);
        var demoted = activity.Single(item => item.Identity == "a");
        Assert.Equal(4, demoted.Records.Count);
        Assert.Equal(now, demoted.Records[^1]);
        Assert.False(demoted.IsMedium);

        var cutoff = now.AddDays(30);
        Assert.Equal(new[] { "d", "a" },
            RecentUsageRules.Project(wall with { RecentUsage = activity }, identities, cutoff).Select(item => item.Source.Id));
        Assert.Empty(RecentUsageRules.Project(wall with { RecentUsage = activity }, identities, cutoff.AddTicks(1)));
        Assert.Empty(RecentUsageRules.Update(activity, identities, [], null, cutoff.AddTicks(1), true));
    }

    [Fact]
    public void MostRecentSmallItemDisplaysAsMediumWhenNothingHasPromoted()
    {
        var now = new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero);
        var identities = new Dictionary<string, string> { ["a"] = "a", ["b"] = "b" };
        var activity = RecentUsageRules.Update([], identities, [new("a", "a", now.AddMinutes(-1)), new("b", "b", now)],
            null, now, false);
        var wall = WallDocument.Empty(1, 12) with
        {
            Lanes = [new() { Groups = [MemberGroup("a"), MemberGroup("b")] }],
            RecentUsage = activity,
        };

        var displayed = RecentUsageRules.Project(wall, identities, now);

        Assert.Collection(displayed,
            item => { Assert.Equal("b", item.Source.Id); Assert.Equal(new GridRect(0, 0, 2, 2), item.Bounds); },
            item => { Assert.Equal("a", item.Source.Id); Assert.Equal(new GridRect(2, 0, 1, 1), item.Bounds); });
        Assert.All(activity, entry => Assert.False(entry.IsMedium));
    }

    [Fact]
    public void TenRecordsInSevenDaysCanPromoteWithoutThreeInOneDay()
    {
        var now = new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero);
        var identities = new Dictionary<string, string> { ["a"] = "target" };
        var events = Enumerable.Range(0, 10).Select(index => new RecentLaunch("a", "target", now.AddHours(18 * (index - 9)))).ToArray();
        Assert.False(Assert.Single(RecentUsageRules.Update([], identities, events[..9], null, now, false)).IsMedium);
        Assert.True(Assert.Single(RecentUsageRules.Update([], identities, events, null, now, false)).IsMedium);
    }

    [Fact]
    public void RecentGroupMaintainsFootprintDuringLayoutAndRejectsChangesToItsContents()
    {
        var wall = WallDocument.Empty(2, 12) with { Lanes = [new() { Groups = [MemberGroup("source")] }, new() { Groups = [] }] };
        WallLayoutResult Apply(WallDocument document, WallAction action) => WallLayoutEngine.TryApply(document, action, 1200, 900);
        var add = Apply(wall, new AddRecentlyUsedGroupAction(wall.Generation, "recent"));
        var current = Assert.IsType<WallProposal>(add.Proposal).Document;
        var currentGroup = current.Lanes[0].Groups[0];
        Assert.True(currentGroup.IsRecentlyUsed);
        Assert.Empty(currentGroup.Members);
        Assert.Equal(2, WallLayoutEngine.EffectiveGroupRows(WallLayoutEngine.CompactGroupFully(currentGroup)));
        Assert.Equal(WallRejection.DuplicateId, Apply(current, new AddRecentlyUsedGroupAction(current.Generation, "other")).Rejection);
        Assert.Equal(WallRejection.InvalidAction, Apply(current, new AddMemberAction(current.Generation,
            MemberGroup("new").Members[0], "recent")).Rejection);
        Assert.Equal(WallRejection.InvalidAction, Apply(current, new MoveMemberAction(current.Generation,
            "source", new(0, 0, 1, 1), "recent")).Rejection);
        Assert.Equal(WallRejection.InvalidAction, Apply(current, new RenameGroupAction(current.Generation, "recent", "Changed")).Rejection);

        var locked = current with { Settings = current.Settings with { LayoutLocked = true } };
        Assert.Equal("LAYOUT_LOCKED", Apply(locked, new MoveGroupAction(locked.Generation, "recent", 1, 0)).Detail);
        var moved = Assert.IsType<WallProposal>(Apply(current, new MoveGroupAction(current.Generation, "recent", 1, 0)).Proposal).Document;
        Assert.Equal(2, Assert.Single(moved.Lanes[1].Groups).ReservedRows);
        var removed = Assert.IsType<WallProposal>(Apply(moved, new RemoveRecentlyUsedGroupAction(moved.Generation, "recent")).Proposal).Document;
        Assert.Empty(removed.Lanes[1].Groups);
    }

    private static StartGroup MemberGroup(string id) => new()
    {
        Id = "group-" + id,
        Members = [new TileMember { Id = id, LocalBounds = new(0, 0, 1, 1) }],
    };
}
