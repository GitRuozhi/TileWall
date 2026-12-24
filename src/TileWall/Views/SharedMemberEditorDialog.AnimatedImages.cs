using TileWall.ApplicationModel;
using TileWall.Core.Imaging;
using TileWall.Core.Wall;
using Windows.Foundation.Metadata;
using Windows.UI.ViewManagement;

namespace TileWall.Views;

internal sealed partial class SharedMemberEditorDialog
{
    private sealed record PreviewAnimationDemand(long SourceRevision, string? Path, int Width, int Height,
        MemberImageSource Source, MemberImageDisplay Display, bool Blur, bool DarkTheme);

    private UISettings? _previewAnimationSettings;
    private bool _previewAnimationSubscribed;
    private PreviewAnimationDemand? _previewAnimationDemand;
    private MemberImagePlayback? _previewAnimation;

    private void ObservePreviewAnimations()
    {
        _previewAnimationSettings = new UISettings();
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) &&
            ApiInformation.IsEventPresent("Windows.UI.ViewManagement.UISettings", "AnimationsEnabledChanged"))
        {
            _previewAnimationSettings.AnimationsEnabledChanged += OnPreviewAnimationsChanged;
            _previewAnimationSubscribed = true;
        }
    }

    private void StopObservingPreviewAnimations()
    {
        if (_previewAnimationSubscribed && _previewAnimationSettings is { } settings &&
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            settings.AnimationsEnabledChanged -= OnPreviewAnimationsChanged;
        _previewAnimationSettings = null;
        _previewAnimationSubscribed = false;
        StopPreviewAnimation();
    }

    private void OnPreviewAnimationsChanged(UISettings sender, object args) => _preview.DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed || _previewClosing) return;
        SyncPreviewAnimation();
        _preview.UpdateAnimatedFrame(_previewAnimation?.Current ?? _frame);
    });

    private PreviewAnimationDemand? CurrentPreviewAnimationDemand()
    {
        if (!_opened || _closed || _previewClosing || _saved || _sourceDirty ||
            _loadedSourceRevision != _sourceRevision || _frame is null ||
            _draft is not (TileMember or PuzzleMember) || _draft.Images.Kind != MemberImageSourceKind.Single)
            return null;

        var metrics = new WallMetrics();
        var scale = PreviewRasterizationScale;
        return new(_sourceRevision, _previewPath,
            Math.Max(1, (int)Math.Ceiling(metrics.WidthOf(_draft.LocalBounds.Width) * scale)),
            Math.Max(1, (int)Math.Ceiling(metrics.HeightOf(_draft.LocalBounds.Height) * scale)),
            _draft.Images, _draft.ImageDisplay, _draft.Visual.BackgroundMode == MemberBackgroundMode.Blur,
            CurrentPreviewDarkTheme);
    }

    private void SyncPreviewAnimation()
    {
        var demand = PreviewAnimationsEnabled() ? CurrentPreviewAnimationDemand() : null;
        if (demand == _previewAnimationDemand) return;
        StopPreviewAnimation();
        if (demand is null) return;

        var member = _draft;
        _previewAnimationDemand = demand;
        _previewAnimation = new MemberImagePlayback(_preview.DispatcherQueue, token =>
            _images.OpenMemberAnimationAsync(member, demand.Width, demand.Height, demand.Path, token, demand.DarkTheme), frame =>
        {
            if (CurrentPreviewAnimationDemand() == demand) _preview.UpdateAnimatedFrame(frame);
        });
        _previewAnimation.SetPlaying(true);
    }

    private bool PreviewAnimationsEnabled()
    {
        try { return _previewAnimationSettings?.AnimationsEnabled == true; }
        catch { return false; }
    }

    private void StopPreviewAnimation()
    {
        _previewAnimationDemand = null;
        if (_previewAnimation is not { } playback) return;
        _previewAnimation = null;
        TrackOperation(playback.StopAsync());
    }
}
