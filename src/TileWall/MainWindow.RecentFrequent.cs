using Microsoft.UI.Dispatching;
using TileWall.ApplicationModel;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private IReadOnlyList<RecentWallItem> _recentItems = [];
    private DispatcherQueueTimer? _recentCleanupTimer;
    private bool _recentUsageSaveQueued;

    private void ConnectRecentWallFrames()
    {
        Surface.ResolveRecentTransition = id => _puzzles.RecentTransitionFor(id, Scale);
        _puzzles.RecentFrameChanged += (id, transition) =>
        {
            Surface.UpdateRecentFrame(id, Surface.ResolveRecentTransition?.Invoke(id) ?? transition);
            foreach (var wall in _secondaryWalls.Values)
                if (wall.IsVisible) wall.Surface.UpdateRecentFrame(id, wall.Surface.ResolveRecentTransition?.Invoke(id) ?? transition);
            if (_recentItems.Any(item => item.IsSeed && item.Source.Id == id) || _recentlyAddedEntries.ContainsKey(id) ||
                _folderGroups?.TryResolveItem(id, out _) == true)
                UpdateMenuFrames(id, transition.NextFrame, transition.Progress);
        };
    }

    private void RefreshRecentItemSnapshot(WallDocument document)
    {
        _folderGroups?.SyncGroups(document);
        _recentItems = document.Lanes.Any(lane => lane.Groups.Any(group => group.IsRecentlyUsed))
            ? _session.GetRecentItems(_clock.UtcNow) : [];
        var combined = new List<RecentWallItem>(_recentItems.Count + _recentlyAddedItems.Count);
        combined.AddRange(_recentItems);
        if (document.Lanes.SelectMany(lane => lane.Groups).Any(group => group.Kind == StartGroupKind.RecentlyAdded))
            combined.AddRange(_recentlyAddedItems);
        if (_folderGroups is not null && document.Lanes.SelectMany(lane => lane.Groups).Any(group => group.Kind == StartGroupKind.Folder))
            combined.AddRange(_folderGroups.GetAllItems());
        _puzzles.SetRecentFrameDemand(combined);
    }

    private void RefreshAcceptedRecentUsage()
    {
        if (!_hasDocument || _viewBlocked || _windowClosing || ShutdownStarted) return;
        var document = Document;
        RefreshRecentItemSnapshot(document);
        Surface.RefreshRecentlyUsedItems();
        if (_searchNonMatches is not null) RefreshSearch(document);
        _menuStart.RefreshRecentlyUsed();
        OnSecondaryCommit(document);
        foreach (var wall in _secondaryWalls.Values)
            if (wall.IsVisible) wall.RefreshAutomaticGroups();
        UpdateVisibleWallFrames();
        if (AppWindow.IsVisible && PresentationBounds != ScreenPresentationBounds &&
            _presentationVerticalOverflow != Surface.HasContentBelow(_scrollRegion.Height + .01))
            ApplyViewport(animateMode: false);
    }

    internal void StartRecentUsageCleanup()
    {
        if (_recentCleanupTimer is not null || ShutdownStarted || _windowClosing) return;
        var timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = TimeSpan.FromSeconds(30);
        timer.Tick += OnRecentUsageCleanup;
        _recentCleanupTimer = timer;
        timer.Start();
    }

    private void OnRecentUsageCleanup(DispatcherQueueTimer timer, object args)
    {
        if (!ReferenceEquals(_recentCleanupTimer, timer) || ShutdownStarted || _windowClosing) return;
        if (_hasDocument && !_viewBlocked && !_persistenceAdmissionClosed)
        {
            _session.QueueRecentUsageCleanup();
            QueueRecentUsageSave();
        }
        timer.Interval = TimeSpan.FromDays(1);
        timer.Start();
    }

    private void StopRecentUsageCleanup()
    {
        if (_recentCleanupTimer is not { } timer) return;
        _recentCleanupTimer = null;
        timer.Stop();
        timer.Tick -= OnRecentUsageCleanup;
    }

    private bool CanDrainRecentUsage => _session.HasPendingRecentUsage && !_session.WritePending &&
        !PersistenceWriteBlocked && _userMutationReservations == 0 && _hasDocument && !_viewBlocked &&
        !_welcomeInitializationPending && !_modal && !_resizing && !_nativeSizingActive && !WallTitleEditActive &&
        _drops.Count == 0 && !WallPointerGestureActive && !_windowClosing && !ShutdownStarted;

    private void QueueRecentUsageSave()
    {
        if (_recentUsageSaveQueued || !CanDrainRecentUsage) return;
        _recentUsageSaveQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _recentUsageSaveQueued = false;
            if (!CanDrainRecentUsage) return;
            _persistencePending = _backgroundPersistencePending = true;
            YieldDeferredReclamation();
            _puzzles.SetPersistenceBusy(true);
            UpdateResizeZones();
            var operation = SaveRecentUsageAsync();
            _pendingPersistence = operation.IsCompleted ? null : operation;
        });
    }

    private async Task SaveRecentUsageAsync()
    {
        var saved = false;
        try
        {
            await _session.DrainRecentUsageAsync();
            saved = true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("RecentUsage", ex.Message);
            if (_session.ViewBlocked && !_windowClosing && !ShutdownStarted) BlockView(ex.Message);
        }
        finally { CompletePersistence(scheduleRecentUsage: saved); }
    }

    internal async Task DrainRecentUsageForExitAsync()
    {
        if (!_session.HasPendingRecentUsage || _windowClosing || _session.ViewBlocked) return;
        try { await _session.DrainRecentUsageAsync(); }
        catch (Exception ex) when (_session.ViewBlocked) { AppLog.Warn("RecentUsage", ex.Message); }
    }

    private Task AddRecentlyUsedGroupAsync(int lane, SecondaryWallWindow? origin,
        StartGroupKind kind = StartGroupKind.RecentlyUsed) => QueueUserMutationAsync(() =>
    {
        var current = Document;
        lane = Math.Clamp(WallViewportPolicy.MapCreationLane(current, lane), 0,
            Math.Min(63, Settings.FullScreen || Settings.ExpandColumns ? 63 : current.Columns));
        var insertion = lane < current.Lanes.Count ? current.Lanes[lane].Groups.Count : 0;
        var error = Apply(new AddRecentlyUsedGroupAction(current.Generation, $"group-{Guid.NewGuid():N}", lane, insertion) { Kind = kind });
        if (error is not null) ReportWallStatus(error, origin);
        return Task.CompletedTask;
    });

    private Task RemoveRecentlyUsedGroupAsync(string id, SecondaryWallWindow? origin) => QueueUserMutationAsync(() =>
    {
        var error = Apply(new RemoveRecentlyUsedGroupAction(Document.Generation, id));
        if (error is not null) ReportWallStatus(error, origin);
        return Task.CompletedTask;
    });
}
