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
using TileWall.Views;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI.ViewManagement;

namespace TileWall;

public sealed partial class MainWindow
{
    private sealed record PackagePreviewResult(byte[] Jpeg, IReadOnlyList<string> ProtectedSourcePaths);

    private async Task<PackagePreviewResult> RenderPackagePreviewAsync(WallPackageSnapshot snapshot, double rasterScale,
        CancellationToken token)
    {
        const int maximumPixelEdge = 4096;
        token.ThrowIfCancellationRequested();
        var original = Document;
        if (original.Generation != snapshot.Generation) throw new ImportSourceChangedException("The export source changed.");

        var projection = snapshot.Content.ToDocument();
        var lanes = projection.Lanes;
        if (snapshot.Content.HasRecentlyUsedGroup)
            lanes = WallSurface.AppendAutomaticPreviewGroup(lanes, StartGroupKind.RecentlyUsed);
        if (snapshot.Content.HasRecentlyAddedGroup)
            lanes = WallSurface.AppendAutomaticPreviewGroup(lanes, StartGroupKind.RecentlyAdded);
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

        // Crop only outside the projected content. The full group bounds include
        // retained rows and the original relative offsets between used lanes.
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

        // The existing import dialog also supports exports while the main wall is
        // hidden. Its attached offscreen scene has no layout size or input surface.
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
            // Providing one dimension lets XAML keep the native aspect ratio.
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
            // Keep the selected native frame as the geometry reference. Lower the
            // raster work after choosing the icon variant that the wall would show.
            var frames = AutomaticIconSeriesRules.ActiveFrames(series, darkTheme);
            var selectedIndex = AutomaticIconSeriesRules.ActiveSelectedFrame(series, darkTheme);
            var request = ImageDecodeSizing.ForSeries(series, width, height, member.ImageDisplay, darkTheme);
            var media = frames[request.FrameIndex].Media;
            var selected = frames[selectedIndex];
            return _images.LoadPackagePreviewFrameAsync(snapshot, media, request.Width, request.Height, outputScale, blur, null,
                new PixelSize(selected.Width, selected.Height), token);
        }

        var original = source.Media ?? (source.ManagedGallery is { } gallery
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
