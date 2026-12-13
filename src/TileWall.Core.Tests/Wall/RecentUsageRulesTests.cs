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
        Assert.Equal(new[] { "d", "b", "c", "a", "older" }, recent.Select(item => item.Source.Id));
        Assert.Equal(new GridRect(0, 0, 2, 2), recent[0].Bounds);
        Assert.Equal(new GridRect(2, 0, 2, 2), recent[1].Bounds);
        Assert.Equal(new GridRect(6, 0, 1, 1), recent[4].Bounds);
        var demoted = activity.Single(item => item.Identity == "a");
        Assert.Equal(4, demoted.Records.Count);
        Assert.Equal(now.AddMinutes(-3), demoted.Records[^1]);
        Assert.False(demoted.IsMedium);

        var cutoff = now.AddDays(30);
        Assert.Equal(new[] { "d", "b" },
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
            Lanes =
            [
                new() { Groups = [MemberGroup("a"), MemberGroup("b")] },
                new()
                {
                    Groups = [new StartGroup
                    {
                        Id = "recent", Kind = StartGroupKind.RecentlyUsed, DisplayRows = 2, MediumCount = 1,
                        Members = [],
                    }],
                },
            ],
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

    [Fact]
    public void AutomaticGroupSettingsUpdateRowsAndMediumLimit()
    {
        var wall = WallDocument.Empty(2, 12) with
        {
            Lanes = [new() { Groups = [MemberGroup("source"), MemberGroup("other")] }, new() { Groups = [] }],
        };
        WallLayoutResult Apply(WallDocument document, WallAction action) => WallLayoutEngine.TryApply(document, action, 1200, 900);
        var recent = Assert.IsType<WallProposal>(
            Apply(wall, new AddRecentlyUsedGroupAction(wall.Generation, "recent")).Proposal).Document;
        var configured = Assert.IsType<WallProposal>(Apply(recent,
            new ConfigureAutomaticGroupAction(recent.Generation, "recent", 4, MediumCount: 4)).Proposal).Document;
        var recentGroup = configured.Lanes.SelectMany(lane => lane.Groups).Single(group => group.Id == "recent");
        Assert.Equal(4, recentGroup.AutomaticRows);
        Assert.Equal(4, recentGroup.AutomaticMediumCount);
        Assert.Equal(4, recentGroup.ReservedRows);

        var narrow = Assert.IsType<WallProposal>(Apply(configured,
            new ConfigureAutomaticGroupAction(configured.Generation, "recent", 1, MediumCount: 3)).Proposal).Document;
        recentGroup = narrow.Lanes.SelectMany(lane => lane.Groups).Single(group => group.Id == "recent");
        Assert.Equal(2, recentGroup.AutomaticRows);
        Assert.Equal(2, recentGroup.ReservedRows);

        var wide = Assert.IsType<WallProposal>(Apply(narrow,
            new ConfigureAutomaticGroupAction(narrow.Generation, "recent", 2, MediumCount: 8)).Proposal).Document;
        recentGroup = wide.Lanes.SelectMany(lane => lane.Groups).Single(group => group.Id == "recent");
        Assert.Equal(8, recentGroup.AutomaticMediumCount);
        Assert.Equal(4, recentGroup.AutomaticRows);
        Assert.Equal(4, recentGroup.ReservedRows);

        var added = Assert.IsType<WallProposal>(Apply(wall,
            new AddRecentlyUsedGroupAction(wall.Generation, "added") { Kind = StartGroupKind.RecentlyAdded }).Proposal).Document;
        var addedConfigured = Assert.IsType<WallProposal>(Apply(added,
            new ConfigureAutomaticGroupAction(added.Generation, "added", 3, RetentionDays: 30)).Proposal).Document;
        var addedGroup = addedConfigured.Lanes.SelectMany(lane => lane.Groups).Single(group => group.Id == "added");
        Assert.Equal(3, addedGroup.AutomaticRows);
        Assert.Equal(30, addedGroup.AutomaticRetentionDays);

        var locked = narrow with { Settings = narrow.Settings with { LayoutLocked = true } };
        Assert.Equal("LAYOUT_LOCKED", Apply(locked,
            new ConfigureAutomaticGroupAction(locked.Generation, "recent", 3, MediumCount: 2)).Detail);
    }

    [Fact]
    public void MediumTilesFillBandsAndRemainingCellsHoldSmallTiles()
    {
        var now = new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero);
        var identities = Enumerable.Range(0, 8).ToDictionary(index => $"m{index}", index => $"m{index}");
        var activity = RecentUsageRules.Update([], identities,
            identities.Keys.Select((id, index) => new RecentLaunch(id, id, now.AddMinutes(index - 8))).ToArray(),
            null, now, false, 6);
        var wall = WallDocument.Empty(2, 12) with
        {
            Lanes =
            [
                new() { Groups = identities.Keys.Select(MemberGroup).ToArray() },
                new()
                {
                    Groups = [new StartGroup
                    {
                        Id = "recent", Kind = StartGroupKind.RecentlyUsed, DisplayRows = 2, MediumCount = 6,
                        Members = [],
                    }],
                },
            ],
            RecentUsage = activity,
        };

        var displayed = RecentUsageRules.Project(wall, identities, now);

        Assert.Equal(4, wall.Lanes[1].Groups[0].AutomaticRows);
        Assert.Equal(6, wall.Lanes[1].Groups[0].AutomaticMediumCount);
        Assert.Collection(displayed.Take(6),
            item => Assert.Equal(new GridRect(0, 0, 2, 2), item.Bounds),
            item => Assert.Equal(new GridRect(2, 0, 2, 2), item.Bounds),
            item => Assert.Equal(new GridRect(4, 0, 2, 2), item.Bounds),
            item => Assert.Equal(new GridRect(6, 0, 2, 2), item.Bounds),
            item => Assert.Equal(new GridRect(0, 2, 2, 2), item.Bounds),
            item => Assert.Equal(new GridRect(2, 2, 2, 2), item.Bounds));
        Assert.Equal(new GridRect(4, 2, 1, 1), displayed[6].Bounds);
    }

    [Fact]
    public void ProjectionUsesConfiguredRowsAndMediumCount()
    {
        var now = new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero);
        var identities = new Dictionary<string, string> { ["a"] = "a", ["b"] = "b", ["c"] = "c", ["d"] = "d" };
        var activity = RecentUsageRules.Update([], identities,
            [new("a", "a", now.AddMinutes(-4)), new("b", "b", now.AddMinutes(-3)),
             new("c", "c", now.AddMinutes(-2)), new("d", "d", now.AddMinutes(-1))], null, now, false, 1);
        var group = new StartGroup
        {
            Id = "recent", Kind = StartGroupKind.RecentlyUsed, DisplayRows = 4, MediumCount = 1, Members = [],
        };
        var wall = WallDocument.Empty(2, 12) with
        {
            Lanes = [new() { Groups = [MemberGroup("a"), MemberGroup("b"), MemberGroup("c"), MemberGroup("d")] },
                     new() { Groups = [group] }],
            RecentUsage = activity,
        };

        var displayed = RecentUsageRules.Project(wall, identities, now);
        Assert.Equal(4, displayed.Count);
        Assert.Equal(new GridRect(0, 0, 2, 2), displayed[0].Bounds);
        Assert.Equal(new GridRect(2, 0, 1, 1), displayed[1].Bounds);
        Assert.Equal(new GridRect(4, 0, 1, 1), displayed[3].Bounds);

        var smallOnly = wall with
        {
            Lanes = [wall.Lanes[0], new()
            {
                Groups = [group with { DisplayRows = 1, MediumCount = 0 }],
            }],
        };
        var compact = RecentUsageRules.Project(smallOnly, identities, now);
        Assert.Equal(4, compact.Count);
        Assert.All(compact, item => Assert.Equal(new GridSize(1, 1), item.Bounds.Size));
        Assert.Equal(new GridRect(3, 0, 1, 1), compact[3].Bounds);
    }

    private static StartGroup MemberGroup(string id) => new()
    {
        Id = "group-" + id,
        Members = [new TileMember { Id = id, LocalBounds = new(0, 0, 1, 1) }],
    };
}
