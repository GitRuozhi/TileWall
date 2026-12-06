using TileWall.Shell.Interop;
using Windows.Graphics;
using Windows.UI;

namespace TileWall.Graphics;

internal sealed class MicaWallpaper
{
    private const int DecodeEdge = 384;
    private const int FrameEdge = 128;
    private const int SpanEdge = 256;
    private const double BlurSigma = 9;
    private readonly ImageFrameDecoder _decoder = new();
    private readonly SemaphoreSlim _prepareSlots = new(2, 2);
    private readonly object _sourceLock = new();
    private readonly Dictionary<FileVersion, PreparedSource> _activeSources = [];
    private PreparedSource? _recentSource;
    private long _sourceSession;

    internal sealed record Frame(DecodedImageFrame Image, RectInt32 Bounds)
    {
        internal FrameIdentity Identity { get; init; }
    }

    internal readonly record struct FrameIdentity(string MonitorId, RectInt32 Bounds, RectInt32? SpanBounds,
        uint ColorRef, DesktopWallpaperPosition? Position, bool Dark, FileVersion? File);

    internal readonly record struct FileVersion(string Path, long Bytes, DateTime LastWriteUtc);

    private readonly record struct SpanRecipe(RectInt32 Bounds, uint Color, bool Dark);

    private sealed class PreparedSource(FileVersion version)
    {
        internal FileVersion Version { get; } = version;
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal int Users;
        internal bool Decoded;
        internal DecodedImageFrame? Image;
        internal (SpanRecipe Recipe, DecodedImageFrame Image)? Span;
    }

    internal void ReleaseSharedSource()
    {
        lock (_sourceLock)
        {
            _sourceSession++;
            _recentSource = null;
        }
    }

    internal Task<Frame?> ReadAsync(RectInt32 target, bool dark, Frame? previous, bool shareUntilReveal, CancellationToken token) =>
        Task.Run(async () =>
        {
            await _prepareSlots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var frame = await ReadCoreAsync(target, dark, previous, shareUntilReveal, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (BackdropTrace.Enabled)
                    BackdropTrace.Write($"MicaWallpaper screen={target.X},{target.Y},{target.Width},{target.Height} " +
                        $"result={(frame is null ? "unavailable" : ReferenceEquals(frame, previous) ? "reused" : "prepared")}");
                return frame;
            }
            finally { _prepareSlots.Release(); }
        }, token);

    private async Task<Frame?> ReadCoreAsync(RectInt32 target, bool dark, Frame? previous, bool shareUntilReveal,
        CancellationToken token)
    {
        var desktop = DesktopWallpaper.Read(target, token);
        token.ThrowIfCancellationRequested();
        if (desktop is null) return null;

        var picture = desktop.ImagePath.Length > 0;
        var position = picture ? desktop.Position : null;
        var spanBounds = picture ? desktop.SpanBounds : null;
        FileVersion? file = null;
        if (picture)
        {
            if (position is null || (position == DesktopWallpaperPosition.Span && spanBounds is null)) return null;
            file = ReadVersion(desktop.ImagePath);
            if (file is null) return null;
        }

        var identity = new FrameIdentity(desktop.MonitorId, target, spanBounds, desktop.ColorRef, position, dark, file);
        if (previous?.Identity == identity) return previous;

        if (file is not { } version)
            return new(Solid(desktop.ColorRef, dark), target) { Identity = identity };

        SpanRecipe? span = spanBounds is { } bounds ? new(bounds, desktop.ColorRef, dark) : null;
        var prepared = await PrepareSourceAsync(version, span, shareUntilReveal, token).ConfigureAwait(false);
        if (prepared is null) return null;

        DecodedImageFrame image;
        if (span is { } recipe)
        {
            var desktopBounds = recipe.Bounds;
            var placement = new ImagePlacement(desktopBounds.X, desktopBounds.Y, desktopBounds.Width, desktopBounds.Height, false);
            image = target.Equals(desktopBounds) ? prepared : Sample(prepared, target, placement, FrameEdge, desktop.ColorRef, token);
        }
        else
        {
            image = Render(prepared, target, position!.Value, desktop.ColorRef, dark, FrameEdge, token);
        }

        token.ThrowIfCancellationRequested();
        // The file may have changed while this screen was waiting for another screen's preparation.
        if (ReadVersion(version.Path) != version) return null;
        return new(image, target) { Identity = identity };
    }

    private async Task<DecodedImageFrame?> PrepareSourceAsync(FileVersion version, SpanRecipe? span, bool shareUntilReveal,
        CancellationToken token)
    {
        PreparedSource source;
        long session;
        lock (_sourceLock)
        {
            session = _sourceSession;
            if (!_activeSources.TryGetValue(version, out source!))
            {
                source = _recentSource is { } recent && recent.Version == version ? recent : new(version);
                _activeSources.Add(version, source);
            }
            source.Users++;
        }

        try
        {
            await source.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!source.Decoded)
                {
                    source.Image = await DecodeAsync(version, token).ConfigureAwait(false);
                    source.Decoded = true;
                }
                if (source.Image is not { } wallpaper) return null;

                // The reveal can request the remaining screens after the target is shown.
                if (shareUntilReveal)
                {
                    lock (_sourceLock)
                        if (session == _sourceSession) _recentSource = source;
                }
                if (span is not { } recipe) return wallpaper;
                if (source.Span is { } cached && cached.Recipe == recipe) return cached.Image;

                // Blur in virtual-desktop coordinates so screens share the gradient at their edges.
                var image = Render(wallpaper, recipe.Bounds, DesktopWallpaperPosition.Span,
                    recipe.Color, recipe.Dark, SpanEdge, token);
                source.Span = (recipe, image);
                return image;
            }
            finally { source.Gate.Release(); }
        }
        finally
        {
            lock (_sourceLock)
                if (--source.Users == 0) _activeSources.Remove(version);
        }
    }

    private async Task<DecodedImageFrame?> DecodeAsync(FileVersion version, CancellationToken token)
    {
        var fast = ImageFrameDecoder.TryDecodeSmallJpeg(version.Path, version.Bytes, version.LastWriteUtc, DecodeEdge, token);
        token.ThrowIfCancellationRequested();
        if (BackdropTrace.Enabled)
            BackdropTrace.Write($"MicaWallpaper decode={(fast is null ? "winrt" : "jpeg-small")} bytes={version.Bytes}");
        if (fast is not null) return fast;

        var result = await _decoder.DecodePuzzlePairAsync(version.Path, DecodeEdge, DecodeEdge, token,
            sharpMaxEdge: DecodeEdge, needsBlur: false).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var frame = result.Pair?.Sharp;
        return frame is not null && frame.SourceBytes == version.Bytes && frame.LastWriteUtc == version.LastWriteUtc
            ? frame : null;
    }

    private static FileVersion? ReadVersion(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path)) return null;
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0 ? new(info.FullName, info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static DecodedImageFrame Render(DecodedImageFrame source, RectInt32 bounds,
        DesktopWallpaperPosition position, uint color, bool dark, int maximumEdge, CancellationToken token)
    {
        var placement = Place(position, bounds, source.SourceWidth, source.SourceHeight);
        var placed = Sample(source, bounds, placement, maximumEdge, color, token);
        var sigma = Math.Max(1, BlurSigma * Math.Max(placed.Width, placed.Height) / FrameEdge);
        var blurred = LowResolutionBlur.ApplySigma(placed, sigma, sigma);
        token.ThrowIfCancellationRequested();
        return blurred with { BgraPremultiplied = Compose(blurred.BgraPremultiplied, dark) };
    }

    private static DecodedImageFrame Solid(uint color, bool dark) => new(string.Empty, 0, DateTime.MinValue, 1, 1, 1, 1,
        Compose(new byte[] { (byte)(color >> 16), (byte)(color >> 8), (byte)color, 255 }, dark));

    private static byte[] Compose(ReadOnlyMemory<byte> wallpaper, bool dark)
    {
        var tint = dark ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 243, 243, 243);
        const double luminosityOpacity = 1;
        var tintOpacity = dark ? .80 : .50;
        return BackdropColorBlend.Apply(wallpaper, tint, luminosityOpacity, tintOpacity);
    }

    internal readonly record struct ImagePlacement(double X, double Y, double Width, double Height, bool Tile);

    internal static ImagePlacement Place(DesktopWallpaperPosition position, RectInt32 bounds, int imageWidth, int imageHeight)
    {
        if (position == DesktopWallpaperPosition.Tile)
            return new(0, 0, imageWidth, imageHeight, true); // Windows tiles from the primary screen origin.
        if (position == DesktopWallpaperPosition.Stretch)
            return new(bounds.X, bounds.Y, bounds.Width, bounds.Height, false);

        var scaleX = (double)bounds.Width / imageWidth;
        var scaleY = (double)bounds.Height / imageHeight;
        var scale = position switch
        {
            DesktopWallpaperPosition.Center => 1,
            DesktopWallpaperPosition.Fit => Math.Min(scaleX, scaleY),
            DesktopWallpaperPosition.Fill or DesktopWallpaperPosition.Span => Math.Max(scaleX, scaleY),
            _ => throw new ArgumentOutOfRangeException(nameof(position)),
        };
        var width = imageWidth * scale;
        var height = imageHeight * scale;
        return new(bounds.X + (bounds.Width - width) / 2, bounds.Y + (bounds.Height - height) / 2, width, height, false);
    }

    private static DecodedImageFrame Sample(DecodedImageFrame source, RectInt32 bounds, ImagePlacement placement,
        int maximumEdge, uint color, CancellationToken token)
    {
        var scale = Math.Min(1, (double)maximumEdge / Math.Max(bounds.Width, bounds.Height));
        var width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
        var height = Math.Max(1, (int)Math.Round(bounds.Height * scale));
        var columns = SampleAxis(width, source.Width, bounds.X, bounds.Width, placement.X, placement.Width, placement.Tile);
        var rows = SampleAxis(height, source.Height, bounds.Y, bounds.Height, placement.Y, placement.Height, placement.Tile);
        var pixels = new byte[width * height * 4];
        var input = source.BgraPremultiplied.Span;
        var background = new byte[] { (byte)(color >> 16), (byte)(color >> 8), (byte)color };

        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[y];
            for (var x = 0; x < width; x++)
            {
                var index = (y * width + x) * 4;
                var column = columns[x];
                if (row.Inside && column.Inside)
                {
                    var topLeft = (row.Start * source.Width + column.Start) * 4;
                    var topRight = (row.Start * source.Width + column.End) * 4;
                    var bottomLeft = (row.End * source.Width + column.Start) * 4;
                    var bottomRight = (row.End * source.Width + column.End) * 4;
                    var uncovered = 1 - Channel(input, 3) / 255;
                    for (var channel = 0; channel < 3; channel++)
                        pixels[index + channel] = (byte)Math.Clamp(
                            Math.Round(Channel(input, channel) + background[channel] * uncovered), 0, 255);

                    double Channel(ReadOnlySpan<byte> samples, int channel)
                    {
                        var top = Lerp(samples[topLeft + channel], samples[topRight + channel], column.Fraction);
                        var bottom = Lerp(samples[bottomLeft + channel], samples[bottomRight + channel], column.Fraction);
                        return Lerp(top, bottom, row.Fraction);
                    }
                }
                else
                {
                    background.CopyTo(pixels, index);
                }
                pixels[index + 3] = 255;
            }
        }

        return source with { SourcePath = string.Empty, Width = width, Height = height, BgraPremultiplied = pixels };
    }

    private readonly record struct AxisSample(int Start, int End, double Fraction, bool Inside);

    private static AxisSample[] SampleAxis(int length, int sourceLength, int boundsStart, int boundsLength,
        double imageStart, double imageLength, bool tile)
    {
        var samples = new AxisSample[length];
        var step = (double)boundsLength / length;
        for (var index = 0; index < length; index++)
        {
            var fraction = (boundsStart + (index + .5) * step - imageStart) / imageLength;
            if (tile) fraction -= Math.Floor(fraction);
            if (fraction is < 0 or >= 1) continue;

            var position = fraction * sourceLength - .5;
            var start = (int)Math.Floor(position);
            var end = start + 1;
            samples[index] = new(start < 0 ? (tile ? sourceLength - 1 : 0) : start,
                end >= sourceLength ? (tile ? 0 : sourceLength - 1) : end, position - start, true);
        }
        return samples;
    }

    private static double Lerp(double start, double end, double fraction) => start + (end - start) * fraction;
}
