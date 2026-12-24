using TileWall.Core.Exchange;
using TileWall.Core.Imaging;
using TileWall.Core.Storage;
using TileWall.Core.Wall;

namespace TileWall.Graphics;

public sealed partial class WallImageService
{
    /// <summary>Freeze an unbound automatic source in the detached export projection.</summary>
    internal Task<PreparedAutomaticIconSeries?> PrepareAutomaticExportImageAsync(WallMember member, string? entryOrTarget,
        int width, int height, CancellationToken token) =>
        PrepareAutomaticIconSeriesAsync(member, entryOrTarget, width, height, token);

    internal Task<PuzzleFrame?> LoadPackagePreviewFrameAsync(WallPackageSnapshot snapshot, ManagedMediaReference media,
        int width, int height, double outputScale, bool blur, MemberImageDisplay? display, PixelSize? geometryReference,
        CancellationToken token) =>
        StartImageRequest<PuzzleFrame?>(async requestToken =>
        {
            try
            {
                var edge = (int)Math.Ceiling(Math.Max(width, height) * outputScale);
                var pair = await RunDetachableWithSlotAsync(ct => snapshot.ReadPreviewMediaAsync<PuzzleDecodedPair>(media, async stream =>
                {
                    var decoded = await ImageFrameDecoder.DecodeFrozenDisplayPairAsync(stream,
                        "package:" + media.Sha256, width, height, outputScale, 4096,
                        Math.Min(512, edge), blur, display, ct).ConfigureAwait(false);
                    if (decoded.Pair is not { BlurSource: { } underfill } planes) return decoded.Pair;
                    var originalEdge = Math.Min(512, Math.Max(underfill.SourceWidth, underfill.SourceHeight));
                    var radius = Math.Max(1, (int)Math.Round(8d * Math.Max(underfill.Width, underfill.Height) / originalEdge));
                    return planes with { BlurSource = LowResolutionBlur.Apply(underfill, radius) };
                }), requestToken);
                requestToken.ThrowIfCancellationRequested();
                if (pair is null) return null;
                var (sharp, blurred) = pair;
                return new PuzzleFrame(sharp.SourcePath, media.Length, DateTime.MinValue,
                    geometryReference ?? new PixelSize(sharp.SourceWidth, sharp.SourceHeight), new PixelSize(sharp.Width, sharp.Height),
                    blurred is null ? default : new PixelSize(blurred.Width, blurred.Height), MakeBitmap(sharp),
                    blurred is null ? null : MakeBitmap(blurred));
            }
            catch (Exception ex) when (ex is IOException or System.Runtime.InteropServices.COMException or
                ArgumentException or InvalidOperationException or OverflowException)
            { return null; }
        }, token, null);

    internal Task<PuzzleFrameResult> LoadPackageFrameAsync(PreparedMediaAsset asset, int width, int height, bool blur,
        CancellationToken token, MemberImageDisplay? display = null, PixelSize? geometryReference = null) =>
        StartImageRequest(requestToken => LoadPackageFrameCoreAsync(asset, width, height, blur, requestToken, display, geometryReference),
            token, new PuzzleFrameResult(null, WallImageStatus.Cancelled));

    private async Task<PuzzleFrameResult> LoadPackageFrameCoreAsync(PreparedMediaAsset asset, int width, int height, bool blur,
        CancellationToken token, MemberImageDisplay? display = null, PixelSize? geometryReference = null)
    {
        try
        {
            var (sharp, blurred) = await RunDetachableWithSlotAsync(async ct =>
            {
                var bytes = asset.CopyBytes();
                var identity = "package:" + asset.Reference.Sha256;
                var result = await (display is null
                    ? _decoder.DecodePackageFrameAsync(bytes, identity, width, height, ct)
                    : _decoder.DecodePackageDisplayFrameAsync(bytes, identity, width, height, display, ct)).ConfigureAwait(false);
                var decodedSharp = result.Frame;
                var blurSource = decodedSharp is not null && blur
                    ? (await _decoder.DecodePackageFrameAsync(bytes, identity, 512, 512, ct, maximumEdge: 512).ConfigureAwait(false)).Frame : null;
                var decodedBlur = blurSource is not null ? LowResolutionBlur.Apply(blurSource) : null;
                return (Sharp: decodedSharp, Blurred: decodedBlur);
            }, token);
            token.ThrowIfCancellationRequested();
            if (sharp is null || blur && blurred is null) return new(null, WallImageStatus.Invalid);
            return new(new PuzzleFrame(sharp.SourcePath, asset.Reference.Length, DateTime.MinValue,
                geometryReference ?? new PixelSize(sharp.SourceWidth, sharp.SourceHeight), new PixelSize(sharp.Width, sharp.Height),
                blurred is null ? default : new PixelSize(blurred.Width, blurred.Height), MakeBitmap(sharp),
                blurred is null ? null : MakeBitmap(blurred)), WallImageStatus.Loaded);
        }
        catch (OperationCanceledException) { return new(null, WallImageStatus.Cancelled); }
        catch (Exception ex) when (ex is IOException or System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException or OverflowException)
        { return new(null, WallImageStatus.Invalid, ex.GetType().Name); }
    }

    internal Task<PuzzleFrameResult> LoadPackageThumbnailAsync(PreparedMediaAsset asset, int edge, bool blur,
        CancellationToken token) => StartImageRequest(async requestToken =>
    {
        try
        {
            var (sharp, blurred) = await RunDetachableWithSlotAsync(async ct =>
            {
                var decoded = await _decoder.DecodePackageThumbnailAsync(asset.CopyBytes(),
                    "package:" + asset.Reference.Sha256, edge, ct).ConfigureAwait(false);
                var decodedSharp = decoded.Frame;
                var decodedBlur = decodedSharp is not null && blur ? LowResolutionBlur.Apply(decodedSharp) : null;
                return (Sharp: decodedSharp, Blurred: decodedBlur);
            }, requestToken);
            requestToken.ThrowIfCancellationRequested();
            if (sharp is null) return new PuzzleFrameResult(null, WallImageStatus.Invalid);
            // XAML objects are created only after returning to the caller's UI context.
            return new PuzzleFrameResult(new PuzzleFrame(sharp.SourcePath, asset.Reference.Length, DateTime.MinValue,
                new PixelSize(sharp.SourceWidth, sharp.SourceHeight), new PixelSize(sharp.Width, sharp.Height),
                blurred is null ? default : new PixelSize(blurred.Width, blurred.Height),
                MakeBitmap(sharp), blurred is null ? null : MakeBitmap(blurred)), WallImageStatus.Loaded);
        }
        catch (OperationCanceledException) { return new PuzzleFrameResult(null, WallImageStatus.Cancelled); }
    }, token, new PuzzleFrameResult(null, WallImageStatus.Cancelled));
}
