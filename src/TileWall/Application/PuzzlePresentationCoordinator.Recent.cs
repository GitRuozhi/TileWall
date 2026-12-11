using System.Diagnostics;
using TileWall.Core.Imaging;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Graphics;

namespace TileWall.ApplicationModel;

internal sealed partial class PuzzlePresentationCoordinator
{
    private sealed class RecentPresentation(RecentWallItem item, (int Width, int Height) pixels)
    {
        public WallMember Source = item.Source;
        public (int Width, int Height) Pixels { get; } = pixels;
        public (int Width, int Height) Cells { get; } = (item.Bounds.Width, item.Bounds.Height);
        public bool IsSeed { get; } = item.IsSeed;
        public string? SourceRevision { get; } = item.SourceRevision;
        public Dictionary<double, AutomaticDisplayVariant> AutomaticVariants = [];
        public PuzzleFrame? Frame;
        public PuzzleFrame? PreviousFrame;
        public string? Image;
        public string? SourceVersion;
        public PreparedAutomaticIconSeries? PreparedSeries;
        public CancellationTokenSource? Request;
        public bool Prepared;
        public MemberTransitionEffect RequestedEffect;
        public MemberTransitionEffect Effect;
        public long FlipStarted;
        public MemberTransition? Transition;
    }

    private readonly Dictionary<string, RecentPresentation> _recentFrames = new(StringComparer.Ordinal);
    private IReadOnlyList<RecentWallItem> _recentItems = [];
    private double _recentScale;

    internal event Action<string, MemberTransition>? RecentFrameChanged;

    internal MemberTransition? RecentTransitionFor(string id, double scale)
    {
        if (!_recentFrames.TryGetValue(id, out var recent) || recent.Transition is not { } transition) return null;
        var frame = AutomaticDisplayVariantFor(recent.AutomaticVariants, scale, transition.NextFrame);
        return ReferenceEquals(frame, transition.NextFrame) ? transition : transition with { NextFrame = frame };
    }

    internal void SetRecentFrameDemand(IReadOnlyList<RecentWallItem> items)
    {
        var scale = SharedDisplayScale;
        if (_disposed || _stopping || ReferenceEquals(items, _recentItems) && scale == _recentScale) return;
        _recentItems = items;
        _recentScale = scale;
        var retained = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var source = item.Source;
            var pixels = PixelSizeFor(item.Bounds.Width, item.Bounds.Height, scale);
            retained.Add(source.Id);
            if (!_recentFrames.TryGetValue(source.Id, out var previous))
            {
                _recentFrames.Add(source.Id, new(item, pixels));
                continue;
            }

            var previousSeries = previous.Source.Images.IconSeries;
            var series = source.Images.IconSeries;
            if (series is not null) previousSeries ??= previous.PreparedSeries?.Series;
            var sameBinding = previous.IsSeed == item.IsSeed &&
                previous.Source.ResourceOrigin == source.ResourceOrigin &&
                SameSource(previous.Source.Images with { IconSeries = previousSeries }, source.Images) &&
                (source.Images.Kind != MemberImageSourceKind.Automatic ||
                    previous.Source.TargetInput == source.TargetInput && previous.Source.Entry == source.Entry &&
                    previous.Source.SourceShortcutPath == source.SourceShortcutPath);
            var sameSource = sameBinding && previous.SourceRevision == item.SourceRevision;
            if (sameSource && previous.Pixels == pixels &&
                previous.Source.ImageDisplay.Mode == source.ImageDisplay.Mode &&
                previous.Source.ImageDisplay.CustomScale == source.ImageDisplay.CustomScale &&
                previous.Source.Visual.BackgroundMode == source.Visual.BackgroundMode &&
                previous.Source.Visual.BackgroundColor == source.Visual.BackgroundColor &&
                previous.Source.Visual.BackgroundTransparency == source.Visual.BackgroundTransparency &&
                SameRecentDisplayMedia(previousSeries, series, pixels, source.ImageDisplay))
            {
                previous.Source = source;
                if (series is not null) previous.PreparedSeries = null;
                continue;
            }

            previous.Request?.Cancel();
            var next = new RecentPresentation(item, pixels);
            if (sameBinding)
            {
                next.Frame = previous.Frame;
                next.Transition = new(null, next.Frame, MemberTransitionEffect.None, 1);
                if (sameSource && series is null) next.PreparedSeries = previous.PreparedSeries;
            }
            ClearAutomaticDisplayVariants(previous.AutomaticVariants);
            _recentFrames[source.Id] = next;
        }
        foreach (var id in _recentFrames.Keys.Where(id => !retained.Contains(id)).ToArray())
            if (_recentFrames.Remove(id, out var removed))
            {
                removed.Request?.Cancel();
                ClearAutomaticDisplayVariants(removed.AutomaticVariants);
            }
        UpdateAnimationClock();
        QueueCheck(false);
    }

    private static bool SameRecentDisplayMedia(AutomaticIconSeries? previous, AutomaticIconSeries? next,
        (int Width, int Height) pixels, MemberImageDisplay display)
    {
        if (ReferenceEquals(previous, next)) return true;
        if (previous is null || next is null) return false;
        var (width, height) = pixels;
        var oldFrame = previous.Frames[AutomaticIconSeriesRules.SelectForDisplay(previous, width, height, display)];
        var newFrame = next.Frames[AutomaticIconSeriesRules.SelectForDisplay(next, width, height, display)];
        return oldFrame.Media == newFrame.Media && oldFrame.Width == newFrame.Width && oldFrame.Height == newFrame.Height;
    }

    private void CheckRecentFrame(RecentPresentation recent, State? ordinary)
    {
        if (_stopping || !_preparationAllowed) return;
        var source = recent.Source;
        PuzzleFrame? heldGalleryFrame = null;
        if (source.Images.Kind == MemberImageSourceKind.Folder)
        {
            // Follow the ordinary coordinator's accepted gallery selection and
            // source revision. The projection never runs a carousel of its own.
            var ordinaryFrame = ordinary?.NextFrame ?? ordinary?.Frame;
            var image = recent.IsSeed ? source.Carousel?.CurrentImageId : ordinaryFrame?.CanonicalPath;
            if (!recent.IsSeed && ordinaryFrame?.Original is not null) heldGalleryFrame = ordinaryFrame;
            var version = heldGalleryFrame?.Original?.Sha256 ??
                (ordinaryFrame is not null && _frameKeys.TryGetValue(ordinaryFrame, out var key) ? key.SourceVersion : null);
            if (!StringComparer.OrdinalIgnoreCase.Equals(recent.Image, image) || recent.SourceVersion != version)
            {
                recent.Request?.Cancel();
                recent.Prepared = false;
                recent.Image = image;
                recent.SourceVersion = version;
                recent.RequestedEffect = ordinary is { Flipping: true } ? ordinary.Effect : MemberTransitionEffect.None;
            }
            if (image is null)
            {
                if (ordinary is { CurrentPrepared: true, NeedsInitial: false } || recent.IsSeed)
                    recent.PreviousFrame = recent.Frame = null;
                PublishRecentFrame(recent);
                return;
            }
        }
        else if (source.Images is { Kind: MemberImageSourceKind.Automatic, IconSeries: null } && !recent.IsSeed)
        {
            // Legacy locals adopt the ordinary member's prepared series and its
            // stable basis. The recent size selects its own native display plane.
            if (ordinary is null || !ordinary.CurrentPrepared) return;
            recent.PreparedSeries ??= ordinary.PreparedAutomaticSeries;
        }
        if (!recent.Prepared && recent.Request is null) TrackWork(PrepareRecentFrameAsync(recent, heldGalleryFrame));
        if (recent.Transition is null) PublishRecentFrame(recent);
        if (recent.Prepared && (_activeDisplayScales.Count > 1 && _visibleMembers.Contains(source.Id) ||
            recent.AutomaticVariants.Count != 0))
            RefreshAutomaticDisplayVariants(source, recent.PreparedSeries, recent.Frame, recent.AutomaticVariants,
                recent.Cells.Width, recent.Cells.Height, () =>
                {
                    if (recent.Transition is { } transition) RecentFrameChanged?.Invoke(source.Id, transition);
                });
    }

    private async Task PrepareRecentFrameAsync(RecentPresentation recent, PuzzleFrame? heldGalleryFrame)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        recent.Request = request;
        try
        {
            var source = recent.Source;
            var entry = source.Images.Kind == MemberImageSourceKind.Automatic
                ? ResolveEntryPath?.Invoke(source) ?? source.SourceShortcutPath ?? source.TargetInput : null;
            var result = heldGalleryFrame is null
                ? await _images.PrepareMemberDisplayFrameAsync(source, entry, recent.Pixels.Width,
                    recent.Pixels.Height, recent.Image, recent.PreparedSeries, request.Token)
                : await _images.ReloadHeldOriginalFrameAsync(source, heldGalleryFrame, recent.Pixels.Width,
                    recent.Pixels.Height, request.Token);
            if (request.IsCancellationRequested || _stopping ||
                !_recentFrames.TryGetValue(source.Id, out var current) || !ReferenceEquals(current, recent)) return;
            recent.Prepared = true;
            Trace($"PreparedRecent member={source.Id} status={result.Status} demand={recent.Pixels.Width}x{recent.Pixels.Height} " +
                $"media={result.Frame?.AutomaticDisplayMedia?.Sha256} diagnostic={result.Diagnostic}");
            if (result.Frame is null && result.Status != WallImageStatus.None &&
                result.Diagnostic != "Gallery.SourceMissing") return;
            if (recent.RequestedEffect != MemberTransitionEffect.None && CanAnimateRecent(source.Id) &&
                recent.Frame is { } previous && result.Frame is { } frame &&
                !StringComparer.OrdinalIgnoreCase.Equals(previous.CanonicalPath, frame.CanonicalPath))
            {
                // Preparation can outlast the ordinary view's flip. Use its
                // effect and start the projection's clock when both frames are ready.
                recent.PreviousFrame = previous;
                recent.Effect = recent.RequestedEffect;
                recent.FlipStarted = Stopwatch.GetTimestamp();
            }
            else recent.PreviousFrame = null;
            recent.RequestedEffect = MemberTransitionEffect.None;
            recent.Frame = result.Frame;
            PublishRecentFrame(recent);
            UpdateAnimationClock();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested) recent.Prepared = true;
            AppLog.Warn("RecentFrame", ex.GetType().Name);
        }
        finally
        {
            recent.Request = null;
            if (_preparationAllowed) QueueCheck(false);
        }
    }

    private bool CanAnimateRecent(string id) => _preparationAllowed && _animationsEnabled &&
        _gate == MemberCarouselGate.Ready && IsPresented(id);

    private void UpdateRecentTransitions()
    {
        foreach (var recent in _recentFrames.Values)
        {
            if (!CanAnimateRecent(recent.Source.Id)) recent.RequestedEffect = MemberTransitionEffect.None;
            if (recent.PreviousFrame is not null) PublishRecentFrame(recent);
        }
    }

    private void PublishRecentFrame(RecentPresentation recent)
    {
        var progress = 1d;
        if (recent.PreviousFrame is not null && CanAnimateRecent(recent.Source.Id))
            progress = Math.Clamp(Stopwatch.GetElapsedTime(recent.FlipStarted).TotalMilliseconds /
                PartitionTransitionTiming.PartitionDurationMilliseconds, 0, 1);
        if (progress >= 1) recent.PreviousFrame = null;
        var effect = recent.PreviousFrame is null ? MemberTransitionEffect.None : recent.Effect;
        var transition = new MemberTransition(recent.PreviousFrame, recent.Frame, effect, progress);
        if (transition == recent.Transition) return;
        recent.Transition = transition;
        RecentFrameChanged?.Invoke(recent.Source.Id, transition);
    }
}
