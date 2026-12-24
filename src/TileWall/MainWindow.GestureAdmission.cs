using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TileWall.ApplicationModel;
using TileWall.Core.Grid;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Shell.Interop;
using Windows.Foundation;

namespace TileWall;

public sealed partial class MainWindow
{
    private sealed class DeferredGesturePress(DeferredGesturePressState state, Action releaseCapture)
    {
        internal DeferredGesturePressState State { get; } = state;
        internal uint PointerId => State.PointerId;
        internal string? MemberId => State.MemberId;
        internal string? GroupId => State.GroupId;
        internal bool Released => State.Released;
        internal Point ReleaseScreen => ToPoint(State.ReleaseScreen);
        internal bool ReleaseIsMouse => State.ReleaseIsMouse;
        private Action _releaseCapture = releaseCapture;

        internal void ReleasePointerCaptureOnce()
        {
            var release = _releaseCapture;
            _releaseCapture = static () => { };
            release();
        }
    }

    private DeferredGesturePress? _deferredGesturePress;

    private static DipPoint ToDipPoint(Point point) => new(point.X, point.Y);
    private static Point ToPoint(DipPoint point) => new(point.X, point.Y);

    private void OnDropHoverPointerChanged(object sender, PointerRoutedEventArgs e)
    {
        if (Surface.HasDropHover && e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse)
            RestoreDropHover(restore: false);
    }

    private void RestoreDropHover(bool restore = true)
    {
        if (_windowClosing || ShutdownStarted || _modal || _viewBlocked || !_hasDocument || !AppWindow.IsVisible ||
            _gesture.Phase != GesturePhase.Idle || (Win32Api.GetAsyncKeyState(1) & 0x8000) != 0 ||
            !GetCursorPos(out var cursor) || !TryGetResizeScreenPoint(default, Scale, out var origin)) return;
        var root = new Point((cursor.X - origin.X) / Scale, (cursor.Y - origin.Y) / Scale);
        var point = _scrollRegion.Contains(root) ? WallRoot.TransformToVisual(Surface).TransformPoint(root) : (Point?)null;
        Surface.UpdateDropHover(point, restore);
    }

    // A real mouse press during an interactive layout save or background
    // save can reserve this path. Existing queued mutations keep their order.
    // Other foreground saves and closed admission keep their interaction gate.
    private bool TryDeferGesturePress(PointerRoutedEventArgs e)
    {
        if (DeferredGesturePressState.ShouldConsumeCompetingPress(_deferredGesturePress?.State))
        {
            ReleaseChildButtonCapture(e);
            e.Handled = true;
            if (_traceInput && _deferredGesturePress is { } active)
                TraceInput($"DeferredPress ignore-press pointer={e.Pointer.PointerId} active={active.PointerId} released={active.Released}");
            return true;
        }
        if (!_persistencePending || !(_backgroundPersistencePending || _interactivePersistencePending) ||
            (_userMutationReservations != 0 && !_interactivePersistencePending) ||
            _persistenceAdmissionClosed || _openingWall || _modal || _viewBlocked || !_hasDocument ||
            _windowClosing || ShutdownStarted || _resizing || WallPointerGestureActive ||
            e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
            !e.GetCurrentPoint(Surface).Properties.IsLeftButtonPressed ||
            !TryGetResizeScreenPoint(e.GetCurrentPoint(WallRoot).Position, Scale, out var screen)) return false;
        if (_viewportTransition is { AutomaticHeight: true } or { ResizeSettlement: true }) StopViewportTransition();
        var pressed = e.GetCurrentPoint(Surface);
        var point = pressed.Position;
        var hit = Surface.Hit(point);
        if (hit.MemberId is null && !hit.GroupHandle || Settings.LayoutLocked && hit.GroupHandle ||
            Surface.Geometry is not { } geometry) return false;
        var bounds = hit.MemberId is { } memberId
            ? geometry.Groups.SelectMany(group => group.Members).First(member => member.MemberId == memberId).Bounds
            : geometry.Groups.First(group => group.GroupId == hit.GroupId).Bounds;
        var pointer = e.Pointer;
        var state = new DeferredGesturePressState(
            pointer.PointerId,
            hit.MemberId,
            hit.GroupHandle ? hit.GroupId : null,
            ToDipPoint(screen),
            ToDipPoint(point),
            new DipPoint(point.X - bounds.X, point.Y - bounds.Y),
            pressed.Timestamp,
            Scale);
        var press = new DeferredGesturePress(state, () => Surface.ReleasePointerCapture(pointer));
        _deferredGesturePress = press;
        ReleaseChildButtonCapture(e);
        if (!Surface.CapturePointer(pointer))
        {
            _deferredGesturePress = null;
            return false;
        }
        e.Handled = true;
        TraceInput($"DeferredPress defer pointer={pointer.PointerId} member={press.MemberId} group={press.GroupId} screen={screen.X:F1},{screen.Y:F1}");
        Status(ProductStrings.Get("Wall.SettingsSaving"));
        _ = AwaitDeferredGesturePressAsync(press);
        return true;
    }

    private void ReleaseChildButtonCapture(PointerRoutedEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, Surface);
            node = VisualTreeHelper.GetParent(node))
        {
            if (node is not Button button) continue;
            button.ReleasePointerCapture(e.Pointer);
            break;
        }
    }

    private async Task AwaitDeferredGesturePressAsync(DeferredGesturePress press)
    {
        try
        {
            await QueueUserMutationAsync(() =>
            {
                try
                {
                    if (!ReferenceEquals(_deferredGesturePress, press)) return Task.CompletedTask;
                    var mouseDown = press.Released || (Win32Api.GetAsyncKeyState(1) & 0x8000) != 0;
                    CursorPoint cursor = default;
                    var hasCursor = press.Released || GetCursorPos(out cursor);
                    var basis = _hasDocument ? DropBasis : null;
                    WallGeometry? geometry = null;
                    DipRect? targetBounds = null;
                    if (basis is not null)
                    {
                        var measured = Surface.Geometry ?? WallLayoutEngine.Measure(basis, _metrics);
                        targetBounds = FindDeferredTargetBounds(basis, ref measured, press.State);
                        geometry = measured;
                    }
                    var outcome = press.State.EvaluateResume(new DeferredPressResumeContext(
                        Modal: _modal,
                        Resizing: _resizing,
                        HasDocument: _hasDocument,
                        GestureIdle: _gesture.Phase == GesturePhase.Idle,
                        SecondaryGestureActive: _secondaryDrag is not null,
                        ViewBlocked: _viewBlocked,
                        WindowVisible: AppWindow.IsVisible,
                        Scale: Scale,
                        LayoutLocked: basis?.Settings.LayoutLocked ?? false,
                        TargetExists: targetBounds is not null,
                        MouseButtonDown: mouseDown,
                        HasCursorPosition: hasCursor));
                    switch (outcome)
                    {
                        case DeferredPressResumeOutcome.Cancel:
                            DiscardDeferredGesturePress(press, "state-invalid");
                            UpdatePuzzleGate();
                            return Task.CompletedTask;
                        case DeferredPressResumeOutcome.LayoutLocked:
                        {
                            var wasReleased = press.Released;
                            DiscardDeferredGesturePress(press, "layout-locked");
                            UpdatePuzzleGate();
                            if (wasReleased) Status(ProductStrings.Get("Wall.LayoutLocked"));
                            return Task.CompletedTask;
                        }
                        case DeferredPressResumeOutcome.TargetMissing:
                        {
                            var wasReleased = press.Released;
                            DiscardDeferredGesturePress(press, "target-missing");
                            UpdatePuzzleGate();
                            if (wasReleased) Status(DescribeDropFailure(new(null, WallRejection.ObjectNotFound, null)));
                            return Task.CompletedTask;
                        }
                        case DeferredPressResumeOutcome.ReplayDrop:
                            ReplayReleasedDeferredGesturePress(press, geometry!, targetBounds!.Value);
                            return Task.CompletedTask;
                        case DeferredPressResumeOutcome.BeginLiveDrag:
                            press.State.ObserveScreenPoint(new(cursor.X, cursor.Y));
                            BeginAdmittedLiveDrag(press, geometry!, targetBounds!.Value);
                            return Task.CompletedTask;
                        default:
                            return Task.CompletedTask;
                    }
                }
                catch (Exception ex)
                {
                    _deferredGesturePress = null;
                    press.ReleasePointerCaptureOnce();
                    RecoverGestureError(ex);
                    return Task.CompletedTask;
                }
            });
        }
        finally
        {
            if (ReferenceEquals(_deferredGesturePress, press))
            {
                DiscardDeferredGesturePress(press, "aborted");
                UpdatePuzzleGate();
            }
        }
    }

    private DipRect? FindDeferredTargetBounds(WallDocument basis, ref WallGeometry geometry, DeferredGesturePressState state)
    {
        var existsInBasis = state.MemberId is { } id
            ? basis.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members).Any(member => member.Id == id)
            : state.GroupId is { } groupId && basis.Lanes.SelectMany(lane => lane.Groups).Any(group => group.Id == groupId);
        if (!existsInBasis) return null;
        var bounds = LookupBounds(geometry, state);
        if (bounds is not null) return bounds;
        geometry = WallLayoutEngine.Measure(basis, _metrics);
        return LookupBounds(geometry, state);

        static DipRect? LookupBounds(WallGeometry current, DeferredGesturePressState target) =>
            target.MemberId is { } memberId
                ? current.Groups.SelectMany(group => group.Members).FirstOrDefault(member => member.MemberId == memberId)?.Bounds
                : current.Groups.FirstOrDefault(group => group.GroupId == target.GroupId)?.Bounds;
    }

    private void BeginAdmittedLiveDrag(DeferredGesturePress press, WallGeometry geometry, DipRect bounds)
    {
        _puzzles.SetGate(MemberCarouselGate.Gesture);
        StopViewportTransition();
        var anchor = press.State.AnchorFromBounds(bounds);
        var point = ToPoint(anchor);
        var origin = AppWindow.Position;
        var ghost = Surface.CreateDragVisual(press.MemberId, press.GroupId);
        _gestureScrollOffset = new(WallScroll.HorizontalOffset, WallScroll.VerticalOffset);
        if (!_gesture.Begin(press.PointerId, point, ToPoint(press.State.GrabOffset), new(origin.X, origin.Y),
            ghost, press.MemberId, press.GroupId))
        {
            DiscardDeferredGesturePress(press, "begin-failed");
            UpdatePuzzleGate();
            return;
        }
        _deferredGesturePress = null; // Capture now belongs to the admitted gesture.
        _gesturePressTimestamp = press.State.PressTimestamp;
        _gestureThresholdDip = DeferredGesturePressState.MouseDragThresholdDip; // Deferred admission accepts mouse presses only.
        _gestureScreenStart = ToPoint(press.State.ScreenStart);
        _gesturePointerScrollStart = _gestureScrollOffset;
        _gestureMarginStart = new(WallScroll.Margin.Left, WallScroll.Margin.Top);
        BeginGestureFrames(geometry);
        // Preserve a threshold crossing observed while waiting, including a return to the press point.
        _gesture.Advance(ToPoint(press.State.TranslateFromScreen(anchor, press.State.FurthestScreen)),
            DeferredGesturePressState.MouseDragThresholdDip);
        _latestDragPoint = ToPoint(press.State.TranslateFromScreen(anchor, press.State.LatestScreen));
        _dragInputPending = true;
        UpdatePuzzleGate();
        QueueDragFrameWake();
    }

    private void ReplayReleasedDeferredGesturePress(DeferredGesturePress press, WallGeometry geometry, DipRect bounds)
    {
        _deferredGesturePress = null;
        StopViewportTransition();
        var replay = press.State.ComputeReplayPoints(bounds);
        var origin = AppWindow.Position;
        _gestureScrollOffset = new(WallScroll.HorizontalOffset, WallScroll.VerticalOffset);
        if (!_gesture.Begin(press.PointerId, ToPoint(replay.Start), ToPoint(press.State.GrabOffset),
            new(origin.X, origin.Y), ghostVisual: null, press.MemberId, press.GroupId))
        {
            TraceInput($"DeferredPress cancel pointer={press.PointerId} member={press.MemberId} group={press.GroupId} released=True reason=begin-failed");
            UpdatePuzzleGate();
            return;
        }
        BeginGestureFrames(geometry);
        var drop = CalculateDrop(ToPoint(replay.Drop));
        var before = _gestureDocument ?? Document;
        var action = _dropAction;
        if (drop is not { Proposal: not null })
        {
            TerminateGesture(restoreScroll: false, restoreView: true);
            if (press.ReleaseIsMouse) RestoreDropHover();
            AppLog.Warn("WallDrop", $"rejection={drop?.Rejection} detail={drop?.Detail}");
            TraceInput($"DeferredPress replay-drop member={press.MemberId} group={press.GroupId} rejected={drop?.Rejection} detail={drop?.Detail}");
            Status(DescribeDropFailure(drop));
            return;
        }
        var pending = new WallDropPlan(before, drop, action.Action, action.Prepend);
        if (pending.HasChange)
        {
            var preview = pending.Proposal;
            if (!Settings.FullScreen && Surface.Geometry?.WallHeight != preview.Geometry.WallHeight)
                Surface.BeginAutomaticHeightPresentation();
            Surface.Render(preview.Document, preview.Geometry);
            Surface.RefreshClocks(_clock.UtcNow);
            ApplyViewport(preview.Document, preview.Geometry, animateMode: false, animateHeight: true);
        }
        TerminateGesture(restoreScroll: false, restoreView: false);
        if (press.ReleaseIsMouse) RestoreDropHover();
        _performance.End("release", Surface.VisualCreationCount, Surface.GridCreationCount);
        TraceInput($"DeferredPress replay-drop member={press.MemberId} group={press.GroupId} base={before.Generation} next={pending.Proposal.Document.Generation} changed={pending.HasChange}");
        if (pending.HasChange) EnqueueDrop(pending);
    }

    private bool UpdateDeferredGesturePress(PointerRoutedEventArgs e)
    {
        if (_deferredGesturePress is not { } press) return false;
        var leftDown = e.GetCurrentPoint(Surface).Properties.IsLeftButtonPressed;
        if (!press.State.ShouldConsumePointerMove(e.Pointer.PointerId, leftDown, out var shouldRecord)) return false;
        if (shouldRecord)
        {
            ObserveDeferredGestureHistory(press, e);
            if (GetCursorPos(out var cursor)) press.State.ObserveScreenPoint(new(cursor.X, cursor.Y));
        }
        e.Handled = true;
        return true;
    }

    private void ObserveDeferredGestureHistory(DeferredGesturePress press, PointerRoutedEventArgs e)
    {
        foreach (var sample in e.GetIntermediatePoints(Surface))
            press.State.ObserveContentSample(ToDipPoint(sample.Position), sample.Timestamp);
    }

    private bool ReleaseDeferredGesturePress(PointerRoutedEventArgs e)
    {
        if (_deferredGesturePress is not { } press) return false;
        var leftDown = e.GetCurrentPoint(Surface).Properties.IsLeftButtonPressed;
        DipPoint? releasePoint = null;
        if (!press.Released && press.PointerId == e.Pointer.PointerId && !leftDown)
        {
            ObserveDeferredGestureHistory(press, e);
            if (TryGetResizeScreenPoint(e.GetCurrentPoint(WallRoot).Position, press.State.Scale, out var release))
                releasePoint = ToDipPoint(release);
            else if (GetCursorPos(out var cursor))
                releasePoint = new DipPoint(cursor.X, cursor.Y);
        }
        var outcome = press.State.HandleRelease(e.Pointer.PointerId, leftDown, releasePoint,
            e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse);
        switch (outcome)
        {
            case DeferredPressReleaseOutcome.Ignore:
                return false;
            case DeferredPressReleaseOutcome.SwallowIgnoredPress:
                e.Handled = true;
                return true;
            case DeferredPressReleaseOutcome.LaunchClick:
                if (!DiscardDeferredGesturePress(press, "click")) return false;
                e.Handled = true;
                if (press.MemberId is { } memberId && FindMember(memberId) is not null)
                {
                    _suppressClickMember = null;
                    try { LaunchMember(memberId); }
                    finally { SuppressMemberClick(memberId); }
                }
                return true;
            case DeferredPressReleaseOutcome.QueueReplay:
                press.ReleasePointerCaptureOnce();
                SuppressMemberClick(press.MemberId);
                TraceInput($"DeferredPress release-queued pointer={press.PointerId} member={press.MemberId} group={press.GroupId} screen={press.ReleaseScreen.X:F1},{press.ReleaseScreen.Y:F1}");
                e.Handled = true;
                return true;
            default:
                return false;
        }
    }

    private bool CancelDeferredGesturePress(uint? pointerId = null)
    {
        if (_deferredGesturePress is not { } press || !press.State.ShouldCancel(pointerId)) return false;
        return DiscardDeferredGesturePress(press, pointerId is null ? "explicit" : "capture-lost");
    }

    private bool DiscardDeferredGesturePress(DeferredGesturePress press, string reason)
    {
        if (!ReferenceEquals(_deferredGesturePress, press)) return false;
        _deferredGesturePress = null;
        SuppressMemberClick(press.MemberId);
        press.ReleasePointerCaptureOnce();
        TraceInput($"DeferredPress cancel pointer={press.PointerId} member={press.MemberId} group={press.GroupId} released={press.Released} reason={reason}");
        return true;
    }
}
