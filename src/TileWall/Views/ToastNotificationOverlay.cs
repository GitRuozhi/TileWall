using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using TileWall.Core.Grid;
using TileWall.Core.Imaging;
using TileWall.Core.Notifications;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Resources;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace TileWall.Views;

/// <summary>
/// Renders TileWall native Toast red-dot badge (all sizes) and transparent pure message card (W>=2 & H>=2)
/// with continuous icon scale/translate cycling between info-card (3-5s random) and pure-icon (1-3s random) states
/// while keeping the top-right red dot, backdrop, TitleBanner, and outline intact.
/// </summary>
internal sealed class ToastNotificationOverlay : Grid
{
    private const double IconEdgeDip = 48;
    private const double IconMarginDip = 4;
    private const double IconGapDip = 4;
    private const double OuterPaddingDip = 8;
    private const double RedDotSizeDip = 6;
    private const double RedDotMarginDip = 4;
    private const double TimeFontSizeDip = 14;
    private const double CountFontSizeDip = 12;
    private const double TitleFontSizeDip = 14;
    private const double BodyFontSizeDip = 12;

    private const int CardDwellMinMs = 3000;
    private const int CardDwellMaxMs = 5000;
    private const int IconDwellMinMs = 1000;
    private const int IconDwellMaxMs = 3000;
    private static readonly TimeSpan TransitionDuration = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan TextFadeOutDuration = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan TextFadeInDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan TextFadeInDuration = TimeSpan.FromMilliseconds(250);

    private static readonly UISettings MotionSettings = new();
    private static readonly Color RedDotColor = Color.FromArgb(255, 0xFF, 0x3B, 0x30);

    private readonly record struct IconPose(double ScaleX, double ScaleY, double TranslateX, double TranslateY);

    private readonly Grid _cardLayer = new()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    private readonly Canvas _iconCanvas = new()
    {
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
    };

    private readonly CompositeTransform _iconTransform = new();
    private readonly TranslateTransform _textTranslate = new();

    private readonly Grid _textHost = new()
    {
        IsHitTestVisible = false,
    };

    private readonly Ellipse _redDot = new()
    {
        Width = RedDotSizeDip,
        Height = RedDotSizeDip,
        Fill = new SolidColorBrush(RedDotColor),
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(0, RedDotMarginDip, RedDotMarginDip, 0),
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    private readonly DispatcherQueueTimer _cycleTimer;
    private Panel? _attachedHost;
    private Image? _iconImage;
    private InsetClip? _iconClip;
    private Storyboard? _activeStoryboard;
    private TileMember? _member;
    private ToastNotificationSnapshot? _snapshot;
    private PuzzleFrame? _frame;
    private PixelSize _iconSourcePixels;
    private double _tileWidth;
    private double _tileHeight;
    private double _rasterScale = 1;
    private bool _showBadge;
    private bool _showSummary;
    private bool _nativeLiveTileActive;
    private bool _running;
    private bool _showingIconOnly;
    private bool? _scheduledForIconOnly;
    private bool _cardClipNeeded;
    private int _currentIndex;
    private IconPose _cardPose = new(1, 1, 0, 0);
    private IconPose _fullPose = new(1, 1, 0, 0);

    internal bool IsSummaryCardActive { get; private set; }
    internal bool HasAnyVisual => _redDot.Visibility == Visibility.Visible || IsSummaryCardActive;

    internal void DetachFromHost()
    {
        StopActiveTransition();
        StopCycleTimer();
        if (_attachedHost is not null)
        {
            _attachedHost.Children.Remove(this);
            _attachedHost = null;
        }
        if (Parent is Panel parent)
            parent.Children.Remove(this);
    }

    internal void AttachToHost(Panel host, int index)
    {
        if (ReferenceEquals(_attachedHost, host) && host.Children.Contains(this))
            return;
        DetachFromHost();
        var safeIndex = Math.Clamp(index, 0, host.Children.Count);
        host.Children.Insert(safeIndex, this);
        _attachedHost = host;
    }

    internal ToastNotificationOverlay()
    {
        IsHitTestVisible = false;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _textHost.RenderTransform = _textTranslate;

        _cardLayer.Children.Add(_iconCanvas);
        _cardLayer.Children.Add(_textHost);

        Children.Add(_cardLayer);
        Children.Add(_redDot);

        _cycleTimer = DispatcherQueue.CreateTimer();
        _cycleTimer.IsRepeating = false;
        _cycleTimer.Tick += (_, _) => OnCycleTick();

        Unloaded += (_, _) =>
        {
            StopCycleTimer();
            StopActiveTransition();
        };
        ActualThemeChanged += (_, _) =>
        {
            if (IsSummaryCardActive && !_showingIconOnly)
                RenderActiveItem();
        };
    }

    internal void Update(
        TileMember member,
        ToastNotificationSnapshot? snapshot,
        PuzzleFrame? frame,
        bool showBadge,
        bool showSummary,
        bool nativeLiveTileActive,
        double width,
        double height,
        double rasterScale)
    {
        var wasSummaryActive = IsSummaryCardActive;
        var previousTopId = _snapshot is { Items.Count: > 0 } prevTop ? prevTop.Items[0].Id : null;
        var previousItemId = _snapshot is { Items.Count: > 0 } prev && _currentIndex < prev.Items.Count
            ? prev.Items[_currentIndex].Id
            : null;
        var geometryChanged = _member?.LocalBounds.Size != member.LocalBounds.Size ||
            _member?.ImageDisplay != member.ImageDisplay ||
            Math.Abs(_tileWidth - width) > 0.25 ||
            Math.Abs(_tileHeight - height) > 0.25 ||
            Math.Abs(_rasterScale - rasterScale) > 0.01;

        _member = member;
        _snapshot = snapshot;
        _frame = frame;
        _showBadge = showBadge;
        _showSummary = showSummary;
        _nativeLiveTileActive = nativeLiveTileActive;
        _tileWidth = double.IsFinite(width) && width > 0 ? width : 0;
        _tileHeight = double.IsFinite(height) && height > 0 ? height : 0;
        _rasterScale = double.IsFinite(rasterScale) && rasterScale > 0 ? rasterScale : 1;
        Width = _tileWidth;
        Height = _tileHeight;
        _iconCanvas.Width = _tileWidth;
        _iconCanvas.Height = _tileHeight;

        var hasNotifications = snapshot is { IsEmpty: false };
        var canShowCard = hasNotifications &&
            showSummary &&
            !nativeLiveTileActive &&
            snapshot!.HasDisplayableItems &&
            ToastNotificationPolicy.CanShowSummaryCard(member.LocalBounds.Size);

        _redDot.Visibility = hasNotifications && showBadge ? Visibility.Visible : Visibility.Collapsed;
        IsSummaryCardActive = canShowCard;
        _cardLayer.Visibility = canShowCard ? Visibility.Visible : Visibility.Collapsed;

        if (!canShowCard)
        {
            StopActiveTransition();
            StopCycleTimer();
            _currentIndex = 0;
            _showingIconOnly = false;
            _iconCanvas.Children.Clear();
            _iconImage = null;
            _iconSourcePixels = default;
            _textHost.Children.Clear();
            return;
        }

        var animationsEnabled = MotionSettings.AnimationsEnabled;
        var newTopArrived = wasSummaryActive && previousTopId is not null &&
            snapshot!.Items.Count > 0 && snapshot.Items[0].Id != previousTopId;

        if (!wasSummaryActive)
        {
            _currentIndex = 0;
            _showingIconOnly = false;
        }
        else if (newTopArrived)
        {
            _currentIndex = 0;
        }
        else if (previousItemId is not null)
        {
            var found = -1;
            for (var i = 0; i < snapshot!.Items.Count; i++)
            {
                if (snapshot.Items[i].Id == previousItemId) { found = i; break; }
            }
            _currentIndex = found >= 0 ? found : 0;
        }
        else
        {
            _currentIndex = 0;
        }

        if (!animationsEnabled)
            _showingIconOnly = false;

        SyncIconLayer(forceRebuild: !wasSummaryActive || geometryChanged);

        if (newTopArrived && _showingIconOnly && _running && animationsEnabled)
        {
            StopCycleTimer();
            TransitionToState(iconOnly: false, animate: true);
        }
        else
        {
            if (newTopArrived)
            {
                _showingIconOnly = false;
                StopCycleTimer();
            }
            if (!wasSummaryActive || geometryChanged || _activeStoryboard is null)
            {
                StopActiveTransition();
                RenderActiveItem();
                ApplyStateImmediate(_showingIconOnly);
            }
            else if (!_showingIconOnly)
            {
                RenderActiveItem();
            }
        }

        ScheduleCycleTimer();
    }

    internal void UpdateFrame(PuzzleFrame? frame)
    {
        _frame = frame;
        if (!IsSummaryCardActive) return;

        if (frame is not null && _iconImage is not null &&
            frame.SourcePixels == _iconSourcePixels &&
            frame.SourcePixels.Width > 0 && frame.SourcePixels.Height > 0)
        {
            // Keep any active scale/translate animation uninterrupted for animated frames of equal pixel size.
            _iconImage.Source = frame.Sharp;
            return;
        }

        SyncIconLayer(forceRebuild: true);
        if (_activeStoryboard is null)
            ApplyStateImmediate(_showingIconOnly);
    }

    internal void RefreshRelativeTime()
    {
        if (IsSummaryCardActive && !_showingIconOnly)
            RenderActiveItem();
    }

    internal void RefreshTheme()
    {
        if (IsSummaryCardActive && !_showingIconOnly)
            RenderActiveItem();
    }

    internal void SetRunning(bool running)
    {
        if (_running == running)
        {
            if (running) ScheduleCycleTimer();
            return;
        }
        _running = running;
        if (!running)
        {
            StopCycleTimer();
            if (_activeStoryboard is not null)
            {
                StopActiveTransition();
                ApplyStateImmediate(_showingIconOnly);
            }
            return;
        }
        if (IsSummaryCardActive && !MotionSettings.AnimationsEnabled && _showingIconOnly)
        {
            _showingIconOnly = false;
            RenderActiveItem();
            ApplyStateImmediate(iconOnly: false);
        }
        ScheduleCycleTimer();
    }

    private void StopCycleTimer()
    {
        _cycleTimer.Stop();
        _scheduledForIconOnly = null;
    }

    private static TimeSpan NextDwellDuration(bool iconOnly) => TimeSpan.FromMilliseconds(
        iconOnly
            ? Random.Shared.Next(IconDwellMinMs, IconDwellMaxMs + 1)
            : Random.Shared.Next(CardDwellMinMs, CardDwellMaxMs + 1));

    private void ScheduleCycleTimer()
    {
        if (!_running || !IsSummaryCardActive || _snapshot is not { Items.Count: > 0 } || !MotionSettings.AnimationsEnabled)
        {
            StopCycleTimer();
            return;
        }
        if (!_cycleTimer.IsRunning || _scheduledForIconOnly != _showingIconOnly)
        {
            _cycleTimer.Stop();
            _cycleTimer.Interval = NextDwellDuration(_showingIconOnly);
            _scheduledForIconOnly = _showingIconOnly;
            _cycleTimer.Start();
        }
    }

    private void OnCycleTick()
    {
        _scheduledForIconOnly = null;
        if (!_running || !IsSummaryCardActive || _snapshot is not { Items.Count: > 0 } snap || !MotionSettings.AnimationsEnabled)
        {
            StopCycleTimer();
            return;
        }

        if (!_showingIconOnly)
        {
            // Info-card -> Pure-icon (icon enlarges and moves to full-tile position; red dot unchanged).
            TransitionToState(iconOnly: true, animate: true);
        }
        else
        {
            // Pure-icon -> Info-card (advance to next notification when multiple exist, icon shrinks & moves to top-left).
            if (snap.Items.Count > 1)
                _currentIndex = (_currentIndex + 1) % snap.Items.Count;
            TransitionToState(iconOnly: false, animate: true);
        }

        ScheduleCycleTimer();
    }

    private void SyncIconLayer(bool forceRebuild)
    {
        if (_member is null || _frame is null ||
            _frame.SourcePixels.Width <= 0 || _frame.SourcePixels.Height <= 0 ||
            _tileWidth <= 0 || _tileHeight <= 0)
        {
            _iconCanvas.Children.Clear();
            _iconImage = null;
            _iconSourcePixels = default;
            _cardClipNeeded = false;
            return;
        }

        if (!forceRebuild && _iconImage is not null && _iconSourcePixels == _frame.SourcePixels)
        {
            _iconImage.Source = _frame.Sharp;
            return;
        }

        var sourcePixels = _frame.SourcePixels;
        var cardScene = PuzzleSceneGeometry.Create(
            new DipSize(IconEdgeDip, IconEdgeDip),
            sourcePixels,
            [new DipRect(0, 0, IconEdgeDip, IconEdgeDip)],
            _member.ImageDisplay,
            _rasterScale);
        var fullScene = PuzzleSceneGeometry.Create(
            new DipSize(_tileWidth, _tileHeight),
            sourcePixels,
            [new DipRect(0, 0, _tileWidth, _tileHeight)],
            _member.ImageDisplay,
            _rasterScale);

        var cardW = Math.Max(1e-3, sourcePixels.Width * cardScene.SharpTransform.Scale);
        var cardH = Math.Max(1e-3, sourcePixels.Height * cardScene.SharpTransform.Scale);
        var cardX = IconMarginDip + cardScene.SharpTransform.OffsetX;
        var cardY = IconMarginDip + cardScene.SharpTransform.OffsetY;

        var fullW = Math.Max(1e-3, sourcePixels.Width * fullScene.SharpTransform.Scale);
        var fullH = Math.Max(1e-3, sourcePixels.Height * fullScene.SharpTransform.Scale);
        var fullX = fullScene.SharpTransform.OffsetX;
        var fullY = fullScene.SharpTransform.OffsetY;

        // Lay out the single Image at the larger of the two poses so both states render crisp (scale <= 1.0).
        var baseW = Math.Max(fullW, cardW);
        var baseH = Math.Max(fullH, cardH);

        _cardPose = new IconPose(cardW / baseW, cardH / baseH, cardX, cardY);
        _fullPose = new IconPose(fullW / baseW, fullH / baseH, fullX, fullY);
        _cardClipNeeded =
            cardX < IconMarginDip - 0.5 ||
            cardY < IconMarginDip - 0.5 ||
            cardX + cardW > IconMarginDip + IconEdgeDip + 0.5 ||
            cardY + cardH > IconMarginDip + IconEdgeDip + 0.5;

        if (_iconImage is null)
        {
            _iconImage = new Image
            {
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
                RenderTransform = _iconTransform,
            };
            Canvas.SetLeft(_iconImage, 0);
            Canvas.SetTop(_iconImage, 0);
            _iconCanvas.Children.Clear();
            _iconCanvas.Children.Add(_iconImage);
        }

        _iconImage.Source = _frame.Sharp;
        _iconImage.Width = baseW;
        _iconImage.Height = baseH;
        _iconSourcePixels = sourcePixels;
    }

    private void TransitionToState(bool iconOnly, bool animate)
    {
        StopActiveTransition();
        _showingIconOnly = iconOnly;

        if (!iconOnly)
            RenderActiveItem();

        if (!animate || !MotionSettings.AnimationsEnabled)
        {
            ApplyStateImmediate(iconOnly);
            return;
        }

        var targetPose = iconOnly ? _fullPose : _cardPose;
        var iconDuration = new Duration(TransitionDuration);
        var iconEase = new CubicEase { EasingMode = EasingMode.EaseInOut };

        var sb = new Storyboard();

        if (_iconImage is not null)
        {
            AddDoubleAnimation(sb, _iconTransform, "ScaleX", _iconTransform.ScaleX, targetPose.ScaleX, iconDuration, iconEase);
            AddDoubleAnimation(sb, _iconTransform, "ScaleY", _iconTransform.ScaleY, targetPose.ScaleY, iconDuration, iconEase);
            AddDoubleAnimation(sb, _iconTransform, "TranslateX", _iconTransform.TranslateX, targetPose.TranslateX, iconDuration, iconEase);
            AddDoubleAnimation(sb, _iconTransform, "TranslateY", _iconTransform.TranslateY, targetPose.TranslateY, iconDuration, iconEase);
            AnimateIconClip(iconOnly);
        }

        if (iconOnly)
        {
            if (_textHost.Visibility == Visibility.Visible)
            {
                var fadeOutEase = new CubicEase { EasingMode = EasingMode.EaseIn };
                var fadeDuration = new Duration(TextFadeOutDuration);
                AddDoubleAnimation(sb, _textHost, "Opacity", _textHost.Opacity, 0, fadeDuration, fadeOutEase);
                AddDoubleAnimation(sb, _textTranslate, "Y", _textTranslate.Y, 6, fadeDuration, fadeOutEase);
            }
        }
        else
        {
            _textHost.Visibility = Visibility.Visible;
            _textHost.Opacity = 0;
            _textTranslate.Y = 6;
            var fadeInEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var fadeDuration = new Duration(TextFadeInDuration);
            AddDoubleAnimation(sb, _textHost, "Opacity", 0, 1, fadeDuration, fadeInEase, TextFadeInDelay);
            AddDoubleAnimation(sb, _textTranslate, "Y", 6, 0, fadeDuration, fadeInEase, TextFadeInDelay);
        }

        sb.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_activeStoryboard, sb)) return;
            _activeStoryboard = null;
            ApplyStateImmediate(_showingIconOnly);
        };

        _activeStoryboard = sb;
        sb.Begin();
    }

    private void ApplyStateImmediate(bool iconOnly)
    {
        var pose = iconOnly ? _fullPose : _cardPose;
        _iconTransform.ScaleX = pose.ScaleX;
        _iconTransform.ScaleY = pose.ScaleY;
        _iconTransform.TranslateX = pose.TranslateX;
        _iconTransform.TranslateY = pose.TranslateY;
        ApplyIconClipImmediate(iconOnly);

        if (iconOnly)
        {
            _textHost.Opacity = 0;
            _textTranslate.Y = 6;
            _textHost.Visibility = Visibility.Collapsed;
        }
        else
        {
            _textHost.Visibility = Visibility.Visible;
            _textHost.Opacity = 1;
            _textTranslate.Y = 0;
        }
    }

    private void StopActiveTransition()
    {
        if (_activeStoryboard is { } sb)
        {
            _activeStoryboard = null;
            sb.Stop();
        }
        if (_iconClip is { } clip)
        {
            clip.StopAnimation(nameof(InsetClip.LeftInset));
            clip.StopAnimation(nameof(InsetClip.TopInset));
            clip.StopAnimation(nameof(InsetClip.RightInset));
            clip.StopAnimation(nameof(InsetClip.BottomInset));
        }
    }

    private (float Left, float Top, float Right, float Bottom) TargetClipInsets(bool iconOnly)
    {
        if (iconOnly || !_cardClipNeeded)
            return (0f, 0f, 0f, 0f);
        var left = (float)IconMarginDip;
        var top = (float)IconMarginDip;
        var right = (float)Math.Max(0, _tileWidth - (IconMarginDip + IconEdgeDip));
        var bottom = (float)Math.Max(0, _tileHeight - (IconMarginDip + IconEdgeDip));
        return (left, top, right, bottom);
    }

    private void ApplyIconClipImmediate(bool iconOnly)
    {
        var visual = ElementCompositionPreview.GetElementVisual(_iconCanvas);
        if (!_cardClipNeeded)
        {
            if (_iconClip is not null)
            {
                visual.Clip = null;
                _iconClip = null;
            }
            return;
        }
        _iconClip ??= visual.Compositor.CreateInsetClip();
        visual.Clip = _iconClip;
        var (left, top, right, bottom) = TargetClipInsets(iconOnly);
        _iconClip.LeftInset = left;
        _iconClip.TopInset = top;
        _iconClip.RightInset = right;
        _iconClip.BottomInset = bottom;
    }

    private void AnimateIconClip(bool toIconOnly)
    {
        if (!_cardClipNeeded)
        {
            ApplyIconClipImmediate(toIconOnly);
            return;
        }
        var visual = ElementCompositionPreview.GetElementVisual(_iconCanvas);
        var compositor = visual.Compositor;
        _iconClip ??= compositor.CreateInsetClip();
        visual.Clip = _iconClip;

        var (fromL, fromT, fromR, fromB) = TargetClipInsets(!toIconOnly);
        var (toL, toT, toR, toB) = TargetClipInsets(toIconOnly);
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.42f, 0f), new Vector2(0.58f, 1f));

        StartClipAxis(_iconClip, nameof(InsetClip.LeftInset), fromL, toL);
        StartClipAxis(_iconClip, nameof(InsetClip.TopInset), fromT, toT);
        StartClipAxis(_iconClip, nameof(InsetClip.RightInset), fromR, toR);
        StartClipAxis(_iconClip, nameof(InsetClip.BottomInset), fromB, toB);

        void StartClipAxis(InsetClip clip, string property, float from, float to)
        {
            var anim = compositor.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(0f, from);
            anim.InsertKeyFrame(1f, to, easing);
            anim.Duration = TransitionDuration;
            clip.StartAnimation(property, anim);
        }
    }

    private static void AddDoubleAnimation(
        Storyboard storyboard,
        DependencyObject target,
        string property,
        double from,
        double to,
        Duration duration,
        EasingFunctionBase easing,
        TimeSpan? beginTime = null)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = duration,
            EasingFunction = easing,
            BeginTime = beginTime,
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        storyboard.Children.Add(animation);
    }

    private void RenderActiveItem()
    {
        _textHost.Children.Clear();
        if (!IsSummaryCardActive || _member is null || _snapshot is not { Items.Count: > 0 } snap)
            return;

        if (_currentIndex >= snap.Items.Count) _currentIndex = 0;
        var item = snap.Items[_currentIndex];

        var (primaryBrush, bodyBrush, mutedBrush) = ResolveTextBrushes(_member);
        var cols = _member.LocalBounds.Width;
        var rightEdgeMargin = _redDot.Visibility == Visibility.Visible ? 12.0 : OuterPaddingDip;
        var rightColLeft = IconMarginDip + IconEdgeDip + IconGapDip; // 4 + 48 + 4 = 56 DIP
        var rightColWidth = Math.Max(0, _tileWidth - rightColLeft - rightEdgeMargin);
        var bottomTop = IconMarginDip + IconEdgeDip + IconGapDip; // 4 + 48 + 4 = 56 DIP
        var bottomHeight = Math.Max(0, _tileHeight - bottomTop - OuterPaddingDip);
        var bottomWidth = Math.Max(0, _tileWidth - OuterPaddingDip * 2);

        var showCount = snap.TotalCount > 1;
        var longCountText = showCount ? FormatCount(snap.TotalCount, shortForm: false) : string.Empty;
        var shortCountText = showCount ? FormatCount(snap.TotalCount, shortForm: true) : string.Empty;
        var numericCountText = showCount ? snap.TotalCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
        var timeParts = ToastNotificationPolicy.GetRelativeTime(item.ArrivalUtc, DateTimeOffset.UtcNow);
        var longTime = FormatRelativeTime(timeParts, shortForm: false);
        var shortTime = FormatRelativeTime(timeParts, shortForm: true);

        var titleText = item.Title ?? string.Empty;
        var bodyText = item.Body ?? string.Empty;
        if (string.IsNullOrEmpty(bodyText) && !string.IsNullOrEmpty(titleText))
            bodyText = string.Empty;

        if (cols >= 3)
        {
            var longTimeWidth = MeasureTextWidth(longTime, TimeFontSizeDip, FontWeights.Normal);
            var shortTimeWidth = MeasureTextWidth(shortTime, TimeFontSizeDip, FontWeights.Normal);
            var longCountWidth = showCount ? MeasureTextWidth(longCountText, CountFontSizeDip, FontWeights.Normal) : 0;
            var shortCountWidth = showCount ? MeasureTextWidth(shortCountText, CountFontSizeDip, FontWeights.Normal) : 0;
            var minGap = showCount ? 8.0 : 0.0;

            string chosenTime;
            string chosenCount;
            if (longTimeWidth + longCountWidth + minGap <= rightColWidth)
            {
                chosenTime = longTime;
                chosenCount = longCountText;
            }
            else if (shortTimeWidth + longCountWidth + minGap <= rightColWidth)
            {
                chosenTime = shortTime;
                chosenCount = longCountText;
            }
            else if (shortTimeWidth + shortCountWidth + minGap <= rightColWidth)
            {
                chosenTime = shortTime;
                chosenCount = shortCountText;
            }
            else
            {
                chosenTime = shortTime;
                chosenCount = numericCountText;
            }

            var topRightGrid = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                Height = IconEdgeDip - (OuterPaddingDip - IconMarginDip), // 44 DIP (Y=8..52)
                Margin = new Thickness(rightColLeft, OuterPaddingDip, rightEdgeMargin, 0),
                IsHitTestVisible = false,
            };
            topRightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            topRightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var metaRow = new Grid { IsHitTestVisible = false };
            metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (showCount)
            {
                var countBlock = new TextBlock
                {
                    Text = chosenCount,
                    FontSize = CountFontSizeDip,
                    Foreground = mutedBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Top,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 2, 4, 0),
                    IsHitTestVisible = false,
                };
                Grid.SetColumn(countBlock, 0);
                metaRow.Children.Add(countBlock);
            }

            var timeBlock = new TextBlock
            {
                Text = chosenTime,
                FontSize = TimeFontSizeDip,
                Foreground = primaryBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                TextWrapping = TextWrapping.NoWrap,
                IsHitTestVisible = false,
            };
            Grid.SetColumn(timeBlock, 1);
            metaRow.Children.Add(timeBlock);

            Grid.SetRow(metaRow, 0);
            topRightGrid.Children.Add(metaRow);

            if (!string.IsNullOrEmpty(titleText))
            {
                var titleBlock = new TextBlock
                {
                    Text = titleText,
                    FontSize = TitleFontSizeDip,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = primaryBrush,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                    IsHitTestVisible = false,
                };
                Grid.SetRow(titleBlock, 1);
                topRightGrid.Children.Add(titleBlock);
            }

            _textHost.Children.Add(topRightGrid);

            if (!string.IsNullOrEmpty(bodyText) && bottomHeight >= 14 && bottomWidth > 0)
            {
                var maxLines = Math.Max(1, (int)Math.Floor(bottomHeight / 17.0));
                var bodyBlock = new TextBlock
                {
                    Text = bodyText,
                    FontSize = BodyFontSizeDip,
                    Foreground = bodyBrush,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(OuterPaddingDip, bottomTop, OuterPaddingDip, OuterPaddingDip),
                    TextWrapping = TextWrapping.WrapWholeWords,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = maxLines,
                    LineHeight = 16.5,
                    IsHitTestVisible = false,
                };
                _textHost.Children.Add(bodyBlock);
            }
        }
        else
        {
            var longTimeWidth = MeasureTextWidth(longTime, TimeFontSizeDip, FontWeights.Normal);
            var chosenTime = longTimeWidth <= rightColWidth ? longTime : shortTime;

            var countAvailWidth = Math.Max(0, _tileWidth - rightColLeft - OuterPaddingDip);
            var chosenCount = string.Empty;
            if (showCount)
            {
                if (MeasureTextWidth(longCountText, CountFontSizeDip, FontWeights.Normal) <= countAvailWidth)
                    chosenCount = longCountText;
                else if (MeasureTextWidth(shortCountText, CountFontSizeDip, FontWeights.Normal) <= countAvailWidth)
                    chosenCount = shortCountText;
                else
                    chosenCount = numericCountText;
            }

            var metaStack = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(rightColLeft, OuterPaddingDip, OuterPaddingDip, 0),
                Spacing = 2,
                IsHitTestVisible = false,
            };

            metaStack.Children.Add(new TextBlock
            {
                Text = chosenTime,
                FontSize = TimeFontSizeDip,
                Foreground = primaryBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, Math.Max(0, rightEdgeMargin - OuterPaddingDip), 0),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false,
            });

            if (showCount)
            {
                metaStack.Children.Add(new TextBlock
                {
                    Text = chosenCount,
                    FontSize = CountFontSizeDip,
                    Foreground = mutedBrush,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    IsHitTestVisible = false,
                });
            }

            _textHost.Children.Add(metaStack);

            if (bottomHeight >= 16 && bottomWidth > 0)
            {
                var bottomStack = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(OuterPaddingDip, bottomTop, OuterPaddingDip, OuterPaddingDip),
                    Spacing = 2,
                    IsHitTestVisible = false,
                };

                var remainingForBody = bottomHeight;
                if (!string.IsNullOrEmpty(titleText))
                {
                    bottomStack.Children.Add(new TextBlock
                    {
                        Text = titleText,
                        FontSize = TitleFontSizeDip,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = primaryBrush,
                        TextWrapping = TextWrapping.NoWrap,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1,
                        IsHitTestVisible = false,
                    });
                    remainingForBody = Math.Max(0, bottomHeight - 20.0);
                }

                if (!string.IsNullOrEmpty(bodyText) && remainingForBody >= 14)
                {
                    var maxLines = Math.Max(1, (int)Math.Floor(remainingForBody / 16.5));
                    bottomStack.Children.Add(new TextBlock
                    {
                        Text = bodyText,
                        FontSize = BodyFontSizeDip,
                        Foreground = bodyBrush,
                        TextWrapping = TextWrapping.WrapWholeWords,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = maxLines,
                        LineHeight = 16.0,
                        IsHitTestVisible = false,
                    });
                }

                _textHost.Children.Add(bottomStack);
            }
        }
    }

    private (SolidColorBrush Primary, SolidColorBrush Body, SolidColorBrush Muted) ResolveTextBrushes(TileMember member)
    {
        var isDarkTheme = ActualTheme == ElementTheme.Dark;
        var useLightText = isDarkTheme;
        if (member.Visual.BackgroundMode is MemberBackgroundMode.Default or MemberBackgroundMode.Color)
        {
            var bg = MemberBackgroundRules.GetColor(member, isDarkTheme);
            if (bg.Opacity >= 0.35)
            {
                var luminance = (0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B) / 255.0;
                useLightText = luminance < 0.56;
            }
        }

        return useLightText
            ? (new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
               new SolidColorBrush(Color.FromArgb(215, 255, 255, 255)),
               new SolidColorBrush(Color.FromArgb(175, 255, 255, 255)))
            : (new SolidColorBrush(Color.FromArgb(255, 24, 24, 24)),
               new SolidColorBrush(Color.FromArgb(208, 24, 24, 24)),
               new SolidColorBrush(Color.FromArgb(160, 24, 24, 24)));
    }

    private static double MeasureTextWidth(string text, double fontSize, Windows.UI.Text.FontWeight weight)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var probe = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = weight,
            TextWrapping = TextWrapping.NoWrap,
        };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private static string FormatCount(int count, bool shortForm) =>
        string.Format(ProductStrings.Get(shortForm ? "Notifications.CountFormat.Short" : "Notifications.CountFormat"), count);

    private static string FormatRelativeTime(ToastRelativeTimeParts parts, bool shortForm)
    {
        var suffix = shortForm ? "Short" : "Long";
        return parts.Unit switch
        {
            ToastRelativeTimeUnit.JustNow => ProductStrings.Get($"Notifications.TimeJustNow.{suffix}"),
            ToastRelativeTimeUnit.Minutes => string.Format(ProductStrings.Get($"Notifications.TimeMinutes.{suffix}"), parts.Value),
            ToastRelativeTimeUnit.Hours => string.Format(ProductStrings.Get($"Notifications.TimeHours.{suffix}"), parts.Value),
            ToastRelativeTimeUnit.Yesterday => ProductStrings.Get($"Notifications.TimeYesterday.{suffix}"),
            _ => string.Format(ProductStrings.Get($"Notifications.TimeDays.{suffix}"), parts.Value),
        };
    }
}
