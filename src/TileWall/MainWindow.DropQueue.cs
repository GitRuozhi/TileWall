using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private readonly LinkedList<(WallDropPlan Plan, SecondaryWallWindow? Origin)> _drops = new();

    private WallDocument DropBasis => _drops.Last?.Value.Plan.Proposal.Document ?? Document;
    private static string StaleDropMessage() => string.Format(ProductStrings.Get("Wall.DropFailed"),
        ProductStrings.WallRejectionReason(WallRejection.StaleGeneration));

    private bool CanContinueDrops => _drops.Last is { Value.Origin: null } && _userMutationReservations == 1 &&
        !_persistenceAdmissionClosed && !_openingWall && !_windowClosing && !ShutdownStarted;

    private bool KeepDropPresentation(WallDocument committed) =>
        _drops.First is { Value: var first } && first.Origin is null && first.Plan.Proposal.Document.Generation == committed.Generation &&
        (_drops.Count > 1 || _gestureDocument?.Generation == committed.Generation);

    private void EnqueueDrop(WallDropPlan drop, SecondaryWallWindow? origin = null)
    {
        _drops.AddLast((drop, origin));
        TraceInput($"DropQueue release base={drop.Basis.Generation} next={drop.Proposal.Document.Generation} pending={_drops.Count}");
        if (_drops.Count == 1) _ = QueueUserMutationAsync(SaveDropsAsync);
    }

    private async Task SaveDropsAsync()
    {
        try
        {
            while (_drops.First is { Value: var pending })
            {
                var (drop, origin) = pending;
                var before = Document;
                var proposal = drop.Revalidate(before, WorkWidthDip, WorkHeightDip, _metrics);
                if (proposal is null)
                {
                    RejectDrops(StaleDropMessage());
                    return;
                }
                var error = await CommitProposalAsync(proposal, allowInteraction: true, layoutDrop: true);
                if (error is not null || _viewBlocked || !drop.Matches(Document))
                {
                    RejectDrops(error);
                    return;
                }

                _drops.RemoveFirst();
                TraceInput($"DropQueue saved generation={Document.Generation} pending={_drops.Count}");
                if (_drops.Count == 0 && !WallPointerGestureActive && origin is null)
                {
                    ShowCommittedDropFeedback(drop.Displayed, before,
                        (drop.Action as MoveMemberAction)?.MemberId, (drop.Action as MoveGroupAction)?.GroupId);
                    RestoreDropHover();
                }
            }
        }
        catch (Exception ex)
        {
            RejectDrops(string.Format(ProductStrings.Get("Common.SaveFailed"), ex.Message));
        }
        finally { QueueSecondaryPresentation(); }
    }

    private void RejectDrops(string? error)
    {
        var rejected = _drops.Count;
        var origin = _drops.First?.Value.Origin;
        _drops.Clear();
        if (_windowClosing || ShutdownStarted) return;
        TerminateGesture(restoreScroll: true, restoreView: false);
        _performance.End("rejected-basis", Surface.VisualCreationCount, Surface.GridCreationCount);
        if (_viewBlocked) return;
        try
        {
            StopViewportTransition();
            if (!Settings.FullScreen && Surface.Geometry?.WallHeight != _metrics.WallHeight(Document.Rows))
                Surface.BeginAutomaticHeightPresentation();
            Surface.Render(Document);
            Surface.RefreshClocks(_clock.UtcNow);
            ApplyViewport(animateMode: false, animateHeight: true);
            RestoreDropHover();
            ReportWallStatus(error ?? StaleDropMessage(), origin);
            TraceInput($"DropQueue restored generation={Document.Generation} rejected={rejected}");
        }
        catch (Exception ex)
        {
            BlockView(string.Format(ProductStrings.Get("Wall.GestureViewFailed"), ex.Message), retry: true);
        }
    }
}
