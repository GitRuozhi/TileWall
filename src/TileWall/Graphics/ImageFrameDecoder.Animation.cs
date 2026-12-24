using System.Buffers.Binary;
using System.Runtime.InteropServices;
using TileWall.Core.Imaging;
using TileWall.Core.Wall;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace TileWall.Graphics;

public sealed partial class ImageFrameDecoder
{
    // Playback retains a GIF logical canvas and may temporarily hold a decoded
    // rectangle, restore pixels and a published plane. Bound each of those
    // allocations before calling WIC, while accommodating a full 5K canvas.
    private const int MaxAnimationCanvasBytes = 64 * 1024 * 1024;
    // WIC frame indexing and container timing work must also be bounded. This
    // permits 10,000 frames and at most 40 KB of retained WebP duration metadata.
    private const int MaxAnimationFrames = 10_000;

    internal static Guid AnimationCodec(Stream source)
    {
        Span<byte> header = stackalloc byte[12];
        var length = (int)Math.Min(source.Length, header.Length);
        ReadAnimationBytes(source, header[..length], 0);
        if (length >= 6 && (header[..6].SequenceEqual("GIF87a"u8) || header[..6].SequenceEqual("GIF89a"u8)))
            return BitmapDecoder.GifDecoderId;
        if (length == 12 && header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WEBP"u8))
            return BitmapDecoder.WebpDecoderId;
        return Guid.Empty;
    }

    internal static async Task<Animation?> OpenAnimationAsync(Stream source, DateTime lastWriteUtc, Guid codec,
        string identity, int width, int height, MemberImageDisplay display, bool needsBlur, CancellationToken token,
        Func<long, IDisposable?> reserve)
    {
        token.ThrowIfCancellationRequested();
        var gif = codec == BitmapDecoder.GifDecoderId;
        var canvasSize = ReadAnimationCanvas(source, gif);
        var canvasBytes = (long)canvasSize.Width * canvasSize.Height * 4;
        if (canvasBytes is < 1 or > MaxAnimationCanvasBytes) return null;
        // Book the full canvas for either codec and the worst-case managed timing
        // table before opening WIC. Pausing keeps this reservation with the cursor.
        var reservation = reserve(canvasBytes + MaxAnimationFrames * sizeof(int));
        if (reservation is null) return null;
        IRandomAccessStream? stream = null;
        try
        {
            source.Position = 0;
            stream = new BorrowedReadStream(source).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(codec, stream).AsTask(token).ConfigureAwait(false);
            if (decoder.FrameCount is < 2 or > MaxAnimationFrames) return null;
            var frameCount = (int)decoder.FrameCount;
            var metadata = gif ? await ReadGifAnimationAsync(source, decoder, token).ConfigureAwait(false)
                : ReadWebpAnimation(source, frameCount, token);
            if (metadata.Width != canvasSize.Width || metadata.Height != canvasSize.Height) return null;
            var sourceWidth = metadata.Width;
            var sourceHeight = metadata.Height;
            if (!gif)
            {
                // The Microsoft codec exposes composed WebP canvases. A decoder that
                // only exposes a poster or a local patch cannot provide this path.
                var first = await decoder.GetFrameAsync(0).AsTask(token).ConfigureAwait(false);
                if (first.PixelWidth != metadata.Width || first.PixelHeight != metadata.Height) return null;
                sourceWidth = checked((int)first.OrientedPixelWidth);
                sourceHeight = checked((int)first.OrientedPixelHeight);
            }
            var demand = display.Mode == ImageDisplayMode.Original ? (sourceWidth, sourceHeight)
                : ImageDecodeSizing.ForDisplay(sourceWidth, sourceHeight, width, height, display);
            var sharp = ImageDecodeSizing.Calculate(metadata.Width, metadata.Height, sourceWidth, sourceHeight,
                demand.Item1, demand.Item2, MaxDecodedEdge);
            var blur = needsBlur ? ImageDecodeSizing.Calculate(metadata.Width, metadata.Height,
                sourceWidth, sourceHeight, 512, 512, 512) : default;
            _ = AnimationPixelBytes(sharp.Width, sharp.Height);
            var canvas = gif ? new byte[(int)canvasBytes] : null;
            token.ThrowIfCancellationRequested();
            var animation = new Animation(stream, decoder, metadata, frameCount, canvas, identity, source.Length,
                lastWriteUtc, sourceWidth, sourceHeight, sharp, blur, reservation);
            reservation = null;
            stream = null;
            return animation;
        }
        finally
        {
            try { stream?.Dispose(); }
            finally { reservation?.Dispose(); }
        }
    }

    private static (int Width, int Height) ReadAnimationCanvas(Stream source, bool gif)
    {
        Span<byte> header = stackalloc byte[30];
        var size = gif ? 13 : header.Length;
        if (source.Length < size) return default;
        ReadAnimationBytes(source, header[..size], 0);
        if (gif)
            return (BinaryPrimitives.ReadUInt16LittleEndian(header[6..]), BinaryPrimitives.ReadUInt16LittleEndian(header[8..]));
        // VP8X is the first WebP chunk when the container declares animation.
        if (!header[12..16].SequenceEqual("VP8X"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[16..]) != 10 || (header[20] & 2) == 0) return default;
        return (1 + WebpUInt24(header[24..]), 1 + WebpUInt24(header[27..]));
    }

    internal sealed class Animation : IDisposable
    {
        private IRandomAccessStream? _stream;
        private BitmapDecoder? _decoder;
        private byte[]? _canvas;
        private IDisposable? _reservation;
        private readonly AnimationMetadata _metadata;
        private readonly string _identity;
        private readonly long _length;
        private readonly DateTime _lastWrite;
        private readonly int _sourceWidth;
        private readonly int _sourceHeight;
        private readonly ImageDecodeDimensions _sharp;
        private readonly ImageDecodeDimensions _blur;
        private int _index;

        internal Animation(IRandomAccessStream stream, BitmapDecoder decoder, AnimationMetadata metadata,
            int frameCount, byte[]? canvas, string identity, long length, DateTime lastWrite, int sourceWidth,
            int sourceHeight, ImageDecodeDimensions sharp, ImageDecodeDimensions blur, IDisposable reservation)
        {
            _stream = stream;
            _decoder = decoder;
            _metadata = metadata;
            _canvas = canvas;
            _reservation = reservation;
            _identity = identity;
            _length = length;
            _lastWrite = lastWrite;
            _sourceWidth = sourceWidth;
            _sourceHeight = sourceHeight;
            _sharp = sharp;
            _blur = blur;
            FrameCount = frameCount;
        }

        internal int FrameCount { get; }
        internal int? PlayCount => _metadata.PlayCount;

        internal async Task<(PuzzleDecodedPair Pair, TimeSpan Duration)> ReadNextAsync(CancellationToken token)
        {
            var decoder = _decoder ?? throw new ObjectDisposedException(nameof(Animation));
            var frame = await decoder.GetFrameAsync((uint)_index).AsTask(token).ConfigureAwait(false);
            var result = _canvas is { } canvas
                ? await ReadGifFrameAsync(frame, canvas, token).ConfigureAwait(false)
                : await ReadWebpFrameAsync(frame, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _index = (_index + 1) % FrameCount;
            return result;
        }

        private async Task<(PuzzleDecodedPair, TimeSpan)> ReadGifFrameAsync(BitmapFrame frame, byte[] canvas,
            CancellationToken token)
        {
            const string left = "/imgdesc/Left", top = "/imgdesc/Top", width = "/imgdesc/Width", height = "/imgdesc/Height";
            const string flags = "/grctlext/TransparencyFlag", disposal = "/grctlext/Disposal", delay = "/grctlext/Delay";
            var properties = await frame.BitmapProperties.GetPropertiesAsync([left, top, width, height, flags, disposal, delay])
                .AsTask(token).ConfigureAwait(false);
            var x = AnimationProperty<ushort>(properties, left);
            var y = AnimationProperty<ushort>(properties, top);
            var w = AnimationProperty<ushort>(properties, width);
            var h = AnimationProperty<ushort>(properties, height);
            if (w < 1 || h < 1 || frame.PixelWidth != w || frame.PixelHeight != h ||
                x + w > _sourceWidth || y + h > _sourceHeight)
                throw new InvalidDataException("GIF frame rectangle is outside its logical screen.");
            var byteCount = AnimationPixelBytes(w, h);
            var transparent = AnimationProperty(properties, flags, false);
            var dispose = AnimationProperty<byte>(properties, disposal, 0);
            // A zero-duration GIF frame can alter composition without a display interval.
            var duration = TimeSpan.FromMilliseconds(AnimationProperty<ushort>(properties, delay, 10) * 10);
            Interlocked.Increment(ref _decodedPlaneCount);
            var raw = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb)
                .AsTask(token).ConfigureAwait(false);
            var patch = raw.DetachPixelData();
            if (patch.Length != byteCount) throw new InvalidDataException("GIF frame pixel length is invalid.");
            token.ThrowIfCancellationRequested();

            var background = transparent ? 0 : _metadata.Background;
            if (_index == 0) MemoryMarshal.Cast<byte, uint>(canvas.AsSpan()).Fill(background);
            var stride = w * 4;
            var restore = dispose == 3 ? new byte[byteCount] : null;
            for (var row = 0; row < h; row++)
            {
                token.ThrowIfCancellationRequested();
                var target = canvas.AsSpan(((y + row) * _sourceWidth + x) * 4, stride);
                if (restore is not null) target.CopyTo(restore.AsSpan(row * stride, stride));
                var targetPixels = MemoryMarshal.Cast<byte, uint>(target);
                var patchPixels = MemoryMarshal.Cast<byte, uint>(patch.AsSpan(row * stride, stride));
                for (var column = 0; column < patchPixels.Length; column++)
                {
                    // GIF transparency is binary. Transparent pixels leave existing artwork in place.
                    var pixel = patchPixels[column];
                    if ((pixel >> 24) == 255) targetPixels[column] = pixel;
                    else if (pixel != 0) throw new InvalidDataException("GIF transparency is invalid.");
                }
            }

            var composed = new DecodedImageFrame(_identity, _length, _lastWrite, _sourceWidth, _sourceHeight,
                _sourceWidth, _sourceHeight, canvas);
            var sharp = _sharp.Width == _sourceWidth && _sharp.Height == _sourceHeight
                ? composed with { BgraPremultiplied = canvas.ToArray() }
                : ResizePixels(composed, _sharp.Width, _sharp.Height, token);
            var blurred = _blur.Width == 0 ? null
                : LowResolutionBlur.Apply(ResizePixels(composed, _blur.Width, _blur.Height, token));

            // Keep only the disposed canvas for the next read. All pixels returned to UI are independent.
            if (dispose == 2 || restore is not null)
            {
                for (var row = 0; row < h; row++)
                {
                    token.ThrowIfCancellationRequested();
                    var target = canvas.AsSpan(((y + row) * _sourceWidth + x) * 4, stride);
                    if (restore is not null) restore.AsSpan(row * stride, stride).CopyTo(target);
                    else MemoryMarshal.Cast<byte, uint>(target).Fill(background);
                }
            }
            return (new(sharp, blurred), duration);
        }

        private async Task<(PuzzleDecodedPair, TimeSpan)> ReadWebpFrameAsync(BitmapFrame frame, CancellationToken token)
        {
            if (frame.PixelWidth != _metadata.Width || frame.PixelHeight != _metadata.Height ||
                frame.OrientedPixelWidth != _sourceWidth || frame.OrientedPixelHeight != _sourceHeight)
                throw new InvalidDataException("WebP decoder did not supply a complete composited frame.");
            var sharp = await DecodePlaneAsync(frame, _identity, _length, _lastWrite, _metadata.Width,
                _metadata.Height, _sourceWidth, _sourceHeight, _sharp, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("WebP frame pixel length is invalid.");
            DecodedImageFrame? blurred = null;
            if (_blur.Width != 0)
            {
                var plane = await DecodePlaneAsync(frame, _identity, _length, _lastWrite, _metadata.Width,
                    _metadata.Height, _sourceWidth, _sourceHeight, _blur, token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("WebP blur pixel length is invalid.");
                token.ThrowIfCancellationRequested();
                blurred = LowResolutionBlur.Apply(plane);
            }
            var milliseconds = _metadata.WebpDurations![_index];
            return (new(sharp, blurred), TimeSpan.FromMilliseconds(milliseconds == 0 ? 100 : milliseconds));
        }

        public void Dispose()
        {
            _canvas = null;
            _decoder = null;
            try { Interlocked.Exchange(ref _stream, null)?.Dispose(); }
            finally { Interlocked.Exchange(ref _reservation, null)?.Dispose(); }
        }
    }

    internal readonly record struct AnimationMetadata(int Width, int Height, int? PlayCount, uint Background,
        int[]? WebpDurations = null);

    private static async Task<AnimationMetadata> ReadGifAnimationAsync(Stream source, BitmapDecoder decoder,
        CancellationToken token)
    {
        const string width = "/logscrdesc/Width", height = "/logscrdesc/Height";
        var properties = await decoder.BitmapContainerProperties.GetPropertiesAsync([width, height])
            .AsTask(token).ConfigureAwait(false);
        var count = await ReadGifPlayCountAsync(decoder.BitmapContainerProperties, token).ConfigureAwait(false);

        // The WinRT WIC projection has no CopyPalette. GIF stores the optional global RGB table
        // immediately after its 13-byte header/logical screen descriptor.
        const int logicalScreenEnd = 13;
        var descriptor = new byte[3];
        ReadAnimationBytes(source, descriptor, logicalScreenEnd - descriptor.Length);
        var background = 0u;
        var colorIndex = descriptor[1];
        if ((descriptor[0] & 0x80) != 0 && colorIndex < 1 << ((descriptor[0] & 7) + 1))
        {
            var rgb = new byte[3];
            ReadAnimationBytes(source, rgb, logicalScreenEnd + colorIndex * 3);
            background = 0xFF000000u | ((uint)rgb[0] << 16) | ((uint)rgb[1] << 8) | rgb[2];
        }
        return new(AnimationProperty<ushort>(properties, width), AnimationProperty<ushort>(properties, height),
            count, background);
    }

    private static async Task<int?> ReadGifPlayCountAsync(BitmapPropertiesView properties, CancellationToken token)
    {
        for (var index = 0; ; index = checked(index + 1))
        {
            var block = index == 0 ? "/appext" : $"/[{index}]appext";
            var application = block + "/Application";
            var data = block + "/Data";
            var found = await properties.GetPropertiesAsync([application, data]).AsTask(token).ConfigureAwait(false);
            if (!found.TryGetValue(application, out var tag)) return 1;
            if (tag.Value is byte[] identifier && (identifier.AsSpan().SequenceEqual("NETSCAPE2.0"u8) ||
                identifier.AsSpan().SequenceEqual("ANIMEXTS1.0"u8)))
            {
                if (!found.TryGetValue(data, out var extension) || extension.Value is not byte[] bytes ||
                    bytes.Length < 4 || bytes[0] != 3 || bytes[1] != 1) return 1;
                var repeatCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2));
                return repeatCount == 0 ? null : repeatCount + 1;
            }
        }
    }

    private static AnimationMetadata ReadWebpAnimation(Stream source, int frameCount, CancellationToken token)
    {
        // Independently verify the RIFF animation and time each canvas from its ANMF
        // header. The codec's advertised frame count must cover every on-disk frame.
        if (frameCount is < 2 or > MaxAnimationFrames) return default;
        Span<byte> header = stackalloc byte[12];
        ReadAnimationBytes(source, header, 0);
        var end = (long)BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) + 8;
        if (end != source.Length || frameCount > end / 24)
            throw new InvalidDataException("WebP animation length is invalid.");
        var durations = new int[frameCount];
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> payload = stackalloc byte[16];
        int width = 0, height = 0, frame = 0;
        ushort? loops = null;
        for (long offset = 12; offset < end;)
        {
            token.ThrowIfCancellationRequested();
            if (end - offset < chunk.Length) throw new InvalidDataException("Incomplete WebP chunk header.");
            ReadAnimationBytes(source, chunk, offset);
            var tag = chunk[..4];
            var length = (long)BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var start = offset + chunk.Length;
            offset = start + length + (length & 1);
            if (offset > end) throw new InvalidDataException("WebP chunk exceeds its RIFF container.");
            if (tag.SequenceEqual("VP8X"u8) && length == 10 && start == 20)
            {
                ReadAnimationBytes(source, payload[..10], start);
                if ((payload[0] & 2) == 0) return default;
                width = WebpUInt24(payload[4..]) + 1;
                height = WebpUInt24(payload[7..]) + 1;
            }
            else if (tag.SequenceEqual("ANIM"u8) && length == 6 && loops is null && width != 0)
            {
                ReadAnimationBytes(source, payload[..6], start);
                loops = BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]);
            }
            else if (tag.SequenceEqual("ANMF"u8))
            {
                if (loops is null || length <= 16 || frame >= frameCount)
                    throw new InvalidDataException("WebP frame count or header is invalid.");
                ReadAnimationBytes(source, payload, start);
                if (2 * WebpUInt24(payload) + WebpUInt24(payload[6..]) + 1 > width ||
                    2 * WebpUInt24(payload[3..]) + WebpUInt24(payload[9..]) + 1 > height)
                    throw new InvalidDataException("WebP frame rectangle exceeds its canvas.");
                durations[frame++] = WebpUInt24(payload[12..]);
            }
        }
        return loops is not { } loopCount || frame != frameCount ? default
            : new(width, height, loopCount == 0 ? null : loopCount, 0, durations);
    }

    private static int WebpUInt24(ReadOnlySpan<byte> bytes) => bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);

    private static T AnimationProperty<T>(BitmapPropertySet properties, string key) where T : struct =>
        properties.TryGetValue(key, out var value) && value.Value is T typed ? typed
            : throw new InvalidDataException("Missing animation metadata: " + key);

    private static T AnimationProperty<T>(BitmapPropertySet properties, string key, T fallback) where T : struct =>
        properties.TryGetValue(key, out var value) && value.Value is T typed ? typed : fallback;

    private static int AnimationPixelBytes(int width, int height)
    {
        var bytes = checked(width * height * 4);
        if (width < 1 || height < 1 || bytes > Array.MaxLength)
            throw new InvalidDataException("Animation pixels exceed the array representation.");
        return bytes;
    }

    private static void ReadAnimationBytes(Stream source, Span<byte> buffer, long offset)
    {
        if (source is FileStream fileStream)
        {
            while (!buffer.IsEmpty)
            {
                var count = RandomAccess.Read(fileStream.SafeFileHandle, buffer, offset);
                if (count == 0) throw new EndOfStreamException("Truncated animation metadata.");
                offset += count;
                buffer = buffer[count..];
            }
            return;
        }

        source.Position = offset;
        while (!buffer.IsEmpty)
        {
            var count = source.Read(buffer);
            if (count == 0) throw new EndOfStreamException("Truncated animation metadata.");
            buffer = buffer[count..];
        }
    }
}
