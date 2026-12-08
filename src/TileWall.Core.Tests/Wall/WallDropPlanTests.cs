using TileWall.Core.Grid;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Wall;

public sealed class WallDropPlanTests
{
    private static readonly WallMetrics Metrics = new();

    [Fact]
    public void StationaryPlacementDoesNotSave()
    {
        var basis = InitialWall();
        Assert.False(Drop(basis, 0).HasChange);
        Assert.True(Drop(basis, 1).HasChange);
    }

    [Fact]
    public void SecondDropCanBePlannedBeforeFirstIsAcceptedAndReusesAcceptedMemberData()
    {
        var basis = InitialWall();
        var first = Drop(basis, 1);
        var second = Drop(first.Proposal.Document, 2);
        Assert.Null(second.Revalidate(basis, 1000, 1000, Metrics));

        var group = first.Proposal.Document.Lanes[0].Groups[0];
        var member = group.Members[0];
        var latest = member with { TargetDisplayName = "accepted metadata" };
        var accepted = WallJson.Freeze(first.Proposal.Document with
        {
            Lanes = [new WallLane { Groups = [group with { Members = [latest] }] }]
        });
        var prepared = second.Revalidate(accepted, 1000, 1000, Metrics);
        Assert.NotNull(prepared);
        Assert.True(second.Matches(prepared.Document));
        Assert.Equal("accepted metadata", prepared.Document.EnumerateAllMembers().Single().TargetDisplayName);
        Assert.Null(second.Revalidate(accepted with { Settings = accepted.Settings with { LayoutLocked = true } }, 1000, 1000, Metrics));
    }

    [Fact]
    public void FreeSpaceMemberDropRejectsAnOccupiedCellAndSettlesASourceRemovalAfterAFreeDrop()
    {
        var basis = WallDocument.Empty(1, 6) with
        {
            Lanes = [new WallLane { Groups = [Group("source", "moving"), Group("target", "stays")] }]
        };
        var session = new WallMemberDropSession(basis, "moving", "new", Metrics, requireFreeSpace: true);
        var occupied = session.Resolve(new WallMemberDropSlot(0, new GridRect(0, 3, 1, 1)));
        Assert.Equal(WallRejection.NoSpace, WallDropPlan.Calculate(basis, occupied, false, 1000, 1000, Metrics).Rejection);
        Assert.True(WallDropPlan.Calculate(basis, occupied with { RequireFreeSpace = false }, false, 1000, 1000, Metrics).Success);

        var free = session.Resolve(new WallMemberDropSlot(0, new GridRect(1, 3, 1, 1)));
        var result = WallDropPlan.Calculate(basis, free, false, 1000, 1000, Metrics);
        Assert.True(result.Success);
        var pending = new WallDropPlan(basis, result, free, false);
        var validated = Assert.IsType<WallProposal>(pending.Revalidate(basis, 1000, 1000, Metrics));
        var target = Assert.Single(validated.Document.Lanes[0].Groups);
        Assert.Equal("target", target.Id);
        Assert.Collection(target.Members, member => Assert.Equal(new GridRect(0, 0, 1, 1), member.LocalBounds),
            member => Assert.Equal(new GridRect(1, 0, 1, 1), member.LocalBounds));
        Assert.Equal(Metrics.TopMargin, Assert.Single(validated.Geometry.Groups).Bounds.Y);
    }

    [Fact]
    public void FreeSpaceMemberDropCannotAppendIntoTheFollowingGroup()
    {
        var basis = WallDocument.Empty(2, 6) with
        {
            Lanes = [new WallLane { Groups = [Group("target", "stays"), Group("following", "one")] },
                new WallLane { Groups = [Group("source", "moving")] }]
        };
        var session = new WallMemberDropSession(basis, "moving", "new", Metrics, requireFreeSpace: true);
        var action = session.Resolve(new WallMemberDropSlot(0, new GridRect(1, 2, 1, 1)));
        Assert.Equal("target", action.TargetGroupId);
        Assert.Equal(WallRejection.NoSpace, WallDropPlan.Calculate(basis, action, false, 1000, 1000, Metrics).Rejection);
        Assert.True(WallDropPlan.Calculate(basis, action with { RequireFreeSpace = false }, false, 1000, 1000, Metrics).Success);
    }

    [Fact]
    public void FreeSpaceGroupDropNeedsItsFullFootprintAtTheRecognizedInsertion()
    {
        var source = Group("source", "moving") with { ReservedRows = 2 };
        var basis = WallDocument.Empty(2, 4) with
        {
            Lanes = [new WallLane { Groups = [Group("target", "stays")] },
                new WallLane { Groups = [source] }]
        };
        var atTail = new MoveGroupAction(basis.Generation, "source", 0, 1) { RequireFreeSpace = true };
        Assert.Equal(WallRejection.NoSpace, WallDropPlan.Calculate(basis, atTail, false, 1000, 1000, Metrics).Rejection);
        Assert.True(WallDropPlan.Calculate(basis, atTail with { RequireFreeSpace = false }, false, 1000, 1000, Metrics).Success);

        var roomy = basis with { Rows = 5 };
        Assert.Equal(WallRejection.NoSpace, WallDropPlan.Calculate(roomy, atTail with { GroupInsertIndex = 0 },
            false, 1000, 1000, Metrics).Rejection);
        var available = WallDropPlan.Calculate(roomy, atTail, false, 1000, 1000, Metrics);
        Assert.Equal(["target", "source"], available.Proposal!.Document.Lanes[0].Groups.Select(group => group.Id));
        Assert.True(WallDropPlan.Calculate(roomy, new MoveGroupAction(roomy.Generation, "source", 1, 0) { RequireFreeSpace = true },
            false, 1000, 1000, Metrics).Success);
    }

    private static WallDropPlan Drop(WallDocument basis, int column)
    {
        var action = new MoveMemberAction(basis.Generation, "tile", new GridRect(column, 0, 1, 1), "group", 0, 0, null);
        var displayed = WallDropPlan.Calculate(basis, action, false, 1000, 1000, Metrics);
        Assert.NotNull(displayed.Proposal);
        return new(basis, displayed, action, false);
    }

    private static WallDocument InitialWall() => WallDocument.Empty(1, 6) with
    {
        Lanes = [new WallLane { Groups = [new StartGroup
        {
            Id = "group", Members = [new TileMember { Id = "tile", LocalBounds = new(0, 0, 1, 1) }]
        }] }]
    };

    private static StartGroup Group(string id, string memberId) => new()
    {
        Id = id,
        Members = [new TileMember { Id = memberId, LocalBounds = new(0, 0, 1, 1) }],
    };
}
