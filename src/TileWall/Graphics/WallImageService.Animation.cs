using System.Runtime.InteropServices;
using TileWall.Core.Imaging;
using TileWall.Core.Wall;

namespace TileWall.Graphics;

internal sealed record MemberAnimationFrame(PuzzleFrame Frame, TimeSpan Duration);

/// <summary>A scene-owned, sequential reader. Cancel and drain pending work before disposing it.</summary>
internal sealed class MemberImageAnimation(WallImageService service, ImageFrameDecoder.Animation decoder,
    Stream source, IDisposable? ownership) : IDisposable
{
    private int _disposed;

    internal int FrameCount => decoder.FrameCount;
    internal int? PlayCount => decoder.PlayCount;

    internal async Task<MemberAnimationFrame?> ReadNextAsync(CancellationToken ct = default)
    {
        if (_disposed != 0) return null;
        var next = await service.ReadAnimationFrameAsync(decoder, ct);
        if (next is null) Dispose();
        return next;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { decoder.Dispose(); }
        finally
        {
            try { source.Dispose(); }
            finally { ownership?.Dispose(); }
        }
    }
}

public sealed partial class WallImageService
{
    // Wall and editor providers share this retained logical-canvas budget. Pixel
    // decoding retains no frame list and uses the service's existing worker slots.
    private const long AnimationCanvasBudget = 256L * 1024 * 1024;
    private const int MaxUnmanagedAnimationBytes = 32 * 1024 * 1024;
    private long _animationCanvasBytes;

    internal Task<MemberImageAnimation?> OpenMemberAnimationAsync(WallMember member, int widthPixels, int heightPixels,
        string? previewImagePath = null, CancellationToken ct = default, bool darkTheme = true) =>
        StartImageRequest(async token =>
        {
            await _slots.WaitAsync(token).ConfigureAwait(false);
            var work = Task.Run(async () =>
            {
                try
                {
                    return await OpenMemberAnimationCoreAsync(member, widthPixels, heightPixels,
                        previewImagePath, token, darkTheme).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return null; }
                finally { _slots.Release(); }
            });
            _ = TrackCacheWork(work);
            try
            {
                var animation = await work.WaitAsync(token).ConfigureAwait(false);
                if (token.IsCancellationRequested) { animation?.Dispose(); return null; }
                return animation;
            }
            catch (OperationCanceledException)
            {
                _ = work.ContinueWith(static t =>
                {
                    if (t.IsCompletedSuccessfully) t.Result?.Dispose();
                }, TaskScheduler.Default);
                throw;
            }
        }, ct, cancelled: null);

    private async Task<MemberImageAnimation?> OpenMemberAnimationCoreAsync(WallMember member, int width, int height,
        string? previewImagePath, CancellationToken token, bool darkTheme = true)
    {
        if (member is not (TileMember or PuzzleMember) || member.Images.Kind != MemberImageSourceKind.Single ||
            width < 1 || height < 1) return null;
        var effectiveDark = darkTheme || !member.Images.IsResponsiveEnabled;
        var lightVariant = member.Images.GetVariant(AppearanceVariantKeys.Light);
        var useLight = !effectiveDark && (lightVariant?.Media is not null || !string.IsNullOrWhiteSpace(lightVariant?.Path));
        var media = useLight ? lightVariant!.Media : member.Images.Media;
        var activePath = useLight ? lightVariant!.Path : member.Images.Path;
        if (media is null && member.ResourceOrigin == MemberResourceOrigin.Package) return null;
        var path = NormalizeImageFilePath(media is null ? (useLight ? activePath : previewImagePath ?? activePath) : ManagedMediaPath(media));
        if (path is null) return null;
        Stream? source = null;
        IDisposable? ownership = null;
        ImageFrameDecoder.Animation? decoder = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var codec = Guid.Empty;
            DateTime lastWriteUtc;
            if (media is null)
            {
                // Unmanaged external files (e.g., local folder groups or editor previews)
                // are read into memory and closed immediately so disk files are never locked.
                using var disk = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                lastWriteUtc = File.GetLastWriteTimeUtc(disk.SafeFileHandle);
                codec = ImageFrameDecoder.AnimationCodec(disk);
                if (codec == Guid.Empty) return null;
                disk.Position = 0;
                var bytes = await BoundedOriginalFileRead.ReadAsync(disk, MaxUnmanagedAnimationBytes, token)
                    .ConfigureAwait(false);
                var memoryReservation = ReserveAnimationCanvas(bytes.Length);
                if (memoryReservation is null) return null;
                ownership = memoryReservation;
                source = new MemoryStream(bytes, writable: false);
            }
            else
            {
                ownership = _formalResourceLease?.Invoke(null, media);
                var verified = OpenVerifiedMedia(path, media, input =>
                {
                    token.ThrowIfCancellationRequested();
                    codec = ImageFrameDecoder.AnimationCodec(input);
                    return codec != Guid.Empty;
                });
                if (verified.Lease is null) return null;
                lastWriteUtc = File.GetLastWriteTimeUtc(verified.Lease.SafeFileHandle);
                source = verified.Lease;
            }
            if (source is null || codec == Guid.Empty) return null;
            decoder = await ImageFrameDecoder.OpenAnimationAsync(source, lastWriteUtc, codec, member.Images.Path ?? path, width,
                height, member.ImageDisplay, member.Visual.BackgroundMode == MemberBackgroundMode.Blur, token,
                ReserveAnimationCanvas)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (decoder is null) return null;
            var animation = new MemberImageAnimation(this, decoder, source, ownership);
            decoder = null;
            source = null;
            ownership = null;
            return animation;
        }
        catch (Exception ex) when (IsAnimationReadFailure(ex)) { return null; }
        finally
        {
            decoder?.Dispose();
            source?.Dispose();
            ownership?.Dispose();
        }
    }

    internal Task<MemberAnimationFrame?> ReadAnimationFrameAsync(ImageFrameDecoder.Animation decoder,
        CancellationToken ct) => StartImageRequest(async token =>
    {
        try
        {
            await _slots.WaitAsync(token);
            (PuzzleDecodedPair Pair, TimeSpan Duration) animation;
            try { animation = await Task.Run(() => decoder.ReadNextAsync(token), token); }
            finally { _slots.Release(); }
            token.ThrowIfCancellationRequested();
            var sharp = animation.Pair.Sharp;
            var blur = animation.Pair.BlurSource;
            var frame = new PuzzleFrame(sharp.SourcePath, sharp.SourceBytes, sharp.LastWriteUtc,
                new PixelSize(sharp.SourceWidth, sharp.SourceHeight), new PixelSize(sharp.Width, sharp.Height),
                blur is null ? default : new PixelSize(blur.Width, blur.Height), MakeBitmap(sharp),
                blur is null ? null : MakeBitmap(blur));
            token.ThrowIfCancellationRequested();
            return new MemberAnimationFrame(frame, animation.Duration);
        }
        catch (Exception ex) when (IsAnimationReadFailure(ex)) { return null; }
    }, ct, cancelled: null);

    private IDisposable? ReserveAnimationCanvas(long bytes)
    {
        lock (_cacheLock)
        {
            if (_animationCanvasBytes + bytes > AnimationCanvasBudget) return null;
            var reservation = new AnimationCanvasReservation(this, bytes);
            _animationCanvasBytes += bytes;
            return reservation;
        }
    }

    private sealed class AnimationCanvasReservation(WallImageService owner, long bytes) : IDisposable
    {
        private WallImageService? _owner = owner;

        public void Dispose()
        {
            var service = Interlocked.Exchange(ref _owner, null);
            if (service is null) return;
            lock (service._cacheLock) service._animationCanvasBytes -= bytes;
        }
    }

    private static bool IsAnimationReadFailure(Exception ex) => ex is IOException or InvalidDataException or COMException
        or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException
        or OutOfMemoryException or NotSupportedException;
}
