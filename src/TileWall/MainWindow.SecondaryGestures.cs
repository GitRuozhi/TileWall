using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TileWall.ApplicationModel;
using TileWall.Core.Application;
using TileWall.Core.Grid;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Views;
using Windows.Foundation;

namespace TileWall;

public sealed partial class MainWindow
{
    private sealed class SecondaryDrag(SecondaryWallWindow wall, WallDocument basis, WallGeometry geometry,
        GestureSession gesture, WallMemberDropSession? memberDrop, GridSize? memberSize, ulong pressedAt, double threshold)
    {
        internal SecondaryWallWindow Wall { get; } = wall;
        internal WallDocument Basis { get; } = basis;
        internal WallGeometry Geometry { get; } = geometry;
        internal GestureSession Gesture { get; } = gesture;
        internal WallMemberDropSession? MemberDrop { get; } = memberDrop;
        internal GridSize? MemberSize { get; } = memberSize;
        internal ulong PressedAt { get; } = pressedAt;
        internal double Threshold { get; } = threshold;
        internal double Scale { get; } = wall.RasterizationScale;
        internal bool Announced { get; set; }
        internal bool PreviewActive { get; set; }
        internal WallAction? LastAction { get; set; }
        internal WallLayoutResult? LastResult { get; set; }
    }

    private SecondaryDrag? _secondaryDrag;
    private bool WallPointerGestureActive => _gesture.Phase != GesturePhase.Idle || _secondaryDrag is not null;

    private void ConnectSecondaryPointerGestures(SecondaryWallWindow wall)
    {
        var surface = wall.Surface;
        surface.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
            BeginSecondaryPointerGesture(wall, e)), true);
        surface.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
            TrackSecondaryPointerGesture(wall, e, released: false)), true);
        surface.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
            TrackSecondaryPointerGesture(wall, e, released: true)), true);
        surface.PointerCaptureLost += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, surface) && _secondaryDrag?.Gesture.PointerId == e.Pointer.PointerId)
                CancelSecondaryPointerGesture(wall);
        };
        surface.PointerCanceled += (_, e) =>
        {
            if (_secondaryDrag?.Gesture.PointerId == e.Pointer.PointerId) CancelSecondaryPointerGesture(wall);
        };
    }

    private void BeginSecondaryPointerGesture(SecondaryWallWindow wall, PointerRoutedEventArgs e)
    {
        if (WallPointerGestureActive || _deferredGesturePress is not null || LayoutMutationBlocked || _resizing ||
            _viewBlocked || _modal || !wall.CanInteract() || !ReferenceEquals(_presentedSecondaryDocument, Document) ||
            wall.Surface.Geometry is not { } geometry || WallTitleEditActive) return;
        var source = e.OriginalSource as DependencyObject;
        if (SearchMemberView.ContainsInput(source) || CalendarMemberView.ContainsInput(source)) return;
        var surface = wall.Surface;
        var pressed = e.GetCurrentPoint(surface);
        if (!pressed.Properties.IsLeftButtonPressed) return;
        var hit = surface.Hit(pressed.Position);
        if (hit.MemberId is null && (!hit.GroupHandle || Settings.LayoutLocked)) return;

        try
        {
            var group = geometry.Groups.FirstOrDefault(item => item.GroupId == hit.GroupId);
            if (group is null) return;
            var bounds = hit.MemberId is { } memberId
                ? group.Members.FirstOrDefault(member => member.MemberId == memberId)?.Bounds
                : group.Bounds;
            if (bounds is not { } placement || hit.MemberId is not null && FindMember(hit.MemberId) is null) return;
            var basis = Document;
            YieldDeferredReclamation();
            _puzzles.SetGate(MemberCarouselGate.Gesture);
            var offset = new Point(pressed.Position.X - placement.X, pressed.Position.Y - placement.Y);
            var gesture = new GestureSession();
            gesture.Begin(e.Pointer.PointerId, pressed.Position, offset, default,
                surface.CreateDragVisual(hit.MemberId, hit.GroupHandle ? hit.GroupId : null),
                hit.MemberId, hit.GroupHandle ? hit.GroupId : null);
            var member = gesture.MemberId is { } id ? FindMember(id) : null;
            var resolver = member is null ? null : new WallMemberDropSession(basis, member.Id, gesture.NewGroupId, _metrics,
                requireFreeSpace: true);
            var threshold = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse ? 3 : 7;
            _secondaryDrag = new(wall, basis, geometry, gesture, resolver, member?.LocalBounds.Size, pressed.Timestamp, threshold);
            if (_traceInput)
                TraceInput($"SecondaryDrop press x={pressed.Position.X:F1} y={pressed.Position.Y:F1} offset={offset} member={member?.Id} group={gesture.GroupId}");

            for (var node = source; node is not null && !ReferenceEquals(node, surface); node = VisualTreeHelper.GetParent(node))
            {
                if (node is not Button button) continue;
                button.ReleasePointerCapture(e.Pointer);
                break;
            }
            if (!surface.CapturePointer(e.Pointer))
            {
                CancelSecondaryPointerGesture(wall);
                wall.ShowStatus(ProductStrings.Get("Wall.CaptureFailed"));
            }
        }
        catch (Exception error) { ReportSecondaryGestureFailure(wall, error); }
    }

    private void TrackSecondaryPointerGesture(SecondaryWallWindow wall, PointerRoutedEventArgs e, bool released)
    {
        if (_secondaryDrag is not { } drag || !ReferenceEquals(drag.Wall, wall) || drag.Gesture.PointerId != e.Pointer.PointerId) return;
        var gesture = drag.Gesture;
        try
        {
            if (!wall.CanInteract() || !ReferenceEquals(Document, drag.Basis) || drag.Scale != wall.RasterizationScale ||
                !ReferenceEquals(_presentedSecondaryDocument, drag.Basis))
            {
                CancelSecondaryPointerGesture(wall);
                return;
            }
            if (gesture.Phase == GesturePhase.Pressed)
                foreach (var sample in e.GetIntermediatePoints(wall.Surface))
                    if (sample.Timestamp >= drag.PressedAt && gesture.Advance(sample.Position, drag.Threshold)) break;

            var point = SecondaryPointerPoint(wall, e, drag.Scale);
            var dragging = gesture.Advance(point, drag.Threshold);
            if (dragging) ShowSecondaryDrag(drag, point);
            if (!released) return;

            e.Handled = true;
            var memberId = gesture.MemberId;
            var action = drag.LastAction;
            var result = drag.LastResult;
            if (_traceInput)
                TraceInput($"SecondaryDrop release x={point.X:F1} y={point.Y:F1} member={memberId} action={action} rejection={result?.Rejection} detail={result?.Detail}");
            var drop = dragging && action is not null && result is { Proposal: not null }
                ? new WallDropPlan(drag.Basis, result, action, PrependLane: false) : null;
            if (drop is { HasChange: false }) drop = null;
            if (drop is not null) _presentedSecondaryDocument = drop.Proposal.Document;
            CancelSecondaryPointerGesture(wall, keepPreview: drop is not null);
            if (!dragging)
            {
                if (memberId is not null) LaunchMember(memberId, elevated: false, wall.ShowStatus, wall);
                SuppressMemberClick(memberId);
                return;
            }
            SuppressMemberClick(memberId);
            if (drop is null)
            {
                wall.ShowStatus(DescribeDropFailure(result));
                return;
            }
            EnqueueDrop(drop, wall);
        }
        catch (Exception error) { ReportSecondaryGestureFailure(wall, error); }
    }

    private static Point SecondaryPointerPoint(SecondaryWallWindow wall, PointerRoutedEventArgs e, double scale)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
            wall.Content is UIElement root && GetCursorPos(out var cursor))
        {
            var clientOrigin = new CursorPoint();
            if (ClientToScreen(wall.WindowHandle, ref clientOrigin))
            {
                var rootPoint = new Point((cursor.X - clientOrigin.X) / scale, (cursor.Y - clientOrigin.Y) / scale);
                return root.TransformToVisual(wall.Surface).TransformPoint(rootPoint);
            }
        }
        return e.GetCurrentPoint(wall.Surface).Position;
    }

    private void ShowSecondaryDrag(SecondaryDrag drag, Point point)
    {
        var wall = drag.Wall;
        var gesture = drag.Gesture;
        if (!drag.Announced)
        {
            drag.Announced = true;
            wall.ShowStatus(ProductStrings.Get(gesture.GroupId is null ? "Wall.SecondaryMemberDrag" : "Wall.SecondaryGroupDrag"),
                FeedbackKind.Information);
        }

        var transform = wall.Surface.TransformToVisual(wall.DragOverlay);
        var pointerInViewport = transform.TransformPoint(point);
        var inViewport = new Rect(0, 0, wall.DragOverlay.ActualWidth, wall.DragOverlay.ActualHeight).Contains(pointerInViewport);
        var action = inViewport ? FindSecondaryDropAction(drag, point) : null;
        var targetChanged = action != drag.LastAction;
        if (action is null)
        {
            drag.LastResult = InvalidDrop(inViewport ? "Wall.OutsideGroup" : "Wall.OutsideWall");
        }
        else if (targetChanged)
        {
            drag.LastResult = WallDropPlan.Calculate(drag.Basis, action, false, WorkWidthDip, WorkHeightDip, _metrics);
        }
        drag.LastAction = action;
        var allowed = drag.LastResult?.Proposal is not null;
        if (targetChanged)
        {
            if (drag.LastResult?.Proposal is { } proposal)
            {
                wall.Surface.Render(proposal.Document, proposal.Geometry);
            }
            else
            {
                wall.Surface.Render(drag.Basis);
            }
            drag.PreviewActive = drag.LastResult?.Proposal is not null;
        }
        drag.MemberDrop?.SetDisplayed(allowed && action is MoveMemberAction member ? member.SnappedSlot : null);
        wall.Surface.ShowDragCue(gesture.MemberId, allowed, gesture.GroupId);
        if (gesture.GroupId is not null && targetChanged)
            wall.Surface.ShowGroupDropTarget(allowed && action is MoveGroupAction group
                ? SecondaryGroupDropTitleBounds(drag.Geometry, group) : null);
        if (gesture.GhostHost is null && gesture.GhostVisual is { } visual)
        {
            var frame = new Border { Width = visual.Width, Height = visual.Height, Child = visual };
            wall.DragOverlay.Children.Add(frame);
            gesture.SetGhostHost(frame);
        }
        if (gesture.GhostHost is { } ghost)
        {
            Canvas.SetLeft(ghost, pointerInViewport.X - gesture.GrabOffset.X);
            Canvas.SetTop(ghost, pointerInViewport.Y - (gesture.GroupId is null ? gesture.GrabOffset.Y : 12));
            ghost.Opacity = allowed ? 1 : 0.55;
        }
    }

    private DipRect SecondaryGroupDropTitleBounds(WallGeometry geometry, MoveGroupAction action)
    {
        // Anchor the preview to the open gap before release compacts the lanes.
        var previous = geometry.Groups.Where(group => group.LaneIndex == action.LaneIndex && group.GroupId != action.GroupId)
            .Take(action.GroupInsertIndex).LastOrDefault();
        var top = previous is null ? _metrics.TopMargin : previous.Bounds.Y + previous.Bounds.Height + _metrics.GroupGap;
        var left = _metrics.Margin + action.LaneIndex * (_metrics.LaneWidth + _metrics.ColumnGap);
        return new(left, top, _metrics.LaneWidth, _metrics.TitleHeight);
    }

    private WallAction? FindSecondaryDropAction(SecondaryDrag drag, Point point)
    {
        var basis = drag.Basis;
        var gesture = drag.Gesture;
        var width = Math.Max(drag.Geometry.WallWidth, drag.Wall.Scroll.ViewportWidth);
        var laneStride = _metrics.LaneWidth + _metrics.ColumnGap;
        var visibleLanes = (int)Math.Floor((width - 2 * _metrics.Margin + _metrics.ColumnGap) / laneStride);
        var lanes = Math.Min(64, Math.Max(basis.Columns, visibleLanes));
        if (drag.MemberDrop is { } resolver && drag.MemberSize is { } size)
        {
            var bounds = WallMemberDropResolver.DragBounds(new(point.X, point.Y),
                new(gesture.GrabOffset.X, gesture.GrabOffset.Y), size, _metrics);
            var slot = resolver.Snap(bounds);
            if (slot.LaneIndex < 0 || slot.LaneIndex >= lanes || slot.Bounds.Row < 0) return null;
            return resolver.Resolve(slot);
        }
        if (gesture.GroupId is not { } groupId || point.Y < _metrics.TopMargin) return null;
        var lane = (int)Math.Floor((point.X - _metrics.Margin) / laneStride);
        if (lane < 0 || lane >= lanes) return null;
        var index = drag.Geometry.Groups.Count(group => group.LaneIndex == lane && group.GroupId != groupId &&
            group.TitleBounds.Y + group.TitleBounds.Height / 2 < point.Y);
        return new MoveGroupAction(basis.Generation, groupId, lane, index) { RequireFreeSpace = true };
    }

    private bool CancelSecondaryPointerGesture(SecondaryWallWindow? wall = null, bool keepPreview = false)
    {
        if (_secondaryDrag is not { } drag || wall is not null && !ReferenceEquals(drag.Wall, wall)) return false;
        _secondaryDrag = null;
        var surface = drag.Wall.Surface;
        if (!keepPreview && drag.PreviewActive) surface.Render(drag.Basis);
        if (drag.Gesture.GhostHost is { } ghost) drag.Wall.DragOverlay.Children.Remove(ghost);
        surface.ShowGroupDropTarget(null);
        surface.ShowDragCue(null, false);
        drag.Gesture.End();
        surface.ReleasePointerCaptures();
        UpdatePuzzleGate();
        if (!keepPreview) QueueSecondaryPresentation();
        ResumeEnvironmentAdaptation();
        ImportReadinessChanged?.Invoke();
        return true;
    }

    private void ReportSecondaryGestureFailure(SecondaryWallWindow wall, Exception error)
    {
        CancelSecondaryPointerGesture(wall);
        UpdatePuzzleGate();
        ReportWallStatus(string.Format(ProductStrings.Get("Wall.GestureFailed"), error.Message), wall);
    }
}
