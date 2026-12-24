using System.Runtime.InteropServices;
using TileWall.Core.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace TileWall.Graphics;

public enum ImageDecodeStatus { Success, MissingFile, UnsupportedFormat, SourceTooLarge, InvalidImage, Cancelled, SourceChanged }

public sealed record DecodedImageFrame(
    string SourcePath,
    long SourceBytes,
    DateTime LastWriteUtc,
    int SourceWidth,
    int SourceHeight,
    int Width,
    int Height,
    ReadOnlyMemory<byte> BgraPremultiplied);

public sealed record ImageDecodeResult(ImageDecodeStatus Status, DecodedImageFrame? Frame, string? ErrorType = null);
public sealed record PuzzleDecodedPair(DecodedImageFrame Sharp, DecodedImageFrame? BlurSource);
public sealed record PuzzleDecodeResult(ImageDecodeStatus Status, PuzzleDecodedPair? Pair, string? ErrorType = null);

/// <summary>Orientation-correct WIC decode. Safe to call away from the XAML UI thread.</summary>
public sealed partial class ImageFrameDecoder
{
    private static long _decodedPlaneCount;
    internal static long DecodedPlaneCount => Interlocked.Read(ref _decodedPlaneCount);
    private const int MaxDecodedEdge = int.MaxValue;
    /// <summary>Discover format support through WIC itself, including installed codecs and extensionless files.</summary>
    public async Task<bool> ProbeAsync(string path, CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 1) return false;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await ProbeStreamAsync(file, path, info.Length, info.LastWriteTimeUtc, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        // Read failures are different from a readable non-image. The candidate
        // service reports them as Invalid so target inference cannot accept them
        // as an authoritative empty source/Automatic tile.
        catch (Exception ex) when (ex is COMException or
            ArgumentException or OverflowException or InvalidOperationException) { return false; }
    }

    internal static async Task<bool> ProbeStreamAsync(Stream file, string path, long fileBytes, DateTime lastWriteUtc,
        CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (fileBytes < 1) return false;
            using var stream = new BorrowedReadStream(file).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);
            var frame = await SelectSourceFrameAsync(decoder, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (frame.PixelWidth == 0 || frame.PixelHeight == 0) return false;
            // A valid header alone is not a usable gallery candidate. Decode a sample
            // before counting this file toward the shared image list.
            return await DecodePlaneAsync(frame, path, fileBytes, lastWriteUtc,
                checked((int)frame.PixelWidth), checked((int)frame.PixelHeight),
                checked((int)frame.OrientedPixelWidth), checked((int)frame.OrientedPixelHeight),
                1, 1, ct, maxEdge: 1) is not null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is COMException or
            ArgumentException or OverflowException or InvalidOperationException) { return false; }
    }

    /// <summary>Decode both complete image planes from one open file and one decoder.</summary>
    public Task<PuzzleDecodeResult> DecodePuzzlePairAsync(
        string? sourcePath, int requiredWidthPx, int requiredHeightPx,
        CancellationToken cancellationToken = default, bool preserveSourceResolution = false,
        int sharpMaxEdge = MaxDecodedEdge, int blurMaxEdge = MaxDecodedEdge, bool needsBlur = true) =>
        DecodeDisplayPairAsync(sourcePath, requiredWidthPx, requiredHeightPx, cancellationToken,
            preserveSourceResolution, sharpMaxEdge, blurMaxEdge, needsBlur, null);

    internal async Task<PuzzleDecodeResult> DecodeDisplayPairAsync(
        string? sourcePath, int requiredWidthPx, int requiredHeightPx,
        CancellationToken cancellationToken = default, bool preserveSourceResolution = false,
        int sharpMaxEdge = MaxDecodedEdge, int blurMaxEdge = MaxDecodedEdge, bool needsBlur = true,
        MemberImageDisplay? display = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return new(ImageDecodeStatus.MissingFile, null);
        if (requiredWidthPx <= 0 || requiredHeightPx <= 0)
            throw new ArgumentOutOfRangeException(nameof(requiredWidthPx));
        if (sharpMaxEdge < 1 || blurMaxEdge < 1)
            throw new ArgumentOutOfRangeException(nameof(sharpMaxEdge));

        string path;
        try { path = Path.GetFullPath(sourcePath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return new(ImageDecodeStatus.MissingFile, null, ex.GetType().Name); }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            if (!info.Exists)
                return new(ImageDecodeStatus.MissingFile, null);
            if (info.Length < 1)
                return new(ImageDecodeStatus.SourceTooLarge, null);
            var fileBytes = info.Length;
            var lastWriteUtc = info.LastWriteTimeUtc;

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = file.AsRandomAccessStream();
            var result = await DecodeDisplayPlanesAsync(stream, path, fileBytes, lastWriteUtc, requiredWidthPx,
                requiredHeightPx, preserveSourceResolution, sharpMaxEdge, blurMaxEdge, needsBlur, display,
                cancellationToken).ConfigureAwait(false);
            if (result.Pair is null) return result;

            info.Refresh();
            if (!info.Exists || info.Length != fileBytes || info.LastWriteTimeUtc != lastWriteUtc)
                return new(ImageDecodeStatus.SourceChanged, null);
            return result;
        }
        catch (OperationCanceledException)
        {
            return new(ImageDecodeStatus.Cancelled, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or
            ArgumentException or OverflowException or InvalidOperationException)
        {
            return new(ImageDecodeStatus.InvalidImage, null, ex.GetType().Name);
        }
    }

    internal static async Task<PuzzleDecodeResult> DecodeFrozenDisplayPairAsync(Stream original, string identity,
        int width, int height, double outputScale, int sharpMaxEdge, int blurMaxEdge, bool needsBlur, MemberImageDisplay? display,
        CancellationToken token, DateTime lastWriteUtc = default, bool preserveSourceResolution = false)
    {
        // The caller owns the protected original across verification and decoding.
        using var stream = new BorrowedReadStream(original).AsRandomAccessStream();
        return await DecodeDisplayPlanesAsync(stream, identity, original.Length, lastWriteUtc, width, height,
            preserveSourceResolution, sharpMaxEdge, blurMaxEdge, needsBlur, display, token, outputScale).ConfigureAwait(false);
    }

    private static async Task<PuzzleDecodeResult> DecodeDisplayPlanesAsync(IRandomAccessStream stream, string identity,
        long fileBytes, DateTime lastWriteUtc, int width, int height, bool preserveSourceResolution,
        int sharpMaxEdge, int blurMaxEdge, bool needsBlur, MemberImageDisplay? display, CancellationToken token, double outputScale = 1)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
        var source = await SelectSourceFrameAsync(decoder, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var rawWidth = checked((int)source.PixelWidth);
        var rawHeight = checked((int)source.PixelHeight);
        var orientedWidth = checked((int)source.OrientedPixelWidth);
        var orientedHeight = checked((int)source.OrientedPixelHeight);
        if (rawWidth <= 0 || rawHeight <= 0 || (long)orientedWidth * orientedHeight != (long)rawWidth * rawHeight)
            return new(ImageDecodeStatus.SourceTooLarge, null);

        var sharpSize = display is null ? (width, height) :
            ImageDecodeSizing.ForDisplay(orientedWidth, orientedHeight, width, height, display);
        var sharp = await DecodePlaneAsync(source, identity, fileBytes, lastWriteUtc,
            rawWidth, rawHeight, orientedWidth, orientedHeight,
            preserveSourceResolution ? orientedWidth : (int)Math.Ceiling(sharpSize.Item1 * outputScale),
            preserveSourceResolution ? orientedHeight : (int)Math.Ceiling(sharpSize.Item2 * outputScale),
            token, sharpMaxEdge).ConfigureAwait(false);
        if (sharp is null) return new(ImageDecodeStatus.InvalidImage, null, "UnexpectedPixelCount");
        DecodedImageFrame? blur = null;
        if (needsBlur)
        {
            var effectiveBlurEdge = Math.Min(blurMaxEdge, 192);
            var blurTarget = ImageDecodeSizing.Calculate(rawWidth, rawHeight, orientedWidth, orientedHeight,
                effectiveBlurEdge, effectiveBlurEdge, effectiveBlurEdge);
            if (sharp.Width >= blurTarget.Width && sharp.Height >= blurTarget.Height)
            {
                blur = sharp.Width == blurTarget.Width && sharp.Height == blurTarget.Height
                    ? sharp
                    : ResizePixels(sharp, blurTarget.Width, blurTarget.Height, token);
            }
            else
            {
                blur = await DecodePlaneAsync(source, identity, fileBytes, lastWriteUtc,
                    rawWidth, rawHeight, orientedWidth, orientedHeight, blurTarget, token).ConfigureAwait(false);
            }
        }
        return needsBlur && blur is null ? new(ImageDecodeStatus.InvalidImage, null, "UnexpectedPixelCount")
            : new(ImageDecodeStatus.Success, new PuzzleDecodedPair(sharp, blur));
    }

    private sealed class BorrowedReadStream(Stream original) : Stream
    {
        public override bool CanRead => original.CanRead;
        public override bool CanSeek => original.CanSeek;
        public override bool CanWrite => false;
        public override long Length => original.Length;
        public override long Position { get => original.Position; set => original.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => original.Seek(offset, origin);
        public override int Read(byte[] buffer, int offset, int count) => original.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            original.ReadAsync(buffer, offset, count, token);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task<BitmapFrame> SelectSourceFrameAsync(BitmapDecoder decoder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // WIC's default ICO frame can be 16px even when a native 256px image
        // exists. Size alternatives are specific to ICO; GIF/TIFF retain their
        // first-frame behavior. Content and thumbnail use one stable source plane.
        if (decoder.DecoderInformation.CodecId != BitmapDecoder.IcoDecoderId)
            return await decoder.GetFrameAsync(0).AsTask(ct).ConfigureAwait(false);
        // ICO stores its frame count in a 16-bit directory field. This is a
        // format validation, not a TileWall frame-count quota.
        if (decoder.FrameCount is < 1 or > ushort.MaxValue)
            throw new InvalidOperationException("ICO frame count is outside its native representation.");
        BitmapFrame? best = null;
        long bestArea = 0;
        for (uint index = 0; index < decoder.FrameCount; index++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var candidate = await decoder.GetFrameAsync(index).AsTask(ct).ConfigureAwait(false);
                // ICO's byte-sized dimensions encode 256 as zero.
                if (candidate.PixelWidth is < 1 or > 256 || candidate.PixelHeight is < 1 or > 256) continue;
                var area = (long)candidate.PixelWidth * candidate.PixelHeight;
                if (area <= bestArea) continue;
                best = candidate;
                bestArea = area;
            }
            catch (COMException) { /* One unreadable size alternative does not hide the others. */ }
        }
        return best ?? throw new InvalidOperationException("ICO has no usable image frame.");
    }

    private static Task<DecodedImageFrame?> DecodePlaneAsync(
        BitmapFrame decoder, string path, long fileBytes, DateTime lastWriteUtc,
        int rawWidth, int rawHeight, int orientedWidth, int orientedHeight,
        int requiredWidthPx, int requiredHeightPx, CancellationToken ct, int maxEdge = MaxDecodedEdge) =>
        DecodePlaneAsync(decoder, path, fileBytes, lastWriteUtc, rawWidth, rawHeight, orientedWidth, orientedHeight,
            ImageDecodeSizing.Calculate(rawWidth, rawHeight, orientedWidth, orientedHeight,
                requiredWidthPx, requiredHeightPx, maxEdge), ct);

    private static async Task<DecodedImageFrame?> DecodePlaneAsync(
        BitmapFrame decoder, string path, long fileBytes, DateTime lastWriteUtc,
        int rawWidth, int rawHeight, int orientedWidth, int orientedHeight,
        ImageDecodeDimensions dimensions, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var transform = dimensions.ScaledRawWidth != rawWidth || dimensions.ScaledRawHeight != rawHeight
            ? new BitmapTransform
            {
                ScaledWidth = (uint)dimensions.ScaledRawWidth,
                ScaledHeight = (uint)dimensions.ScaledRawHeight,
                InterpolationMode = BitmapInterpolationMode.Fant,
            }
            : new BitmapTransform();
        Interlocked.Increment(ref _decodedPlaneCount);
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var pixels = pixelData.DetachPixelData();
        long expectedByteCount;
        try { expectedByteCount = checked((long)dimensions.Width * dimensions.Height * 4); }
        catch (OverflowException) { return null; }
        return pixels.LongLength == expectedByteCount
            ? new(path, fileBytes, lastWriteUtc, orientedWidth, orientedHeight,
                dimensions.Width, dimensions.Height, pixels)
            : null;
    }

    /// <summary>Decode a verified package thumbnail without writing a temporary file.</summary>
    internal Task<ImageDecodeResult> DecodePackageThumbnailAsync(byte[] bytes, string identity,
        int edge, CancellationToken token)
    {
        if (edge < 1) throw new ArgumentOutOfRangeException(nameof(edge));
        return DecodePackageFrameCoreAsync(bytes, identity, edge, edge, edge, token);
    }

    internal Task<ImageDecodeResult> DecodePackageFrameAsync(byte[] bytes, string identity,
        int width, int height, CancellationToken token, int maximumEdge = MaxDecodedEdge) => DecodePackageFrameCoreAsync(bytes, identity,
            width, height, maximumEdge, token);

    internal Task<ImageDecodeResult> DecodePackageDisplayFrameAsync(byte[] bytes, string identity,
        int width, int height, MemberImageDisplay display, CancellationToken token) =>
        DecodePackageFrameCoreAsync(bytes, identity, width, height, MaxDecodedEdge, token, display);

    private static async Task<ImageDecodeResult> DecodePackageFrameCoreAsync(byte[] bytes, string identity,
        int requiredWidth, int requiredHeight, int maximumEdge, CancellationToken token, MemberImageDisplay? display = null)
    {
        if (bytes.LongLength < 1) return new(ImageDecodeStatus.SourceTooLarge, null);
        if (requiredWidth < 1 || requiredHeight < 1)
            throw new ArgumentOutOfRangeException(nameof(requiredWidth));
        if (maximumEdge < 1) throw new ArgumentOutOfRangeException(nameof(maximumEdge));
        token.ThrowIfCancellationRequested();
        using var file = new MemoryStream(bytes, writable: false);
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
        var source = await SelectSourceFrameAsync(decoder, token).ConfigureAwait(false);
        var rawWidth = checked((int)source.PixelWidth); var rawHeight = checked((int)source.PixelHeight);
        var width = checked((int)source.OrientedPixelWidth); var height = checked((int)source.OrientedPixelHeight);
        if (rawWidth <= 0 || rawHeight <= 0 ||
            (long)width * height != (long)rawWidth * rawHeight) return new(ImageDecodeStatus.SourceTooLarge, null);
        var size = display is null ? (requiredWidth, requiredHeight) :
            ImageDecodeSizing.ForDisplay(width, height, requiredWidth, requiredHeight, display);
        var frame = await DecodePlaneAsync(source, identity, bytes.Length, DateTime.MinValue,
            rawWidth, rawHeight, width, height, size.Item1, size.Item2, token, maximumEdge).ConfigureAwait(false);
        return new(frame is null ? ImageDecodeStatus.InvalidImage : ImageDecodeStatus.Success, frame);
    }

    /// <param name="requiredWidthPx">Target physical width, including current zoom reserve.</param>
    /// <param name="requiredHeightPx">Target physical height, including current zoom reserve.</param>
    public async Task<ImageDecodeResult> DecodeAsync(
        string? sourcePath, int requiredWidthPx, int requiredHeightPx, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return new(ImageDecodeStatus.MissingFile, null);
        if (requiredWidthPx <= 0 || requiredHeightPx <= 0)
            throw new ArgumentOutOfRangeException(nameof(requiredWidthPx), "Required physical dimensions must be positive.");

        string path;
        try { path = Path.GetFullPath(sourcePath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return new(ImageDecodeStatus.MissingFile, null, ex.GetType().Name); }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            if (!info.Exists)
                return new(ImageDecodeStatus.MissingFile, null);
            if (info.Length < 1)
                return new(ImageDecodeStatus.SourceTooLarge, null);
            var fileBytes = info.Length;
            var lastWriteUtc = info.LastWriteTimeUtc;

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = file.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
            var source = await SelectSourceFrameAsync(decoder, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var rawWidth = checked((int)source.PixelWidth);
            var rawHeight = checked((int)source.PixelHeight);
            var orientedWidth = checked((int)source.OrientedPixelWidth);
            var orientedHeight = checked((int)source.OrientedPixelHeight);
            if (rawWidth <= 0 || rawHeight <= 0 ||
                (long)orientedWidth * orientedHeight != (long)rawWidth * rawHeight)
                return new(ImageDecodeStatus.SourceTooLarge, null);

            var frame = await DecodePlaneAsync(source, path, fileBytes, lastWriteUtc,
                rawWidth, rawHeight, orientedWidth, orientedHeight,
                requiredWidthPx, requiredHeightPx, cancellationToken);
            if (frame is null)
                return new(ImageDecodeStatus.InvalidImage, null, "UnexpectedPixelCount");

            info.Refresh();
            if (!info.Exists || info.Length != fileBytes || info.LastWriteTimeUtc != lastWriteUtc)
                return new(ImageDecodeStatus.SourceChanged, null);
            return new(ImageDecodeStatus.Success, frame);
        }
        catch (OperationCanceledException)
        {
            return new(ImageDecodeStatus.Cancelled, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or
            ArgumentException or OverflowException or InvalidOperationException)
        {
            return new(ImageDecodeStatus.InvalidImage, null, ex.GetType().Name);
        }
    }
}
