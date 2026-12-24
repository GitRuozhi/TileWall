using TileWall.Core.Imaging;

namespace TileWall.Core.Wall;

/// <summary>Resolution choice never changes a confirmed icon's source or presentation policy.</summary>
public static class AutomaticIconSeriesRules
{
    /// <summary>The displayed native plane is stable across snapshots and logical-size bookkeeping.</summary>
    public static bool SameSelectedFrame(AutomaticIconSeries? left, AutomaticIconSeries? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Identity != right.Identity ||
            left.Frames is null || right.Frames is null ||
            left.SelectedFrame < 0 || left.SelectedFrame >= left.Frames.Count ||
            right.SelectedFrame < 0 || right.SelectedFrame >= right.Frames.Count ||
            !SameNativeFrame(left.Frames[left.SelectedFrame], right.Frames[right.SelectedFrame]))
            return false;
        var leftHasLight = left.LightFrames is { Count: > 0 };
        var rightHasLight = right.LightFrames is { Count: > 0 };
        if (leftHasLight != rightHasLight) return false;
        if (!leftHasLight) return true;
        var leftIdx = left.LightSelectedFrame ?? 0;
        var rightIdx = right.LightSelectedFrame ?? 0;
        return leftIdx >= 0 && leftIdx < left.LightFrames!.Count &&
            rightIdx >= 0 && rightIdx < right.LightFrames!.Count &&
            SameNativeFrame(left.LightFrames[leftIdx], right.LightFrames[rightIdx]);
    }

    /// <summary>Full confirmed state equality, independent of the immutable collection instance.</summary>
    public static bool SameSeries(AutomaticIconSeries? left, AutomaticIconSeries? right)
    {
        if (ReferenceEquals(left, right)) return true;
        return left is not null && right is not null && left.Identity == right.Identity &&
            left.SelectedFrame == right.SelectedFrame && left.Columns == right.Columns && left.Rows == right.Rows &&
            left.Frames is not null && right.Frames is not null && SameNativeFrames(left.Frames, right.Frames) &&
            left.LightSelectedFrame == right.LightSelectedFrame &&
            ((left.LightFrames is null && right.LightFrames is null) ||
             (left.LightFrames is not null && right.LightFrames is not null &&
              SameNativeFrames(left.LightFrames, right.LightFrames)));
    }

    // Optional unknown metadata is retained by storage but does not change native pixels or geometry.
    private static bool SameNativeFrame(AutomaticIconFrame? left, AutomaticIconFrame? right) =>
        ReferenceEquals(left, right) || left is not null && right is not null &&
        left.Width == right.Width && left.Height == right.Height && left.Media == right.Media;

    private static bool SameNativeFrames(IReadOnlyList<AutomaticIconFrame> left, IReadOnlyList<AutomaticIconFrame> right)
    {
        if (left.Count != right.Count) return false;
        for (var index = 0; index < left.Count; index++)
            if (!SameNativeFrame(left[index], right[index])) return false;
        return true;
    }

    public static int SelectFrame(AutomaticIconSeries series, double width, double height)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (series.Frames is null || series.Frames.Count == 0 ||
            series.Frames.Any(frame => frame is null || frame.Width <= 0 || frame.Height <= 0))
            throw new ArgumentException("An automatic icon series needs valid native frames.", nameof(series));
        return SelectNativeFrame(series.Frames, width, height, static frame => (frame.Width, frame.Height));
    }

    /// <summary>Choose among admitted native frames; equal areas retain the source's tie order.</summary>
    public static int SelectNativeFrame<TFrame>(IReadOnlyList<TFrame> frames, double width, double height,
        Func<TFrame, (int Width, int Height)> nativeSize)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(nativeSize);
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        var sufficient = -1;
        var sufficientArea = long.MaxValue;
        var largest = -1;
        var largestArea = long.MinValue;
        for (var index = 0; index < frames.Count; index++)
        {
            var frame = nativeSize(frames[index]);
            var area = (long)frame.Width * frame.Height;
            if (area > largestArea) { largest = index; largestArea = area; }
            if (frame.Width < width || frame.Height < height) continue;
            if (area < sufficientArea) { sufficient = index; sufficientArea = area; }
        }
        return sufficient >= 0 ? sufficient : largest;
    }

    public static AutomaticIconSeries SelectForSize(AutomaticIconSeries series, int columns, int rows,
        double width, double height)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (columns <= 0 || rows <= 0) throw new ArgumentOutOfRangeException(nameof(columns));
        return series.Columns == columns && series.Rows == rows ? series : series with
        { Columns = columns, Rows = rows };
    }

    /// <summary>Choose a native frame for the requested fill-relative scale, with a 1:1 fallback.</summary>
    public static (AutomaticIconSeries Series, MemberImageDisplay Display) NewImageDefaults(
        AutomaticIconSeries series, int physicalWidth, int physicalHeight, int fitPercent = 100)
    {
        if (fitPercent is < 20 or > 200) throw new ArgumentOutOfRangeException(nameof(fitPercent));
        var scale = fitPercent / 100d;
        var display = new MemberImageDisplay
        {
            Mode = fitPercent == 100 ? ImageDisplayMode.Fill : ImageDisplayMode.Custom,
            CustomScale = scale,
        };
        var index = SelectFrame(series, physicalWidth, physicalHeight);
        if (fitPercent != 100)
        {
            // Use the actual fill geometry of each native frame, including non-square icons.
            var bestArea = long.MaxValue;
            var cover = -1;
            for (var candidate = 0; candidate < series.Frames.Count; candidate++)
            {
                var frame = series.Frames[candidate];
                var area = (long)frame.Width * frame.Height;
                if (area < bestArea && Covers(frame, display))
                {
                    cover = candidate;
                    bestArea = area;
                }
            }
            index = cover >= 0 ? cover : SelectFrame(series, double.MaxValue, double.MaxValue);
        }
        var selected = series.Frames[index];
        var sufficient = fitPercent == 100
            ? selected.Width >= physicalWidth && selected.Height >= physicalHeight
            : Covers(selected, display);

        bool Covers(AutomaticIconFrame frame, MemberImageDisplay sizing)
        {
            var demand = ImageDecodeSizing.DisplayDemand(frame.Width, frame.Height, physicalWidth, physicalHeight, sizing);
            return frame.Width >= demand.Width && frame.Height >= demand.Height;
        }
        return (series with { SelectedFrame = index },
            sufficient ? display : new MemberImageDisplay { Mode = ImageDisplayMode.Original });
    }

    /// <summary>
    /// Applies automatic edge-fit scaling while guaranteeing 1:1 native pixel sharpness:
    /// low-resolution sources fall back to Original 1:1, and partial headroom clamps to the
    /// highest 0.1-stepped scale covered without upscaling.
    /// </summary>
    public static (AutomaticIconSeries Series, MemberImageDisplay Display) ApplyEdgeFitDefaults(
        AutomaticIconSeries series, int physicalWidth, int physicalHeight, double? measuredEdgeFitScale)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (physicalWidth <= 0 || physicalHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(physicalWidth));

        var largestIndex = SelectFrame(series, double.MaxValue, double.MaxValue);
        var largest = series.Frames[largestIndex];
        var fillDemand = ImageDecodeSizing.DisplayDemand(largest.Width, largest.Height,
            physicalWidth, physicalHeight, new MemberImageDisplay());
        if (largest.Width < fillDemand.Width || largest.Height < fillDemand.Height)
            return NewImageDefaults(series, physicalWidth, physicalHeight, fitPercent: 100);

        if (measuredEdgeFitScale is not { } desired || !double.IsFinite(desired) || desired < 1.1)
            return NewImageDefaults(series, physicalWidth, physicalHeight, fitPercent: 100);

        var maxDesiredSteps = (int)Math.Floor(Math.Min(desired, MemberImageGeometry.MaximumCustomScale) * 10);
        var resolutionRatio = Math.Min((double)largest.Width / fillDemand.Width, (double)largest.Height / fillDemand.Height);
        var steps = Math.Min(maxDesiredSteps, Math.Max(10, (int)Math.Floor(resolutionRatio * 10) + 1));

        while (steps >= 11)
        {
            var candidateDisplay = new MemberImageDisplay
            {
                Mode = ImageDisplayMode.Custom,
                CustomScale = steps / 10d,
            };
            var demand = ImageDecodeSizing.DisplayDemand(largest.Width, largest.Height,
                physicalWidth, physicalHeight, candidateDisplay);
            if (largest.Width >= demand.Width && largest.Height >= demand.Height)
            {
                var bestArea = long.MaxValue;
                var selectedIndex = largestIndex;
                for (var candidate = 0; candidate < series.Frames.Count; candidate++)
                {
                    var frame = series.Frames[candidate];
                    var area = (long)frame.Width * frame.Height;
                    var frameDemand = ImageDecodeSizing.DisplayDemand(frame.Width, frame.Height,
                        physicalWidth, physicalHeight, candidateDisplay);
                    if (area < bestArea && frame.Width >= frameDemand.Width && frame.Height >= frameDemand.Height)
                    {
                        bestArea = area;
                        selectedIndex = candidate;
                    }
                }
                return (series with { SelectedFrame = selectedIndex }, candidateDisplay);
            }
            steps--;
        }

        return NewImageDefaults(series, physicalWidth, physicalHeight, fitPercent: 100);
    }

    public static int SelectFrame(IReadOnlyList<AutomaticIconFrame> frames, double width, double height)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (frames.Count == 0 || frames.Any(frame => frame is null || frame.Width <= 0 || frame.Height <= 0))
            throw new ArgumentException("An automatic icon series needs valid native frames.", nameof(frames));
        return SelectNativeFrame(frames, width, height, static frame => (frame.Width, frame.Height));
    }

    public static IReadOnlyList<AutomaticIconFrame> ActiveFrames(AutomaticIconSeries series, bool darkTheme = true) =>
        !darkTheme && series.LightFrames is { Count: > 0 } light ? light : series.Frames;

    public static int ActiveSelectedFrame(AutomaticIconSeries series, bool darkTheme = true) =>
        !darkTheme && series.LightFrames is { Count: > 0 }
            ? Math.Clamp(series.LightSelectedFrame ?? 0, 0, series.LightFrames.Count - 1)
            : series.SelectedFrame;

    /// <summary>Display resolution may change; the confirmed frame remains the geometry reference.</summary>
    public static int SelectForDisplay(AutomaticIconSeries series, int width, int height, MemberImageDisplay display,
        bool darkTheme = true)
    {
        ArgumentNullException.ThrowIfNull(series);
        return ImageDecodeSizing.ForSeries(series, width, height, display, darkTheme).FrameIndex;
    }
}
