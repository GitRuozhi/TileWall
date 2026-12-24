using TileWall.Core.Grid;

namespace TileWall.Core.Wall;

internal enum DeferredPressReleaseOutcome
{
    Ignore,
    LaunchClick,
    QueueReplay,
    SwallowIgnoredPress,
}

internal enum DeferredPressResumeOutcome
{
    Cancel,
    LayoutLocked,
    TargetMissing,
    BeginLiveDrag,
    ReplayDrop,
}

internal readonly record struct DeferredPressResumeContext(
    bool Modal,
    bool Resizing,
    bool HasDocument,
    bool GestureIdle,
    bool SecondaryGestureActive,
    bool ViewBlocked,
    bool WindowVisible,
    double Scale,
    bool LayoutLocked,
    bool TargetExists,
    bool MouseButtonDown,
    bool HasCursorPosition);

internal readonly record struct DeferredPressReplayPoints(DipPoint Start, DipPoint Drop);

/// <summary>Pure state transitions and coordinate math for a mouse press deferred across a background save.</summary>
internal sealed class DeferredGesturePressState
{
    public const double MouseDragThresholdDip = 3;

    public DeferredGesturePressState(
        uint pointerId,
        string? memberId,
        string? groupId,
        DipPoint screenStart,
        DipPoint contentStart,
        DipPoint grabOffset,
        ulong pressTimestamp,
        double scale)
    {
        PointerId = pointerId;
        MemberId = memberId;
        GroupId = groupId;
        ScreenStart = screenStart;
        LatestScreen = screenStart;
        FurthestScreen = screenStart;
        ContentStart = contentStart;
        GrabOffset = grabOffset;
        PressTimestamp = pressTimestamp;
        Scale = scale;
    }

    public uint PointerId { get; }
    public string? MemberId { get; }
    public string? GroupId { get; }
    public DipPoint ScreenStart { get; }
    public DipPoint LatestScreen { get; private set; }
    public DipPoint FurthestScreen { get; private set; }
    public DipPoint ContentStart { get; }
    public DipPoint GrabOffset { get; }
    public ulong PressTimestamp { get; }
    public double Scale { get; }

    public bool Released { get; private set; }
    public DipPoint ReleaseScreen { get; private set; }
    public bool ReleaseIsMouse { get; private set; }

    public bool CrossedDragThreshold =>
        ManhattanDistance(FurthestScreen, ScreenStart) >= MouseDragThresholdDip * Scale;

    public static double ManhattanDistance(DipPoint left, DipPoint right) =>
        Math.Abs(left.X - right.X) + Math.Abs(left.Y - right.Y);

    public bool ObserveScreenPoint(DipPoint point)
    {
        if (Released) return false;
        LatestScreen = point;
        if (ManhattanDistance(point, ScreenStart) > ManhattanDistance(FurthestScreen, ScreenStart))
            FurthestScreen = point;
        return true;
    }

    public bool ObserveContentSample(DipPoint samplePosition, ulong sampleTimestamp)
    {
        if (Released || sampleTimestamp < PressTimestamp) return false;
        return ObserveScreenPoint(new DipPoint(
            ScreenStart.X + (samplePosition.X - ContentStart.X) * Scale,
            ScreenStart.Y + (samplePosition.Y - ContentStart.Y) * Scale));
    }

    /// <summary>A press arriving while a deferred press is already pending must be consumed without overwriting it.</summary>
    public static bool ShouldConsumeCompetingPress(DeferredGesturePressState? active) => active is not null;

    /// <summary>Tracks active drag moves and consumes left-pressed moves from an ignored competing press after release.</summary>
    public bool ShouldConsumePointerMove(uint pointerId, bool leftButtonPressed, out bool shouldRecord)
    {
        shouldRecord = false;
        if (!leftButtonPressed) return false;
        if (Released) return true;
        if (PointerId != pointerId) return false;
        shouldRecord = true;
        return true;
    }

    public DeferredPressReleaseOutcome HandleRelease(uint pointerId, bool leftButtonPressed,
        DipPoint? releaseScreen, bool isMouse)
    {
        if (leftButtonPressed) return DeferredPressReleaseOutcome.Ignore;
        if (Released) return DeferredPressReleaseOutcome.SwallowIgnoredPress;
        if (PointerId != pointerId) return DeferredPressReleaseOutcome.Ignore;
        if (releaseScreen is { } point) ObserveScreenPoint(point);
        if (!CrossedDragThreshold) return DeferredPressReleaseOutcome.LaunchClick;
        Released = true;
        ReleaseScreen = LatestScreen;
        ReleaseIsMouse = isMouse;
        return DeferredPressReleaseOutcome.QueueReplay;
    }

    /// <summary>Explicit cancels (Esc/hide/modal/terminate) always cancel; pointer-scoped loss ignores queued releases.</summary>
    public bool ShouldCancel(uint? pointerId)
    {
        if (pointerId is null) return true;
        return !Released && PointerId == pointerId.Value;
    }

    public DeferredPressResumeOutcome EvaluateResume(in DeferredPressResumeContext context)
    {
        if (context.Modal || context.Resizing || !context.HasDocument || !context.GestureIdle ||
            context.SecondaryGestureActive || context.ViewBlocked || !context.WindowVisible ||
            context.Scale != Scale)
            return DeferredPressResumeOutcome.Cancel;

        if (!Released && (!context.MouseButtonDown || !context.HasCursorPosition))
            return DeferredPressResumeOutcome.Cancel;

        if (!context.TargetExists)
            return DeferredPressResumeOutcome.TargetMissing;

        if (GroupId is not null && context.LayoutLocked)
            return DeferredPressResumeOutcome.LayoutLocked;

        return Released ? DeferredPressResumeOutcome.ReplayDrop : DeferredPressResumeOutcome.BeginLiveDrag;
    }

    public DipPoint AnchorFromBounds(DipRect bounds) =>
        new(bounds.X + GrabOffset.X, bounds.Y + GrabOffset.Y);

    public DipPoint TranslateFromScreen(DipPoint anchor, DipPoint screenPoint) =>
        new(anchor.X + (screenPoint.X - ScreenStart.X) / Scale,
            anchor.Y + (screenPoint.Y - ScreenStart.Y) / Scale);

    public DeferredPressReplayPoints ComputeReplayPoints(DipRect latestBounds)
    {
        var start = AnchorFromBounds(latestBounds);
        var drop = TranslateFromScreen(start, ReleaseScreen);
        return new(start, drop);
    }
}
