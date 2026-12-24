using TileWall.Core.Grid;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Wall;

public sealed class DeferredGesturePressStateTests
{
    private static DeferredGesturePressState CreateMemberPress(double scale = 1.5) =>
        new(
            pointerId: 1,
            memberId: "tile-1",
            groupId: null,
            screenStart: new DipPoint(300, 400),
            contentStart: new DipPoint(120, 140),
            grabOffset: new DipPoint(20, 16),
            pressTimestamp: 1000,
            scale: scale);

    private static DeferredGesturePressState CreateGroupPress(double scale = 1.0) =>
        new(
            pointerId: 1,
            memberId: null,
            groupId: "group-1",
            screenStart: new DipPoint(100, 100),
            contentStart: new DipPoint(50, 20),
            grabOffset: new DipPoint(38, 12),
            pressTimestamp: 2000,
            scale: scale);

    private static DeferredPressResumeContext ReadyContext(
        double scale = 1.5,
        bool mouseDown = false,
        bool hasCursor = false,
        bool layoutLocked = false,
        bool targetExists = true) =>
        new(
            Modal: false,
            Resizing: false,
            HasDocument: true,
            GestureIdle: true,
            SecondaryGestureActive: false,
            ViewBlocked: false,
            WindowVisible: true,
            Scale: scale,
            LayoutLocked: layoutLocked,
            TargetExists: targetExists,
            MouseButtonDown: mouseDown,
            HasCursorPosition: hasCursor);

    [Fact]
    public void ReleaseBelowThresholdRemainsLaunchClickAndDoesNotQueueReplay()
    {
        var press = CreateMemberPress(scale: 2.0); // threshold = 6 screen px
        press.ObserveScreenPoint(new DipPoint(302, 403)); // Manhattan = 5 < 6

        var outcome = press.HandleRelease(pointerId: 1, leftButtonPressed: false,
            releaseScreen: new DipPoint(302, 403), isMouse: true);

        Assert.Equal(DeferredPressReleaseOutcome.LaunchClick, outcome);
        Assert.False(press.Released);
        Assert.False(press.CrossedDragThreshold);
    }

    [Fact]
    public void ReleaseAtOrAboveThresholdQueuesReplayAndPreservesReturnToOriginExcursion()
    {
        var press = CreateMemberPress(scale: 1.5); // threshold = 4.5 screen px
        press.ObserveContentSample(new DipPoint(110, 140), sampleTimestamp: 999); // stale timestamp ignored
        Assert.False(press.CrossedDragThreshold);

        press.ObserveContentSample(new DipPoint(125, 140), sampleTimestamp: 1005); // +5 DIP = +7.5 px >= 4.5
        Assert.True(press.CrossedDragThreshold);

        // Even if released back near start, the threshold crossing stays latched and queues replay.
        var outcome = press.HandleRelease(pointerId: 1, leftButtonPressed: false,
            releaseScreen: new DipPoint(300, 400), isMouse: true);

        Assert.Equal(DeferredPressReleaseOutcome.QueueReplay, outcome);
        Assert.True(press.Released);
        Assert.Equal(new DipPoint(300, 400), press.ReleaseScreen);
        Assert.True(press.ReleaseIsMouse);
    }

    [Fact]
    public void ThirdPressDuringQueuedReleaseIsConsumedWithoutMutatingPendingReplay()
    {
        var press = CreateMemberPress(scale: 1.0);
        press.ObserveScreenPoint(new DipPoint(380, 420));
        Assert.Equal(DeferredPressReleaseOutcome.QueueReplay,
            press.HandleRelease(1, leftButtonPressed: false, new DipPoint(380, 420), isMouse: true));

        // 3rd press arrives (even with the same Windows mouse pointerId == 1).
        Assert.True(DeferredGesturePressState.ShouldConsumeCompetingPress(press));
        Assert.False(press.ObserveScreenPoint(new DipPoint(900, 900)));
        Assert.False(press.ObserveContentSample(new DipPoint(900, 900), 1500));

        // Left-pressed move from 3rd press is consumed without recording; hover move is not consumed.
        Assert.True(press.ShouldConsumePointerMove(pointerId: 1, leftButtonPressed: true, out var shouldRecord));
        Assert.False(shouldRecord);
        Assert.False(press.ShouldConsumePointerMove(pointerId: 1, leftButtonPressed: false, out _));

        // Release of 3rd press is swallowed without overwriting ReleaseScreen.
        Assert.Equal(DeferredPressReleaseOutcome.SwallowIgnoredPress,
            press.HandleRelease(pointerId: 1, leftButtonPressed: false, new DipPoint(900, 900), isMouse: true));
        Assert.Equal(new DipPoint(380, 420), press.ReleaseScreen);
        Assert.Equal(new DipPoint(380, 420), press.LatestScreen);
    }

    [Fact]
    public void PointerCaptureLossIgnoresQueuedReleaseButExplicitCancelDiscardsIt()
    {
        var press = CreateMemberPress(scale: 1.0);
        press.ObserveScreenPoint(new DipPoint(350, 400));

        // Before release: pointer-scoped capture loss cancels matching pointer only.
        Assert.False(press.ShouldCancel(pointerId: 2));
        Assert.True(press.ShouldCancel(pointerId: 1));
        Assert.True(press.ShouldCancel(pointerId: null));

        // After release queued: pointer capture was released intentionally, so pointer-scoped loss must NOT cancel.
        Assert.Equal(DeferredPressReleaseOutcome.QueueReplay,
            press.HandleRelease(1, leftButtonPressed: false, new DipPoint(350, 400), isMouse: true));
        Assert.False(press.ShouldCancel(pointerId: 1));

        // Explicit cancel (Esc, HideWall, modal, TerminateGesture) ALWAYS cancels.
        Assert.True(press.ShouldCancel(pointerId: null));
    }

    [Fact]
    public void ResumeSkipsMouseDownCheckForQueuedReleaseAndRequiresItForLiveDrag()
    {
        var live = CreateMemberPress(scale: 1.5);
        Assert.Equal(DeferredPressResumeOutcome.Cancel,
            live.EvaluateResume(ReadyContext(scale: 1.5, mouseDown: false, hasCursor: true)));
        Assert.Equal(DeferredPressResumeOutcome.Cancel,
            live.EvaluateResume(ReadyContext(scale: 1.5, mouseDown: true, hasCursor: false)));
        Assert.Equal(DeferredPressResumeOutcome.BeginLiveDrag,
            live.EvaluateResume(ReadyContext(scale: 1.5, mouseDown: true, hasCursor: true)));

        var queued = CreateMemberPress(scale: 1.5);
        queued.ObserveScreenPoint(new DipPoint(390, 460));
        Assert.Equal(DeferredPressReleaseOutcome.QueueReplay,
            queued.HandleRelease(1, leftButtonPressed: false, new DipPoint(390, 460), isMouse: true));

        // Mouse button is already up and cursor position is unnecessary for queued replay.
        Assert.Equal(DeferredPressResumeOutcome.ReplayDrop,
            queued.EvaluateResume(ReadyContext(scale: 1.5, mouseDown: false, hasCursor: false)));
    }

    [Fact]
    public void ResumeRejectsInvalidEnvironmentTargetMissingAndLockedGroup()
    {
        var member = CreateMemberPress(scale: 1.5);
        member.ObserveScreenPoint(new DipPoint(360, 400));
        member.HandleRelease(1, leftButtonPressed: false, new DipPoint(360, 400), isMouse: true);

        Assert.Equal(DeferredPressResumeOutcome.Cancel,
            member.EvaluateResume(ReadyContext() with { Modal = true }));
        Assert.Equal(DeferredPressResumeOutcome.Cancel,
            member.EvaluateResume(ReadyContext() with { Resizing = true }));
        Assert.Equal(DeferredPressResumeOutcome.Cancel,
            member.EvaluateResume(ReadyContext() with { HasDocument = false }));
        Assert.Equal(DeferredPressResumeOutcome.Cancel,
            member.EvaluateResume(ReadyContext() with { GestureIdle = false }));
        Assert.Equal(DeferredPressResumeOutcome.Cancel,
            member.EvaluateResume(ReadyContext() with { SecondaryGestureActive = true }));
        Assert.Equal(DeferredPressResumeOutcome.Cancel,
            member.EvaluateResume(ReadyContext() with { ViewBlocked = true }));
        Assert.Equal(DeferredPressResumeOutcome.Cancel,
            member.EvaluateResume(ReadyContext() with { WindowVisible = false }));
        Assert.Equal(DeferredPressResumeOutcome.Cancel,
            member.EvaluateResume(ReadyContext(scale: 1.25)));
        Assert.Equal(DeferredPressResumeOutcome.TargetMissing,
            member.EvaluateResume(ReadyContext(targetExists: false)));
        // Locked member drags still proceed to WallDropPlan so empty-footprint moves work and illegal targets report rejection.
        Assert.Equal(DeferredPressResumeOutcome.ReplayDrop,
            member.EvaluateResume(ReadyContext(layoutLocked: true)));

        var group = CreateGroupPress(scale: 1.0);
        group.ObserveScreenPoint(new DipPoint(250, 100));
        group.HandleRelease(1, leftButtonPressed: false, new DipPoint(250, 100), isMouse: true);
        Assert.Equal(DeferredPressResumeOutcome.LayoutLocked,
            group.EvaluateResume(ReadyContext(scale: 1.0, layoutLocked: true)));
    }

    [Fact]
    public void ComputeReplayPointsReanchorsToLatestBoundsAndScalesScreenDelta()
    {
        var press = CreateMemberPress(scale: 1.5);
        press.ObserveScreenPoint(new DipPoint(450, 475)); // +150 px = +100 DIP, +75 px = +50 DIP
        Assert.Equal(DeferredPressReleaseOutcome.QueueReplay,
            press.HandleRelease(1, leftButtonPressed: false, new DipPoint(450, 475), isMouse: true));

        // Suppose background save shifted the member's bounds to (156, 204).
        var latestBounds = new DipRect(156, 204, 100, 100);
        var replay = press.ComputeReplayPoints(latestBounds);

        // Start = latestBounds + grabOffset (20, 16) = (176, 220)
        Assert.Equal(new DipPoint(176, 220), replay.Start);
        // Drop = Start + (150, 75) / 1.5 = (276, 270)
        Assert.Equal(new DipPoint(276, 270), replay.Drop);
    }
}
