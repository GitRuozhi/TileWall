using System.Diagnostics;
using TileWall.ApplicationModel;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private FolderGroupCoordinator? _folderGroups;
    private bool _adaptiveFolderRowsScheduled;
    private bool _adaptiveFolderRowsRunning;

    private void InitializeFolderGroups()
    {
        _folderGroups = new FolderGroupCoordinator(DispatcherQueue);
        _folderGroups.Changed += () =>
        {
            _searchIndex = null;
            RefreshAcceptedRecentUsage();
            ScheduleAdaptiveFolderRows();
        };
    }

    private void ScheduleAdaptiveFolderRows()
    {
        if (_adaptiveFolderRowsScheduled || _windowClosing || ShutdownStarted) return;
        _adaptiveFolderRowsScheduled = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _adaptiveFolderRowsScheduled = false;
            _ = ReconcileAdaptiveFolderRowsAsync();
        });
    }

    private async Task ReconcileAdaptiveFolderRowsAsync()
    {
        if (_adaptiveFolderRowsRunning || _windowClosing || ShutdownStarted ||
            !_hasDocument || _modal || _viewBlocked ||
            Settings.LayoutLocked || _folderGroups is null)
            return;

        _adaptiveFolderRowsRunning = true;
        try
        {
            while (!_windowClosing && !ShutdownStarted && _hasDocument &&
                !_modal && !_viewBlocked && !Settings.LayoutLocked)
            {
                var pending = FindAdaptiveFolderRowAdjustment();
                if (pending is not var (groupId, config, fitRows)) break;

                var committed = false;
                await QueueUserMutationAsync(async () =>
                {
                    if (_windowClosing || ShutdownStarted || !_hasDocument || _modal || Settings.LayoutLocked) return;
                    if (FindAutomaticGroup(groupId) is not { Kind: StartGroupKind.Folder, Folder: { AutoRows: true } currentFolder } currentGroup)
                        return;
                    if (currentFolder != config) return;
                    var desired = _folderGroups?.GetSnapshot(groupId)?.RequiredRows;
                    if (desired is null) return;
                    var resolvedFit = ResolveFittingFolderRows(currentGroup, currentFolder, desired.Value);
                    if (resolvedFit is not { } targetRows || targetRows == currentGroup.AutomaticRows) return;
                    var action = new ConfigureFolderGroupAction(Document.Generation, groupId, targetRows, currentFolder);
                    var result = _session.Propose(action, WorkWidthDip, WorkHeightDip, _metrics);
                    if (result.Proposal is null || WouldOverflowViewport(result.Proposal, out _)) return;
                    var error = await CommitProposalAsync(result.Proposal, prepareFormalMedia: false);
                    if (error is null)
                    {
                        committed = true;
                        AfterAutomaticGroupSave(currentGroup, new AutoGroupDraft(targetRows, 0, 0, currentFolder));
                    }
                });
                if (!committed) break;
            }
        }
        finally
        {
            _adaptiveFolderRowsRunning = false;
        }
    }

    private (string GroupId, FolderGroupConfig Config, int FitRows)? FindAdaptiveFolderRowAdjustment()
    {
        if (_folderGroups is null || Settings.LayoutLocked) return null;
        foreach (var group in Document.Lanes.SelectMany(lane => lane.Groups))
        {
            if (group.Kind != StartGroupKind.Folder || group.Folder is not { AutoRows: true } config) continue;
            if (_folderGroups.GetSnapshot(group.Id)?.RequiredRows is not { } desired) continue;
            if (desired == group.AutomaticRows) continue;
            var fit = ResolveFittingFolderRows(group, config, desired);
            if (fit is { } target && target != group.AutomaticRows)
                return (group.Id, config, target);
        }
        return null;
    }

    private int? ResolveFittingFolderRows(StartGroup group, FolderGroupConfig config, int desiredRows)
    {
        var clamped = Math.Clamp(desiredRows, 1, AutoGroupRules.MaxRows);
        for (var candidate = clamped; candidate >= 1; candidate--)
        {
            if (candidate == group.AutomaticRows) return candidate;
            var action = new ConfigureFolderGroupAction(Document.Generation, group.Id, candidate, config);
            var result = _session.Propose(action, WorkWidthDip, WorkHeightDip, _metrics);
            if (result.Proposal is not null && !WouldOverflowViewport(result.Proposal, out _))
                return candidate;
        }
        return null;
    }

    private void DisposeFolderGroups()
    {
        _folderGroups?.Dispose();
        _folderGroups = null;
    }

    private async Task AddFolderGroupAsync(int lane, SecondaryWallWindow? origin)
    {
        if (_modal || _viewBlocked || !_hasDocument || PersistenceInteractionBlocked) return;
        string? pickedPath = null;
        try
        {
            if (!await BeginModalAsync(origin, createDialogHost: false)) return;
            var hostWindow = (Microsoft.UI.Xaml.Window?)origin ?? this;
            var owner = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(WinRT.Interop.WindowNative.GetWindowHandle(hostWindow));
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(owner);
            pickedPath = (await picker.PickSingleFolderAsync())?.Path;
        }
        catch (Exception ex)
        {
            ReportWallStatus(string.Format(ProductStrings.Get("Entry.PickerFailed"), ex.Message), origin);
            return;
        }
        finally { EndModal(); }

        if (string.IsNullOrWhiteSpace(pickedPath)) return;
        var normalized = FolderGroupRules.NormalizeFolderPath(pickedPath);
        if (normalized is null || !FolderGroupRules.IsValidFolderPath(normalized)) return;

        await QueueUserMutationAsync(() =>
        {
            var current = Document;
            var mappedLane = Math.Clamp(WallViewportPolicy.MapCreationLane(current, lane), 0,
                Math.Min(63, Settings.FullScreen || Settings.ExpandColumns ? 63 : current.Columns));
            var insertion = mappedLane < current.Lanes.Count ? current.Lanes[mappedLane].Groups.Count : 0;
            var config = new FolderGroupConfig
            {
                Path = normalized,
                SortBy = FolderGroupSortBy.ModifiedTime,
                SortDescending = true,
                GroupItems = false,
                GroupBy = FolderGroupGrouping.FileType,
                AutoRows = true,
                ShowHidden = false,
                HideSubfolders = false,
            };
            var action = new AddFolderGroupAction(current.Generation, $"group-{Guid.NewGuid():N}",
                mappedLane, insertion, config, 1);
            var error = Apply(action);
            if (error is not null) ReportWallStatus(error, origin);
            else _folderGroups?.SyncGroups(Document);
            return Task.CompletedTask;
        });
    }

    private void RetryFolderGroup(string id) => _folderGroups?.RetryGroup(id);

    private async Task RebindFolderGroupAsync(string id, SecondaryWallWindow? origin)
    {
        if (_modal || _viewBlocked || !_hasDocument || PersistenceInteractionBlocked) return;
        if (FindAutomaticGroup(id) is not { Kind: StartGroupKind.Folder, Folder: { } currentFolder } group) return;
        string? pickedPath = null;
        try
        {
            if (!await BeginModalAsync(origin, createDialogHost: false)) return;
            var hostWindow = (Microsoft.UI.Xaml.Window?)origin ?? this;
            var owner = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(WinRT.Interop.WindowNative.GetWindowHandle(hostWindow));
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(owner);
            TargetItemPicker.SetSuggestedFolder(picker, currentFolder.Path);
            pickedPath = (await picker.PickSingleFolderAsync())?.Path;
        }
        catch (Exception ex)
        {
            ReportWallStatus(string.Format(ProductStrings.Get("Entry.PickerFailed"), ex.Message), origin);
            return;
        }
        finally { EndModal(); }

        if (string.IsNullOrWhiteSpace(pickedPath)) return;
        var normalized = FolderGroupRules.NormalizeFolderPath(pickedPath);
        if (normalized is null || !FolderGroupRules.IsValidFolderPath(normalized)) return;

        var draft = new AutoGroupDraft(group.AutomaticRows, 0, 0, currentFolder with { Path = normalized });
        var error = await SaveAutomaticGroupAsync(id, draft);
        if (error is not null) ReportWallStatus(error, origin);
    }

    private async Task EditAutomaticGroupAsync(string id, SecondaryWallWindow? origin)
    {
        if (_modal || _viewBlocked || !_hasDocument || PersistenceInteractionBlocked) return;
        try
        {
            if (!await BeginModalAsync(origin)) return;
            if (FindAutomaticGroup(id) is not { } group) return;
            var dialog = new AutoGroupEditorDialog(DialogOwner, group,
                draft => SaveAutomaticGroupAsync(id, draft),
                draft => SaveAutomaticGroupSync(id, draft),
                showUnavailableControls: Settings.ShowUnavailableControls);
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

    private WallAction BuildAutomaticGroupAction(StartGroup group, string id, AutoGroupDraft draft)
    {
        if (group.Kind != StartGroupKind.Folder)
            return new ConfigureAutomaticGroupAction(Document.Generation, id, draft.Rows,
                group.Kind == StartGroupKind.RecentlyAdded ? draft.Days : null,
                group.Kind == StartGroupKind.RecentlyUsed ? draft.MediumCount : null);

        var folder = draft.Folder ?? group.Folder ?? throw new InvalidOperationException("Missing folder config.");
        var rows = draft.Rows;
        if (folder.AutoRows)
        {
            if (Settings.LayoutLocked)
            {
                rows = group.AutomaticRows;
            }
            else if (_folderGroups?.MeasureRequiredRowsForConfig(id, folder) is { } measured)
            {
                rows = ResolveFittingFolderRows(group, folder, measured) ?? group.AutomaticRows;
            }
        }
        return new ConfigureFolderGroupAction(Document.Generation, id, rows, folder);
    }

    private async Task<string?> SaveAutomaticGroupAsync(string id, AutoGroupDraft draft)
    {
        if (FindAutomaticGroup(id) is not { } group)
            return ProductStrings.Get("Wall.EditFailed");
        var action = BuildAutomaticGroupAction(group, id, draft);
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
        var action = BuildAutomaticGroupAction(group, id, draft);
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
        else if (group.Kind == StartGroupKind.Folder)
        {
            _folderGroups?.SyncGroups(Document);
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
