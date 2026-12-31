using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TileWall.ApplicationModel;
using TileWall.Core.Exchange;
using TileWall.Core.Grid;
using TileWall.Core.Imaging;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Shell.Interop;
using TileWall.Views;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace TileWall;

public sealed partial class MainWindow
{
    private sealed record PackagePreviewResult(byte[] Jpeg, IReadOnlyList<string> ProtectedSourcePaths);

    private async Task<PackagePreviewResult> RenderPackagePreviewAsync(WallPackageSnapshot snapshot, double rasterScale,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var original = Document;
        if (original.Generation != snapshot.Generation) throw new ImportSourceChangedException("The export source changed.");

        var liveTarget = SelectLiveCaptureTarget();
        if (liveTarget is { } target)
            return await CaptureLiveWallPreviewAsync(target.Root, target.Scroll, target.Surface, target.Secondary, original, snapshot, rasterScale, token);

        return await RenderHiddenWallFallbackPreviewAsync(original, snapshot, rasterScale, token);
    }

    private (FrameworkElement Root, ScrollViewer Scroll, WallSurface Surface, SecondaryWallWindow? Secondary)? SelectLiveCaptureTarget()
    {
        if (_modalOrigin is { IsVisible: true, CaptureRoot: { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } secondaryRoot,
            Scroll: { } secondaryScroll, Surface: { IsLoaded: true, Geometry: { Groups.Count: > 0 } } secondarySurface })
            return (secondaryRoot, secondaryScroll, secondarySurface, _modalOrigin);
        if (AppWindow.IsVisible && WallRoot is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } &&
            Surface is { IsLoaded: true, Geometry: { Groups.Count: > 0 } })
            return (WallRoot, WallScroll, Surface, null);
        return null;
    }

    private async Task<PackagePreviewResult> CaptureLiveWallPreviewAsync(FrameworkElement captureRoot, ScrollViewer captureScroll,
        WallSurface captureSurface, SecondaryWallWindow? secondary, WallDocument original, WallPackageSnapshot snapshot,
        double rasterScale, CancellationToken token)
    {
        const int maximumPixelEdge = 4096;
        var geometry = captureSurface.Geometry!;
        var fullWidth = captureRoot.ActualWidth;
        var fullHeight = captureRoot.ActualHeight;
        var scale = captureRoot.XamlRoot?.RasterizationScale is > 0 and var liveScale ? liveScale : rasterScale;
        var longEdge = Math.Max(fullWidth, fullHeight);
        var pixelEdge = Math.Clamp((int)Math.Ceiling(longEdge * scale), 1, maximumPixelEdge);

        var target = new RenderTargetBitmap();
        byte[] captured;
        int capturedWidth, capturedHeight;
        var suppressedToasts = captureSurface.SuppressToastNotificationsForCapture(true);
        var suppressedLiveTiles = captureSurface.SuppressLiveTilesForCapture(true);
        var suppressedWeather = captureSurface.SuppressWeatherForCapture(true);
        try
        {
            if (suppressedToasts || suppressedLiveTiles || suppressedWeather)
            {
                captureRoot.UpdateLayout();
                await Task.Yield();
            }
            token.ThrowIfCancellationRequested();
            await target.RenderAsync(captureRoot,
                fullWidth >= fullHeight ? pixelEdge : 0,
                fullWidth < fullHeight ? pixelEdge : 0).AsTask(token);
            capturedWidth = target.PixelWidth;
            capturedHeight = target.PixelHeight;
            captured = (await target.GetPixelsAsync().AsTask(token)).ToArray();
            if (capturedWidth < 1 || capturedHeight < 1 || captured.LongLength != (long)capturedWidth * capturedHeight * 4)
                throw new IOException("The live wall did not render to a valid screenshot.");
        }
        finally
        {
            if (suppressedWeather) captureSurface.SuppressWeatherForCapture(false);
            if (suppressedLiveTiles) captureSurface.SuppressLiveTilesForCapture(false);
            if (suppressedToasts) captureSurface.SuppressToastNotificationsForCapture(false);
        }

        var scaleX = capturedWidth / fullWidth;
        var scaleY = capturedHeight / fullHeight;
        var surfaceOrigin = captureSurface.TransformToVisual(captureRoot).TransformPoint(new Windows.Foundation.Point(0, 0));
        var scrollOrigin = captureScroll.TransformToVisual(captureRoot).TransformPoint(new Windows.Foundation.Point(0, 0));
        var clipLeft = Math.Max(0, scrollOrigin.X);
        var clipTop = Math.Max(0, scrollOrigin.Y);
        var clipRight = Math.Min(fullWidth, scrollOrigin.X + captureScroll.ActualWidth);
        var clipBottom = Math.Min(fullHeight, scrollOrigin.Y + captureScroll.ActualHeight);

        var selectedIds = snapshot.Content.Members.Select(member => member.Id).ToHashSet(StringComparer.Ordinal);
        var groupsById = original.Lanes.SelectMany(lane => lane.Groups).ToDictionary(group => group.Id, StringComparer.Ordinal);
        var redactedRects = new List<(int X, int Y, int Width, int Height)>();
        foreach (var placedGroup in geometry.Groups)
        {
            if (!groupsById.TryGetValue(placedGroup.GroupId, out var model)) continue;
            if (model.IsAutomatic)
            {
                var membersTop = placedGroup.TitleBounds.Y + placedGroup.TitleBounds.Height + _metrics.TitleToMembersGap;
                var membersHeight = placedGroup.Bounds.Y + placedGroup.Bounds.Height - membersTop;
                if (membersHeight > 0.5)
                    AddRedactedRect(new DipRect(placedGroup.Bounds.X, membersTop, placedGroup.Bounds.Width, membersHeight));
                continue;
            }
            foreach (var placedMember in placedGroup.Members)
            {
                if (!selectedIds.Contains(placedMember.MemberId))
                    AddRedactedRect(placedMember.Bounds);
            }
        }

        void AddRedactedRect(DipRect rect)
        {
            var rLeft = Math.Max(clipLeft, rect.X + surfaceOrigin.X);
            var rTop = Math.Max(clipTop, rect.Y + surfaceOrigin.Y);
            var rRight = Math.Min(clipRight, rect.X + rect.Width + surfaceOrigin.X);
            var rBottom = Math.Min(clipBottom, rect.Y + rect.Height + surfaceOrigin.Y);
            if (rRight <= rLeft || rBottom <= rTop) return;

            var left = Math.Clamp((int)Math.Floor(rLeft * scaleX), 0, capturedWidth);
            var top = Math.Clamp((int)Math.Floor(rTop * scaleY), 0, capturedHeight);
            var right = Math.Clamp((int)Math.Ceiling(rRight * scaleX), left, capturedWidth);
            var bottom = Math.Clamp((int)Math.Ceiling(rBottom * scaleY), top, capturedHeight);
            if (right > left && bottom > top)
                redactedRects.Add((left, top, right - left, bottom - top));
        }

        var settings = snapshot.PreviewSettings;
        var darkTheme = settings.ThemeMode switch
        {
            WallThemeMode.Dark => true,
            WallThemeMode.Light => false,
            _ => WallRoot.ActualTheme == ElementTheme.Dark,
        };
        var highContrast = _accessibilitySettings.HighContrast;
        var backgroundColor = highContrast
            ? _appearanceSettings.GetColorValue(UIColorType.Background)
            : settings.BackgroundMode == WallBackgroundMode.SolidColor
                ? WallBackdrop.ResolveSolidColor(settings.BackgroundColor)
                : WallBackdrop.SolidBackgroundColor(darkTheme);
        var (backgroundFrame, backgroundSourceBounds) = ResolveOpaqueLiveBackdrop(secondary, settings, darkTheme, highContrast, token);
        RectInt32? clientScreenRect = null;
        if (backgroundSourceBounds is not null)
        {
            var hwnd = secondary?.WindowHandle ?? WinRT.Interop.WindowNative.GetWindowHandle(this);
            var origin = new CursorPoint();
            if (ClientToScreen(hwnd, ref origin) && Win32Api.GetClientRect(hwnd, out var client) &&
                client.Right > client.Left && client.Bottom > client.Top)
                clientScreenRect = new RectInt32(origin.X, origin.Y, client.Right - client.Left, client.Bottom - client.Top);
        }
        var cornerRadiusPx = settings.VisualStyle == WallVisualStyle.Win11 ? (float)(4.0 * scaleX) : 0f;
        var mosaicCellPx = Math.Max(4, (int)Math.Round(12.0 * scaleX));
        var blurPadPx = Math.Max(2, (int)Math.Round(4.0 * scaleX));
        var blurSigmaPx = Math.Clamp(6.0 * scaleX, 1.5, 24.0);
        var clipMinX = Math.Clamp((int)Math.Floor(clipLeft * scaleX), 0, capturedWidth);
        var clipMinY = Math.Clamp((int)Math.Floor(clipTop * scaleY), 0, capturedHeight);
        var clipMaxX = Math.Clamp((int)Math.Ceiling(clipRight * scaleX), clipMinX, capturedWidth);
        var clipMaxY = Math.Clamp((int)Math.Ceiling(clipBottom * scaleY), clipMinY, capturedHeight);

        var jpeg = await Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            var composed = ComposeOpaqueBackground(capturedWidth, capturedHeight, backgroundColor,
                backgroundFrame, backgroundSourceBounds, clientScreenRect);
            AlphaCompositeOverOpaque(captured, capturedWidth, 0, 0, composed, capturedWidth, capturedHeight);
            if (redactedRects.Count > 0)
                ApplyMosaicAndPaddedBlur(composed, capturedWidth, capturedHeight, redactedRects,
                    clipMinX, clipMinY, clipMaxX, clipMaxY, mosaicCellPx, blurPadPx, blurSigmaPx, darkTheme, cornerRadiusPx, token);
            return await EncodePackagePreviewJpegAsync(composed, capturedWidth, capturedHeight, token).ConfigureAwait(false);
        }, token);

        return new(jpeg, []);
    }

    private (DecodedImageFrame? Frame, RectInt32? SourceBounds) ResolveOpaqueLiveBackdrop(
        SecondaryWallWindow? secondary, WallSettings settings, bool darkTheme, bool highContrast, CancellationToken token)
    {
        if (highContrast) return (null, null);
        if (settings.BackgroundMode == WallBackgroundMode.Custom)
            return (!_appearanceSettings.AdvancedEffectsEnabled ? null : _backgroundFrame, null);
        if (!_appearanceSettings.AdvancedEffectsEnabled) return (null, null);

        if (settings.BackgroundMode == WallBackgroundMode.Acrylic)
        {
            if (secondary is not null)
            {
                var sec = secondary.TryGetOpaqueAcrylicBackdrop(darkTheme, token);
                return sec is { } s ? (s.Image, s.Bounds) : (null, null);
            }
            if (HasValidSnapshot && _snapshotFrame is { } frame && _snapshotCaptureGeometry is { } geom &&
                _snapshotKey?.Recipe is { EffectiveOpacity: >= 0.999 })
                return (frame, new RectInt32(geom.X, geom.Y, geom.W, geom.H));
            if (_snapshotCapture is { } capture && _snapshotCaptureGeometry is { } captureGeom)
            {
                var recipe = _wallBackdrop.SnapshotRecipe(darkTheme) ?? _snapshotKey?.Recipe ??
                    _wallBackdrop.PrepareHiddenSnapshotRecipe(darkTheme);
                if (recipe is not null)
                {
                    var opaqueAcrylic = DesktopBackdropSnapshot.BlurAndTint(capture,
                        recipe.Value with { EffectiveOpacity = 1.0 }, token);
                    return (opaqueAcrylic, new RectInt32(captureGeom.X, captureGeom.Y, captureGeom.W, captureGeom.H));
                }
            }
            return (null, null);
        }

        if (settings.BackgroundMode == WallBackgroundMode.Mica)
        {
            var micaBounds = secondary?.DisplayBounds ?? PrimaryMicaBounds;
            var mica = FindMicaWallpaperFrame(micaBounds);
            return mica is not null ? (mica.Image, mica.Bounds) : (null, null);
        }

        return (null, null);
    }

    private static byte[] ComposeOpaqueBackground(int width, int height, Color solidColor,
        DecodedImageFrame? backgroundFrame, RectInt32? sourceBounds, RectInt32? clientScreenRect)
    {
        var output = new byte[checked(width * height * 4)];
        if (backgroundFrame is { Width: > 0, Height: > 0 } frame &&
            frame.BgraPremultiplied.Length == (long)frame.Width * frame.Height * 4)
        {
            var src = frame.BgraPremultiplied.Span;
            var srcW = frame.Width;
            var srcH = frame.Height;

            double mapOriginX, mapOriginY, mapScaleX, mapScaleY;
            if (sourceBounds is { Width: > 0, Height: > 0 } sb && clientScreenRect is { Width: > 0, Height: > 0 } cr)
            {
                var framePerScreenX = (double)srcW / sb.Width;
                var framePerScreenY = (double)srcH / sb.Height;
                mapOriginX = (cr.X - sb.X) * framePerScreenX;
                mapOriginY = (cr.Y - sb.Y) * framePerScreenY;
                mapScaleX = (cr.Width * framePerScreenX) / width;
                mapScaleY = (cr.Height * framePerScreenY) / height;
            }
            else
            {
                var coverScale = Math.Max((double)width / srcW, (double)height / srcH);
                var scaledW = srcW * coverScale;
                var scaledH = srcH * coverScale;
                var invScale = 1.0 / coverScale;
                mapOriginX = (scaledW - width) * 0.5 * invScale;
                mapOriginY = (scaledH - height) * 0.5 * invScale;
                mapScaleX = invScale;
                mapScaleY = invScale;
            }

            for (var y = 0; y < height; y++)
            {
                var sy = Math.Clamp(mapOriginY + (y + 0.5) * mapScaleY - 0.5, 0, srcH - 1);
                var y0 = (int)Math.Floor(sy);
                var y1 = Math.Min(y0 + 1, srcH - 1);
                var fy = (float)(sy - y0);
                var row0 = y0 * srcW;
                var row1 = y1 * srcW;
                var dstRow = y * width;

                for (var x = 0; x < width; x++)
                {
                    var sx = Math.Clamp(mapOriginX + (x + 0.5) * mapScaleX - 0.5, 0, srcW - 1);
                    var x0 = (int)Math.Floor(sx);
                    var x1 = Math.Min(x0 + 1, srcW - 1);
                    var fx = (float)(sx - x0);

                    var i00 = (row0 + x0) * 4;
                    var i10 = (row0 + x1) * 4;
                    var i01 = (row1 + x0) * 4;
                    var i11 = (row1 + x1) * 4;

                    var w00 = (1f - fx) * (1f - fy);
                    var w10 = fx * (1f - fy);
                    var w01 = (1f - fx) * fy;
                    var w11 = fx * fy;

                    var b = src[i00] * w00 + src[i10] * w10 + src[i01] * w01 + src[i11] * w11;
                    var g = src[i00 + 1] * w00 + src[i10 + 1] * w10 + src[i01 + 1] * w01 + src[i11 + 1] * w11;
                    var r = src[i00 + 2] * w00 + src[i10 + 2] * w10 + src[i01 + 2] * w01 + src[i11 + 2] * w11;
                    var a = src[i00 + 3] * w00 + src[i10 + 3] * w10 + src[i01 + 3] * w01 + src[i11 + 3] * w11;
                    var invA = 1f - Math.Clamp(a, 0f, 255f) / 255f;

                    var dst = (dstRow + x) * 4;
                    output[dst] = (byte)Math.Clamp((int)(b + solidColor.B * invA + 0.5f), 0, 255);
                    output[dst + 1] = (byte)Math.Clamp((int)(g + solidColor.G * invA + 0.5f), 0, 255);
                    output[dst + 2] = (byte)Math.Clamp((int)(r + solidColor.R * invA + 0.5f), 0, 255);
                    output[dst + 3] = 255;
                }
            }
            return output;
        }

        for (var i = 0; i < output.Length; i += 4)
        {
            output[i] = solidColor.B;
            output[i + 1] = solidColor.G;
            output[i + 2] = solidColor.R;
            output[i + 3] = 255;
        }
        return output;
    }

    private static void AlphaCompositeOverOpaque(byte[] src, int srcStridePixels, int cropX, int cropY,
        byte[] dst, int width, int height)
    {
        for (var y = 0; y < height; y++)
        {
            var srcRow = (cropY + y) * srcStridePixels + cropX;
            var dstRow = y * width;
            for (var x = 0; x < width; x++)
            {
                var si = (srcRow + x) * 4;
                var a = src[si + 3];
                if (a == 0) continue;
                var di = (dstRow + x) * 4;
                if (a == 255)
                {
                    dst[di] = src[si];
                    dst[di + 1] = src[si + 1];
                    dst[di + 2] = src[si + 2];
                    dst[di + 3] = 255;
                    continue;
                }
                var invA = 255 - a;
                dst[di] = (byte)Math.Min(255, src[si] + (dst[di] * invA + 127) / 255);
                dst[di + 1] = (byte)Math.Min(255, src[si + 1] + (dst[di + 1] * invA + 127) / 255);
                dst[di + 2] = (byte)Math.Min(255, src[si + 2] + (dst[di + 2] * invA + 127) / 255);
                dst[di + 3] = 255;
            }
        }
    }

    private static void ApplyMosaicAndPaddedBlur(byte[] pixels, int imageWidth, int imageHeight,
        IReadOnlyList<(int X, int Y, int Width, int Height)> rects,
        int clipMinX, int clipMinY, int clipMaxX, int clipMaxY,
        int mosaicCellPx, int padPx, double sigmaPx, bool darkTheme, float cornerRadiusPx, CancellationToken token)
    {
        var veilShade = darkTheme ? 32f : 242f;
        const float veilAlpha = 0.13f;
        const float invVeil = 1f - veilAlpha;

        // Pass 1: Cover each subject rect with block-averaged mosaic + subtle theme blend.
        foreach (var (rectX, rectY, rectW, rectH) in rects)
        {
            token.ThrowIfCancellationRequested();
            if (rectW <= 0 || rectH <= 0) continue;

            var cols = Math.Max(2, (int)Math.Round((double)rectW / mosaicCellPx));
            var rows = Math.Max(2, (int)Math.Round((double)rectH / mosaicCellPx));
            var cellColors = new (byte B, byte G, byte R)[cols * rows];
            for (var cy = 0; cy < rows; cy++)
            {
                var sy0 = rectY + (int)Math.Floor((double)cy * rectH / rows);
                var sy1 = Math.Clamp(rectY + (int)Math.Ceiling((double)(cy + 1) * rectH / rows), sy0 + 1, imageHeight);
                sy0 = Math.Clamp(sy0, 0, imageHeight - 1);
                for (var cx = 0; cx < cols; cx++)
                {
                    var sx0 = rectX + (int)Math.Floor((double)cx * rectW / cols);
                    var sx1 = Math.Clamp(rectX + (int)Math.Ceiling((double)(cx + 1) * rectW / cols), sx0 + 1, imageWidth);
                    sx0 = Math.Clamp(sx0, 0, imageWidth - 1);
                    long sumB = 0, sumG = 0, sumR = 0;
                    var count = 0;
                    for (var y = sy0; y < sy1; y++)
                    {
                        var row = y * imageWidth;
                        for (var x = sx0; x < sx1; x++)
                        {
                            var idx = (row + x) * 4;
                            sumB += pixels[idx];
                            sumG += pixels[idx + 1];
                            sumR += pixels[idx + 2];
                            count++;
                        }
                    }
                    var b = (byte)Math.Clamp((int)((sumB / (float)count) * invVeil + veilShade * veilAlpha + 0.5f), 0, 255);
                    var g = (byte)Math.Clamp((int)((sumG / (float)count) * invVeil + veilShade * veilAlpha + 0.5f), 0, 255);
                    var r = (byte)Math.Clamp((int)((sumR / (float)count) * invVeil + veilShade * veilAlpha + 0.5f), 0, 255);
                    cellColors[cy * cols + cx] = (b, g, r);
                }
            }

            var radius = Math.Min(cornerRadiusPx, Math.Min(rectW, rectH) * 0.5f);
            var halfW = rectW * 0.5f;
            var halfH = rectH * 0.5f;
            var innerHalfW = Math.Max(0f, halfW - radius);
            var innerHalfH = Math.Max(0f, halfH - radius);

            for (var y = 0; y < rectH; y++)
            {
                var cy = Math.Clamp((int)((double)y * rows / rectH), 0, rows - 1);
                var dstRow = (rectY + y) * imageWidth + rectX;
                var py = MathF.Abs(y + 0.5f - halfH);
                for (var x = 0; x < rectW; x++)
                {
                    var px = MathF.Abs(x + 0.5f - halfW);
                    var qx = px - innerHalfW;
                    var qy = py - innerHalfH;
                    var sdf = MathF.Sqrt(MathF.Max(qx, 0f) * MathF.Max(qx, 0f) + MathF.Max(qy, 0f) * MathF.Max(qy, 0f))
                        + MathF.Min(MathF.Max(qx, qy), 0f) - radius;
                    if (sdf > 0.5f) continue;

                    var cx = Math.Clamp((int)((double)x * cols / rectW), 0, cols - 1);
                    var (b, g, r) = cellColors[cy * cols + cx];
                    var di = (dstRow + x) * 4;
                    var coverage = Math.Clamp(0.5f - sdf, 0f, 1f);
                    if (coverage >= 0.999f)
                    {
                        pixels[di] = b;
                        pixels[di + 1] = g;
                        pixels[di + 2] = r;
                    }
                    else
                    {
                        var invCov = 1f - coverage;
                        pixels[di] = (byte)Math.Clamp((int)(b * coverage + pixels[di] * invCov + 0.5f), 0, 255);
                        pixels[di + 1] = (byte)Math.Clamp((int)(g * coverage + pixels[di + 1] * invCov + 0.5f), 0, 255);
                        pixels[di + 2] = (byte)Math.Clamp((int)(r * coverage + pixels[di + 2] * invCov + 0.5f), 0, 255);
                    }
                }
            }
        }

        // Pass 2: Small-radius separable Gaussian blur over an expanded (+padPx) rect,
        // feathered across the outer pad ring so mosaic edges melt softly without smudging neighbors.
        var blurRadius = Math.Max(1, (int)Math.Ceiling(sigmaPx * 2.5));
        var kernel = new float[blurRadius * 2 + 1];
        var kernelSum = 0d;
        for (var i = -blurRadius; i <= blurRadius; i++)
            kernelSum += kernel[i + blurRadius] = (float)Math.Exp(-(i * (double)i) / (2 * sigmaPx * sigmaPx));
        for (var i = 0; i < kernel.Length; i++) kernel[i] = (float)(kernel[i] / kernelSum);

        var sourceSnapshot = (byte[])pixels.Clone();
        foreach (var (rectX, rectY, rectW, rectH) in rects)
        {
            token.ThrowIfCancellationRequested();
            if (rectW <= 0 || rectH <= 0) continue;

            var ex0 = Math.Max(clipMinX, rectX - padPx);
            var ey0 = Math.Max(clipMinY, rectY - padPx);
            var ex1 = Math.Min(clipMaxX, rectX + rectW + padPx);
            var ey1 = Math.Min(clipMaxY, rectY + rectH + padPx);
            if (ex1 <= ex0 || ey1 <= ey0) continue;

            var sx0 = Math.Max(0, ex0 - blurRadius);
            var sy0 = Math.Max(0, ey0 - blurRadius);
            var sx1 = Math.Min(imageWidth, ex1 + blurRadius);
            var sy1 = Math.Min(imageHeight, ey1 + blurRadius);
            var sw = sx1 - sx0;
            var sh = sy1 - sy0;

            var horiz = new float[sw * sh * 3];
            for (var y = 0; y < sh; y++)
            {
                var srcRow = (sy0 + y) * imageWidth;
                var dstRow = y * sw;
                for (var x = 0; x < sw; x++)
                {
                    float b = 0, g = 0, r = 0;
                    for (var k = -blurRadius; k <= blurRadius; k++)
                    {
                        var sampleX = Math.Clamp(sx0 + x + k, 0, imageWidth - 1);
                        var si = (srcRow + sampleX) * 4;
                        var w = kernel[k + blurRadius];
                        b += sourceSnapshot[si] * w;
                        g += sourceSnapshot[si + 1] * w;
                        r += sourceSnapshot[si + 2] * w;
                    }
                    var hi = (dstRow + x) * 3;
                    horiz[hi] = b;
                    horiz[hi + 1] = g;
                    horiz[hi + 2] = r;
                }
            }

            for (var y = ey0; y < ey1; y++)
            {
                var dyOut = Math.Max(0, Math.Max(rectY - y, y - (rectY + rectH - 1)));
                var py = y - sy0;
                var dstRow = y * imageWidth;
                for (var x = ex0; x < ex1; x++)
                {
                    var dxOut = Math.Max(0, Math.Max(rectX - x, x - (rectX + rectW - 1)));
                    var dist = MathF.Sqrt(dxOut * dxOut + dyOut * dyOut);
                    if (dist >= padPx) continue;

                    float mask;
                    if (dist <= 0f) mask = 1f;
                    else
                    {
                        var t = 1f - dist / padPx;
                        mask = t * t * (3f - 2f * t);
                    }

                    var px = x - sx0;
                    float b = 0, g = 0, r = 0;
                    for (var k = -blurRadius; k <= blurRadius; k++)
                    {
                        var sampleY = Math.Clamp(py + k, 0, sh - 1);
                        var hi = (sampleY * sw + px) * 3;
                        var w = kernel[k + blurRadius];
                        b += horiz[hi] * w;
                        g += horiz[hi + 1] * w;
                        r += horiz[hi + 2] * w;
                    }

                    var di = (dstRow + x) * 4;
                    if (mask >= 0.999f)
                    {
                        pixels[di] = (byte)Math.Clamp((int)(b + 0.5f), 0, 255);
                        pixels[di + 1] = (byte)Math.Clamp((int)(g + 0.5f), 0, 255);
                        pixels[di + 2] = (byte)Math.Clamp((int)(r + 0.5f), 0, 255);
                    }
                    else
                    {
                        var invMask = 1f - mask;
                        pixels[di] = (byte)Math.Clamp((int)(b * mask + pixels[di] * invMask + 0.5f), 0, 255);
                        pixels[di + 1] = (byte)Math.Clamp((int)(g * mask + pixels[di + 1] * invMask + 0.5f), 0, 255);
                        pixels[di + 2] = (byte)Math.Clamp((int)(r * mask + pixels[di + 2] * invMask + 0.5f), 0, 255);
                    }
                }
            }
        }
    }

    // Fallback used only when `--export` is invoked from CLI while the main wall is hidden.
    private async Task<PackagePreviewResult> RenderHiddenWallFallbackPreviewAsync(WallDocument original,
        WallPackageSnapshot snapshot, double rasterScale, CancellationToken token)
    {
        const int maximumPixelEdge = 4096;
        var projection = snapshot.Content.ToDocument();
        var lanes = projection.Lanes;
        if (snapshot.Content.HasRecentlyUsedGroup || snapshot.Content.HasRecentlyAddedGroup)
            lanes = WallSurface.InsertAutomaticPreviewGroups(lanes, original,
                snapshot.Content.HasRecentlyUsedGroup, snapshot.Content.HasRecentlyAddedGroup, singleColumn: false);
        var geometry = snapshot.Content.HasRecentlyUsedGroup || snapshot.Content.HasRecentlyAddedGroup
            ? WallLayoutEngine.MeasureSource(lanes, _metrics)
            : WallLayoutEngine.Measure(projection, _metrics);
        var groups = lanes.SelectMany(lane => lane.Groups).ToDictionary(group => group.Id, StringComparer.Ordinal);
        var projectedMembers = groups.Values.SelectMany(group => group.Members).ToDictionary(member => member.Id, StringComparer.Ordinal);
        var externalFrames = new Dictionary<string, (WallMember Member, PuzzleFrame Frame)>(StringComparer.Ordinal);
        foreach (var member in original.EnumerateAllMembers())
            if (projectedMembers.TryGetValue(member.Id, out var exported) &&
                exported.Images is { Kind: MemberImageSourceKind.Folder, ManagedGallery: null, Path: not null } &&
                StringComparer.OrdinalIgnoreCase.Equals(exported.Images.Path, member.Images.Path) &&
                _puzzles.PreparedExternalFrameFor(member) is { } frame)
                externalFrames.Add(member.Id, (member, frame));

        var originX = geometry.Groups.Min(group => group.Bounds.X) - _metrics.Margin;
        var originY = geometry.Groups.Min(group => group.Bounds.Y) - _metrics.Margin;
        var width = geometry.Groups.Max(group => group.Bounds.X + group.Bounds.Width) + _metrics.Margin - originX;
        var height = geometry.Groups.Max(group => group.Bounds.Y + group.Bounds.Height) + _metrics.Margin - originY;
        var longEdge = Math.Max(width, height);
        var pixelEdge = Math.Clamp((int)Math.Ceiling(longEdge * rasterScale), 1, maximumPixelEdge);
        var outputScale = Math.Min(1, pixelEdge / (longEdge * rasterScale));
        var settings = snapshot.PreviewSettings;
        var theme = settings.ThemeMode switch
        {
            WallThemeMode.Dark => ElementTheme.Dark,
            WallThemeMode.Light => ElementTheme.Light,
            _ => WallRoot.ActualTheme,
        };
        var background = _accessibilitySettings.HighContrast ? _appearanceSettings.GetColorValue(UIColorType.Background)
            : settings.BackgroundMode == WallBackgroundMode.SolidColor ? WallBackdrop.ResolveSolidColor(settings.BackgroundColor)
            : WallBackdrop.SolidBackgroundColor(theme == ElementTheme.Dark);
        var scene = new Canvas
        {
            Width = width, Height = height, RequestedTheme = theme, IsHitTestVisible = false,
            Background = new SolidColorBrush(background),
        };
        var instant = DateTimeOffset.Now;
        foreach (var group in geometry.Groups)
        {
            var titleBounds = WallGroupVisualFactory.TitleControlBounds(group.TitleBounds, _metrics.TitleInteractionHeight);
            var title = WallGroupVisualFactory.Label(WallSurface.GroupTitle(groups[group.GroupId]), titleBounds.Width);
            title.Height = titleBounds.Height;
            title.Padding = new Thickness(5, 0, 0, 0);
            Place(title, titleBounds);

            foreach (var item in group.Members)
            {
                token.ThrowIfCancellationRequested();
                var member = projectedMembers[item.MemberId];
                FrameworkElement view;
                if (member is ClockMember clock)
                    view = new ClockMemberView(clock, _metrics, settings.VisualStyle, initialUtcNow: instant);
                else if (member is CalendarMember calendar)
                    view = WallMemberVisualFactory.CreateCalendar(calendar, _metrics, settings.VisualStyle, instant: instant);
                else if (member is WeatherMember weather)
                    view = WallMemberVisualFactory.CreateWeather(weather, _metrics, settings.VisualStyle);
                else if (member is SearchMember)
                    view = new SearchMemberView(settings.VisualStyle, interactive: false);
                else
                {
                    var frame = externalFrames.TryGetValue(member.Id, out var external)
                        ? await PrepareExternalPackagePreviewFrameAsync(external.Member, external.Frame, item.Bounds,
                            rasterScale, outputScale, token)
                        : await LoadPackagePreviewFrameAsync(snapshot, member, item.Bounds, rasterScale, outputScale,
                            theme == ElementTheme.Dark, token);
                    view = WallMemberVisualFactory.Create(member, frame, _metrics, rasterScale, settings.VisualStyle, interactive: false);
                }
                Place(view, item.Bounds);
            }
        }

        var captureRoot = _dialogHost?.PreviewSceneRoot ?? WallRoot;
        var offscreen = new Canvas
        {
            Width = 0, Height = 0, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
        };
        AutomationProperties.SetAccessibilityView(offscreen, AccessibilityView.Raw);
        Canvas.SetLeft(scene, -width - 1);
        offscreen.Children.Add(scene);
        var target = new RenderTargetBitmap();
        byte[] pixels;
        int pixelWidth, pixelHeight;
        captureRoot.Children.Add(offscreen);
        try
        {
            offscreen.UpdateLayout();
            await target.RenderAsync(scene, width >= height ? pixelEdge : 0, width < height ? pixelEdge : 0).AsTask(token);
            pixelWidth = target.PixelWidth;
            pixelHeight = target.PixelHeight;
            pixels = (await target.GetPixelsAsync().AsTask(token)).ToArray();
            if (pixelWidth < 1 || pixelHeight < 1 || pixels.LongLength != (long)pixelWidth * pixelHeight * 4 || pixels[3] == 0)
                throw new IOException("The selected wall did not render to an opaque screenshot.");
        }
        finally { captureRoot.Children.Remove(offscreen); }

        var jpeg = await Task.Run(() => EncodePackagePreviewJpegAsync(pixels, pixelWidth, pixelHeight, token), token);
        return new(jpeg, externalFrames.Values.Select(entry => entry.Frame.CanonicalPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());

        void Place(FrameworkElement element, DipRect area)
        {
            Canvas.SetLeft(element, area.X - originX);
            Canvas.SetTop(element, area.Y - originY);
            scene.Children.Add(element);
        }
    }

    private async Task<PuzzleFrame> PrepareExternalPackagePreviewFrameAsync(WallMember member, PuzzleFrame frame,
        DipRect bounds, double rasterScale, double outputScale, CancellationToken token)
    {
        var width = Math.Max(1, (int)Math.Ceiling(bounds.Width * rasterScale));
        var height = Math.Max(1, (int)Math.Ceiling(bounds.Height * rasterScale));
        var demand = ImageDecodeSizing.ForDisplay((int)frame.SourcePixels.Width, (int)frame.SourcePixels.Height,
            width, height, member.ImageDisplay);
        if (frame.SharpDecodedPixels.Width >= Math.Ceiling(demand.Width * outputScale) &&
            frame.SharpDecodedPixels.Height >= Math.Ceiling(demand.Height * outputScale)) return frame;
        var rendered = await _images.ReloadHeldOriginalFrameAsync(member, frame, width, height, token);
        return rendered.Frame ?? frame;
    }

    private Task<PuzzleFrame?> LoadPackagePreviewFrameAsync(WallPackageSnapshot snapshot, WallMember member,
        DipRect bounds, double rasterScale, double outputScale, bool darkTheme, CancellationToken token)
    {
        var source = member.Images;
        var width = Math.Max(1, (int)Math.Ceiling(bounds.Width * rasterScale));
        var height = Math.Max(1, (int)Math.Ceiling(bounds.Height * rasterScale));
        var blur = member.Visual.BackgroundMode == MemberBackgroundMode.Blur;
        if (source.IconSeries is { } series)
        {
            var frames = AutomaticIconSeriesRules.ActiveFrames(series, darkTheme);
            var selectedIndex = AutomaticIconSeriesRules.ActiveSelectedFrame(series, darkTheme);
            var request = ImageDecodeSizing.ForSeries(series, width, height, member.ImageDisplay, darkTheme);
            var media = frames[request.FrameIndex].Media;
            var selected = frames[selectedIndex];
            return _images.LoadPackagePreviewFrameAsync(snapshot, media, request.Width, request.Height, outputScale, blur, null,
                new PixelSize(selected.Width, selected.Height), token);
        }

        var original = (!darkTheme && source.ResponsiveMode == ResponsiveAppearanceMode.LightAndDark &&
            source.AppearanceVariants is { } variants &&
            variants.TryGetValue(AppearanceVariantKeys.Light, out var lightVariant) &&
            lightVariant.Media is { } lightMedia)
            ? lightMedia
            : source.Media ?? (source.ManagedGallery is { } gallery
                ? snapshot.FirstPreviewGalleryFrame(gallery.ContentId) : null);
        return original is null ? Task.FromResult<PuzzleFrame?>(null)
            : _images.LoadPackagePreviewFrameAsync(snapshot, original, width, height, outputScale, blur, member.ImageDisplay, null, token);
    }

    private static async Task<byte[]> EncodePackagePreviewJpegAsync(byte[] pixels, int width, int height, CancellationToken token)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream).AsTask(token).ConfigureAwait(false);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
        var jpeg = new byte[checked((int)stream.Size)];
        stream.Seek(0);
        using var input = stream.AsStreamForRead();
        await input.ReadExactlyAsync(jpeg, token).ConfigureAwait(false);
        return jpeg;
    }
}
