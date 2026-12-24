using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TileWall.Core.Entries;
using TileWall.Core.Imaging;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Graphics;
using Windows.Foundation;

namespace TileWall.Views;

internal sealed partial class GroupEditorDialog
{
    private Pointer? _pointer;
    private Point _pressedAt;
    private WallMember? _pressedMember;
    private IReadOnlyList<WallMember>? _dropPreview;
    private Rect? _marquee;
    private bool _removeFromSelection, _dragging;
    private XamlRoot? _previewRoot;
    private double _previewScale;
    private bool _previewThemeDark = true;
    private bool _previewFramesQueued;
    private readonly Dictionary<string, PreviewRequest> _previewRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (PreviewDemand Demand, PuzzleFrame? Frame)> _settledPreviewFrames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MemberTile> _previewTiles = new(StringComparer.Ordinal);
    private Border? _marqueeBorder;

    private bool EffectivePreviewThemeDark => _preview.ActualTheme != ElementTheme.Light;

    private sealed record PreviewRequest(PreviewDemand Demand, CancellationTokenSource Cancellation);
    private readonly record struct PreviewDemand(MemberImageSource Source, ManagedEntryReference? Entry,
        MemberResourceOrigin Origin, string? Target, MemberImageDisplay Display, bool NeedsBlur, bool ThemeDark,
        string? GalleryImage, IReadOnlyList<EntryChange> EntryChanges, IReadOnlyList<PreparedMediaAsset> Assets,
        SharedMemberEditorDialog? Detail, long DetailSourceRevision, double Scale, int Width, int Height);

    private void ObservePreviewRoot()
    {
        _previewRoot = _dialog.XamlRoot;
        _previewScale = _previewRoot?.RasterizationScale ?? 1;
        _previewThemeDark = EffectivePreviewThemeDark;
        if (_previewRoot is not null) _previewRoot.Changed += OnPreviewRootChanged;
        _preview.ActualThemeChanged += OnPreviewThemeChanged;
        RefreshPreview();
    }

    private void OnPreviewRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_closing || _previewScale == sender.RasterizationScale) return;
        _previewScale = sender.RasterizationScale;
        RefreshPreview();
    }

    private void OnPreviewThemeChanged(FrameworkElement sender, object args)
    {
        if (_closing) return;
        var dark = EffectivePreviewThemeDark;
        if (_previewThemeDark == dark) return;
        _previewThemeDark = dark;
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        var members = _dropPreview ?? Members();
        _preview.Width = _metrics.LaneWidth;
        var rows = Math.Max(_group.ReservedRows ?? 0, members.Select(member => member.LocalBounds.Bottom).DefaultIfEmpty().Max());
        _preview.Height = _metrics.HeightOf(Math.Max(5, rows + 1));
        var scale = _dialog.XamlRoot?.RasterizationScale ?? 1;
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var layoutMember in members)
        {
            var detail = _details.GetValueOrDefault(layoutMember.Id);
            var member = detail is null ? layoutMember : MergeDetailMember(layoutMember, detail.EmbeddedOriginal, detail.EmbeddedDraft);
            var draft = _drafts[member.Id];
            var frame = detail is null ? draft.Frame : detail.DraftFrame;
            if (detail is not null && _settledPreviewFrames.TryGetValue(member.Id, out var settled) &&
                settled.Frame is { } prepared && settled.Demand == GetPreviewDemand(draft, member, detail))
                frame = prepared;
            var rect = _metrics.MemberRect(member.LocalBounds, 0, 0);
            var title = WallMemberVisualFactory.ResolveTitle(member);
            if (!_previewTiles.TryGetValue(member.Id, out var tile))
            {
                tile = new MemberTile(null, null, _metrics, _settings.VisualStyle, scale,
                    hideWeatherLocation: false, shell: MemberTileShell.Grid, contentMode: MemberTileContentMode.Batch);
                _previewTiles.Add(member.Id, tile);
                _preview.Children.Add(tile.Root);
            }
            live.Add(member.Id);
            tile.Apply(member, title, null, null, rect.Width, rect.Height, true, null);
            tile.SetSelected(_selected.Contains(member.Id));
            tile.SetFrame(frame);
            AutomationProperties.SetAutomationId(tile.Root, $"batch-member-{member.Id}");
            UpdateDetailTitle(member.Id, title);
            Canvas.SetLeft(tile.Root, rect.X);
            Canvas.SetTop(tile.Root, rect.Y);
        }
        foreach (var id in _previewTiles.Keys.Where(id => !live.Contains(id)).ToArray())
        {
            var tile = _previewTiles[id];
            _previewTiles.Remove(id);
            _preview.Children.Remove(tile.Root);
            tile.Release();
        }
        if (_marqueeBorder is not null)
        {
            _preview.Children.Remove(_marqueeBorder);
            _marqueeBorder = null;
        }
        if (_marquee is { } area)
        {
            var accent = WallSurface.SystemAccentColor();
            var border = new Border
            {
                Width = area.Width, Height = area.Height, BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(accent),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(36, accent.R, accent.G, accent.B)),
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(border, area.X);
            Canvas.SetTop(border, area.Y);
            _preview.Children.Add(border);
            _marqueeBorder = border;
        }
        QueuePreviewFrames();
    }

    private void QueuePreviewFrames()
    {
        if (_closing || _previewRoot is null || _previewFramesQueued) return;
        _previewFramesQueued = _dialog.DispatcherQueue.TryEnqueue(() =>
        {
            _previewFramesQueued = false;
            if (!_closing) PreparePreviewFrames();
        });
    }

    private void PreparePreviewFrames()
    {
        foreach (var draft in _drafts.Values.ToArray())
        {
            var id = draft.Member.Id;
            var detail = _details.GetValueOrDefault(id);
            var member = detail is null ? draft.Member : MergeDetailMember(draft.Member, detail.EmbeddedOriginal, detail.EmbeddedDraft);
            var frame = detail is null ? draft.Frame : detail.DraftFrame;
            var demand = GetPreviewDemand(draft, member, detail);
            if (_previewRequests.TryGetValue(id, out var current) && current.Demand == demand) continue;
            CancelPreviewRequest(id);
            if (member is not (TileMember or PuzzleMember) || demand.Source.Kind == MemberImageSourceKind.None ||
                detail is not null && frame is not null && DetailCoversDemand(member, detail.EmbeddedDraft, frame, demand) ||
                _settledPreviewFrames.TryGetValue(id, out var settled) && settled.Demand == demand ||
                frame is not null && FrameCoversDemand(frame, demand)) continue;

            var request = new PreviewRequest(demand, CancellationTokenSource.CreateLinkedTokenSource(_previewLifetime.Token));
            _previewRequests.Add(id, request);
            _ = LoadPreviewFrameAsync(draft with { Member = member, Frame = frame }, request);
        }
    }

    private PreviewDemand GetPreviewDemand(GroupEditorDraft draft, WallMember member, SharedMemberEditorDialog? detail)
    {
        var scale = _previewRoot?.RasterizationScale ?? 1;
        var rect = _metrics.MemberRect(member.LocalBounds, 0, 0);
        var galleryImage = member.Images.Kind == MemberImageSourceKind.Folder
            ? detail is null ? draft.Frame?.CanonicalPath : detail.EmbeddedGalleryImage : null;
        return new(member.Images, member.Entry, member.ResourceOrigin, member.TargetInput, member.ImageDisplay,
            member.Visual.BackgroundMode == MemberBackgroundMode.Blur, EffectivePreviewThemeDark, galleryImage,
            draft.EntryChanges, draft.Assets, detail, detail?.GallerySourceRevision ?? 0, scale,
            Math.Max(1, (int)Math.Ceiling(rect.Width * scale)), Math.Max(1, (int)Math.Ceiling(rect.Height * scale)));
    }

    private static bool DetailCoversDemand(WallMember member, WallMember detail, PuzzleFrame frame, PreviewDemand demand)
    {
        if (member.LocalBounds.Size != detail.LocalBounds.Size || member.ImageDisplay != detail.ImageDisplay ||
            (member.Visual.BackgroundMode == MemberBackgroundMode.Blur) != (detail.Visual.BackgroundMode == MemberBackgroundMode.Blur))
            return false;
        var effectiveDark = demand.ThemeDark || !demand.Source.IsResponsiveEnabled;
        if (demand.Source.Kind == MemberImageSourceKind.Automatic && frame.IsDarkTheme != effectiveDark)
            return false;
        if (demand.Source.Kind == MemberImageSourceKind.Single && HasManualLightVariant(demand.Source) &&
            frame.IsDarkTheme != effectiveDark)
            return false;
        return true;
    }

    private static bool HasManualLightVariant(MemberImageSource source) =>
        source.GetVariant(AppearanceVariantKeys.Light) is { } light &&
        (light.Media is not null || !string.IsNullOrWhiteSpace(light.Path));

    private static bool FrameCoversDemand(PuzzleFrame frame, PreviewDemand demand)
    {
        if (demand.NeedsBlur && frame.BlurredUnderfill is null) return false;
        var effectiveDark = demand.ThemeDark || !demand.Source.IsResponsiveEnabled;
        if (demand.Source.Kind == MemberImageSourceKind.Automatic)
        {
            if (frame.IsDarkTheme != effectiveDark) return false;
            if (demand.Source.IconSeries is not { } series) return false;
            var frames = AutomaticIconSeriesRules.ActiveFrames(series, effectiveDark);
            var native = ImageDecodeSizing.ForSeries(series, demand.Width, demand.Height, demand.Display, effectiveDark);
            var expectsBundledLight = !effectiveDark && demand.Origin == MemberResourceOrigin.Local &&
                series.LightFrames is null && WallImageService.HasBundledLightVariantStatic(series.Identity);
            return (expectsBundledLight || frame.AutomaticDisplayMedia == frames[native.FrameIndex].Media) &&
                frame.SharpDecodedPixels.Width + 1 >= native.Width && frame.SharpDecodedPixels.Height + 1 >= native.Height;
        }
        if (demand.Source.Kind == MemberImageSourceKind.Single)
        {
            var hasLight = HasManualLightVariant(demand.Source);
            if (hasLight && frame.IsDarkTheme != effectiveDark) return false;
            var activeMedia = !effectiveDark && hasLight
                ? demand.Source.GetVariant(AppearanceVariantKeys.Light)?.Media
                : demand.Source.Media;
            if (activeMedia is not null && frame.Original is { } orig && orig.Media != activeMedia) return false;
        }
        var size = ImageDecodeSizing.ForDisplay((int)frame.SourcePixels.Width, (int)frame.SourcePixels.Height,
            demand.Width, demand.Height, demand.Display);
        return frame.SharpDecodedPixels.Width + 1 >= size.Width && frame.SharpDecodedPixels.Height + 1 >= size.Height;
    }

    private bool IsCurrentPreviewRequest(string id, PreviewRequest request)
    {
        if (_closing || request.Cancellation.IsCancellationRequested ||
            !ReferenceEquals(_previewRequests.GetValueOrDefault(id), request)) return false;
        var current = _drafts[id];
        var detail = _details.GetValueOrDefault(id);
        var member = detail is null ? current.Member : MergeDetailMember(current.Member, detail.EmbeddedOriginal, detail.EmbeddedDraft);
        return GetPreviewDemand(current, member, detail) == request.Demand;
    }

    private async Task LoadPreviewFrameAsync(GroupEditorDraft requested, PreviewRequest request)
    {
        var id = requested.Member.Id;
        var demand = request.Demand;
        var token = request.Cancellation.Token;
        if (requested.Frame is null)
            UpdateMemberNotice(id, embedded: false, T("Puzzle.ReadingSource"), FeedbackKind.Waiting);
        string? error = null;
        try
        {
            var result = await (demand.Detail is { } detail
                ? detail.LoadEmbeddedDisplayFrameAsync(requested.Member, demand.Width, demand.Height, token)
                : _loadPreviewFrame(requested, demand.Width, demand.Height, token));
            if (!IsCurrentPreviewRequest(id, request) || result.Status == WallImageStatus.Cancelled) return;
            _settledPreviewFrames[id] = (demand, result.Frame);
            if (result.Frame is { } frame)
            {
                if (demand.Detail is null) _drafts[id] = _drafts[id] with { Frame = frame };
                RefreshChanged(refreshCards: requested.Frame is null && demand.Detail is null);
            }
            else if (result.Status != WallImageStatus.None)
                error = result.Diagnostic ?? T("Puzzle.UnavailableImage");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsCurrentPreviewRequest(id, request))
            {
                _settledPreviewFrames[id] = (demand, null);
                error = string.Format(T("Puzzle.LoadFailed"), ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_previewRequests.GetValueOrDefault(id), request))
            {
                var current = IsCurrentPreviewRequest(id, request);
                _previewRequests.Remove(id);
                UpdateMemberNotice(id, embedded: false, current ? error : null, FeedbackKind.Failure);
            }
            request.Cancellation.Dispose();
        }
    }

    private void CancelPreviewRequest(string id)
    {
        if (_previewRequests.Remove(id, out var previous))
        {
            previous.Cancellation.Cancel();
            UpdateMemberNotice(id, embedded: false, null, FeedbackKind.Information);
        }
    }

    private void RetirePreviewRequest(string id)
    {
        CancelPreviewRequest(id);
        _settledPreviewFrames.Remove(id);
        UpdateMemberNotice(id, embedded: false, null, FeedbackKind.Information);
    }

    private void AttachGestures()
    {
        _preview.PointerPressed += BeginGesture;
        _preview.PointerMoved += (_, e) => UpdateGesture(e);
        _preview.PointerReleased += EndGesture;
        _preview.PointerCanceled += (_, _) => CancelGesture();
        _preview.PointerCaptureLost += (_, _) => CancelGesture();
        _preview.ContextRequested += (_, args) => args.Handled = true;
    }

    private void BeginGesture(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer is not null || _committing) return;
        var point = e.GetCurrentPoint(_preview);
        var properties = point.Properties;
        if (!properties.IsLeftButtonPressed && !properties.IsRightButtonPressed) return;
        var member = Members().FirstOrDefault(candidate =>
        {
            var bounds = _metrics.MemberRect(candidate.LocalBounds, 0, 0);
            return point.Position.X >= bounds.X && point.Position.X < bounds.X + bounds.Width &&
                point.Position.Y >= bounds.Y && point.Position.Y < bounds.Y + bounds.Height;
        });
        if (properties.IsRightButtonPressed && member is not null) return;
        if (!_preview.CapturePointer(e.Pointer)) return;
        _pointer = e.Pointer;
        _pressedMember = member;
        _pressedAt = point.Position;
        _removeFromSelection = properties.IsRightButtonPressed;
        _dragging = false;
        e.Handled = true;
    }

    private void UpdateGesture(PointerRoutedEventArgs e)
    {
        if (_pointer?.PointerId != e.Pointer.PointerId) return;
        var position = e.GetCurrentPoint(_preview).Position;
        var horizontal = position.X - _pressedAt.X;
        var vertical = position.Y - _pressedAt.Y;
        _dragging |= Math.Abs(horizontal) + Math.Abs(vertical) >= 3;
        if (!_dragging) return;
        if (_pressedMember is { } member)
        {
            var rect = member.LocalBounds;
            var valid = position.X >= 0 && position.X < _preview.Width && position.Y >= 0 && position.Y < _preview.Height;
            var col = Math.Clamp(rect.Column + (int)Math.Round(horizontal / _metrics.Pitch), 0,
                WallLayoutEngine.CellsPerLane - rect.Width);
            var row = Math.Max(0, rect.Row + (int)Math.Round(vertical / _metrics.Pitch));
            var proposed = valid ? WallLayoutEngine.MoveWithinEditedGroup(DraftGroup(), member.Id,
                rect with { Column = col, Row = row }, _settings.LayoutLocked) : null;
            var oldDraftBounds = _dropPreview?.FirstOrDefault(candidate => candidate.Id == member.Id)?.LocalBounds;
            var newDraftBounds = proposed?.FirstOrDefault(candidate => candidate.Id == member.Id)?.LocalBounds;
            if (oldDraftBounds == newDraftBounds) return;
            _dropPreview = proposed;
        }
        else
        {
            _marquee = new Rect(Math.Min(_pressedAt.X, position.X), Math.Min(_pressedAt.Y, position.Y),
                Math.Abs(horizontal), Math.Abs(vertical));
        }
        RefreshPreview();
        e.Handled = true;
    }

    private void EndGesture(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer?.PointerId != e.Pointer.PointerId) return;
        UpdateGesture(e);
        var item = _pressedMember;
        var placement = _dropPreview;
        if (item is not null)
        {
            if (_dragging) _selected.Add(item.Id);
            else if (!_selected.Add(item.Id)) _selected.Remove(item.Id);
        }
        else if (_marquee is { } area)
        {
            foreach (var member in Members())
            {
                var bounds = _metrics.MemberRect(member.LocalBounds, 0, 0);
                if (bounds.X >= area.Right || bounds.X + bounds.Width <= area.Left ||
                    bounds.Y >= area.Bottom || bounds.Y + bounds.Height <= area.Top) continue;
                if (_removeFromSelection) _selected.Remove(member.Id);
                else _selected.Add(member.Id);
            }
        }
        CancelGesture();
        if (placement is not null) ApplyLayout(placement);
        else RefreshChanged();
        e.Handled = true;
    }

    private void CancelGesture()
    {
        if (_pointer is not { } pointer) return;
        _pointer = null;
        _pressedMember = null;
        _dropPreview = null;
        _marquee = null;
        _preview.ReleasePointerCapture(pointer);
        RefreshPreview();
    }
}
