using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private async Task EditAutomaticGroupAsync(string id, SecondaryWallWindow? origin)
    {
        if (_modal || _viewBlocked || !_hasDocument || PersistenceInteractionBlocked) return;
        try
        {
            if (!await BeginModalAsync(origin)) return;
            if (FindAutomaticGroup(id) is not { } group) return;
            var dialog = new AutoGroupEditorDialog(DialogOwner, group,
                draft => SaveAutomaticGroupAsync(id, draft),
                draft => SaveAutomaticGroupSync(id, draft));
            ActiveDialog = dialog;
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            ReportWallStatus(string.Format(ProductStrings.Get("Wall.EditFailed"), ex.Message), origin);
        }
        finally { EndModal(); }
    }

    private StartGroup? FindAutomaticGroup(string id) =>
        Document.Lanes.SelectMany(lane => lane.Groups)
            .FirstOrDefault(group => group.Id == id && group.IsAutomatic);

    private async Task<string?> SaveAutomaticGroupAsync(string id, AutoGroupDraft draft)
    {
        if (FindAutomaticGroup(id) is not { } group)
            return ProductStrings.Get("Wall.EditFailed");
        var action = new ConfigureAutomaticGroupAction(Document.Generation, id, draft.Rows,
            group.Kind == StartGroupKind.RecentlyAdded ? draft.Days : null,
            group.Kind == StartGroupKind.RecentlyUsed ? draft.MediumCount : null);
        var result = _session.Propose(action, WorkWidthDip, WorkHeightDip, _metrics);
        if (result.Proposal is null) return DescribeAutomaticGroupFailure(result);
        if (WouldOverflowViewport(result.Proposal, out var fit))
            return ViewportFailure(fit);
        var error = await CommitProposalAsync(result.Proposal, prepareFormalMedia: false);
        if (error is null) AfterAutomaticGroupSave(group, draft);
        return error;
    }

    private bool WouldOverflowViewport(WallProposal proposal, out WallLayoutResult fit)
    {
        var current = WallViewportPolicy.Validate(Document, ViewportBudget(Settings), _metrics);
        fit = WallViewportPolicy.Validate(proposal,
            ViewportBudget(proposal.Document.Settings), _metrics);
        return current.Proposal is not null && fit.Proposal is null;
    }

    private string? SaveAutomaticGroupSync(string id, AutoGroupDraft draft)
    {
        if (FindAutomaticGroup(id) is not { } group)
            return ProductStrings.Get("Wall.EditFailed");
        var action = new ConfigureAutomaticGroupAction(Document.Generation, id, draft.Rows,
            group.Kind == StartGroupKind.RecentlyAdded ? draft.Days : null,
            group.Kind == StartGroupKind.RecentlyUsed ? draft.MediumCount : null);
        var result = _session.Propose(action, WorkWidthDip, WorkHeightDip, _metrics);
        if (result.Proposal is null) return DescribeAutomaticGroupFailure(result);
        if (WouldOverflowViewport(result.Proposal, out var fit)) return ViewportFailure(fit);
        var error = CommitProposal(result.Proposal);
        if (error is null) AfterAutomaticGroupSave(group, draft);
        return error;
    }

    private string DescribeAutomaticGroupFailure(WallLayoutResult result)
    {
        if (result.Detail == "LAYOUT_LOCKED") return ProductStrings.Get("Wall.LayoutLocked");
        if (result.Detail is "CONTENT_TOO_LARGE" or "GROUP_TOO_TALL" ||
            result.Detail?.StartsWith("GROUP_TOO_TALL:", StringComparison.Ordinal) == true)
            return ViewportFailure(result);
        return string.Format(ProductStrings.Get("Wall.LocationUnavailable"),
            ProductStrings.WallRejectionReason(result.Rejection), string.Empty).TrimEnd();
    }

    private void AfterAutomaticGroupSave(StartGroup group, AutoGroupDraft draft)
    {
        if (group.Kind == StartGroupKind.RecentlyAdded)
        {
            _recentAppsCatalog?.SetDisplayDays(draft.Days);
            if (_recentAppsCatalog is not null) UpdateRecentlyAddedEntries(_recentAppsCatalog.VisibleEntries);
        }
        // Resize the viewport before the first frame with the new group height.
        // Rendering first would briefly expose content below the old clip and can
        // enable the main wall's vertical overflow rail for one frame.
        ApplyViewport(Document, WallLayoutEngine.Measure(Document, _metrics),
            animateMode: false, animateHeight: true);
        Surface.Render(Document);
        // Recompute the physical overflow flag after the content and window have
        // settled; a preview call deliberately leaves it untouched.
        ApplyViewport(animateMode: false);
    }
}
