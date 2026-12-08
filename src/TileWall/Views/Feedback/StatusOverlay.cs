using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using TileWall.Resources;
using Windows.Foundation;
using Windows.UI;

namespace TileWall.Views;

internal enum FeedbackKind { Information, Success, Failure, Error, Discovery, Waiting }

/// <summary>One card and its independent lifetime, arranged by the host of its region.</summary>
internal class StatusOverlay : Panel
{
    private const double ContentSize = 18;
    private const double LineHeight = 24;
    private const double CloseSize = 32;
    private const double HorizontalPadding = 16;
    private const double VerticalPadding = 12;
    private const double ContentGap = 12;
    private const double TrackHeight = 4;
    private const int MaximumLines = 6;
    private static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan WaitingDelay = TimeSpan.FromMilliseconds(400);
    private static readonly Windows.UI.ViewManagement.UISettings MotionSettings = new();
    private static long _nextOrder;
    private readonly RectangleGeometry _slotClip = new();
    private readonly Grid _card = (Grid)XamlReader.Load("""
        <Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
            Background="{ThemeResource TileWallNoticeBackgroundBrush}"
            BorderBrush="{ThemeResource TileWallFloatingStrokeBrush}" Visibility="Collapsed" />
        """);
    private readonly Button _body = CreateButton();
    private readonly Button _close = CreateButton();
    private readonly TextBlock _text = (TextBlock)XamlReader.Load("""
        <TextBlock xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
            TextWrapping="Wrap" TextTrimming="CharacterEllipsis"
            VerticalAlignment="Top" Foreground="{ThemeResource TileWallNoticeTextBrush}" />
        """);
    private readonly FontIcon _icon = ActionIcon.Glyph("\uE946", ContentSize);
    private readonly ProgressRing _waiting = new()
    {
        Width = ContentSize, Height = ContentSize, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
    };
    private readonly ScaleTransform _progress = new();
    private readonly TranslateTransform _slide = new();
    private readonly DispatcherQueueTimer _timer;
    private readonly DispatcherQueueTimer _waitingTimer;
    private CompositionRoundedRectangleGeometry? _cardGeometry;
    private CompositionGeometricClip? _cardClip;
    private Storyboard? _animation;
    private Action? _clicked;
    private string? _lastTransient;
    private string? _pendingWaiting;
    private string _message = string.Empty;
    private bool _active, _presented;
    private FeedbackKind _kind;
    private long _visibleSince;
    private double _durationMs, _remainingMs;

    internal StatusOverlay(bool followWallStyle = false)
    {
        Clip = _slotClip;
        _card.RenderTransform = _slide;
        _card.IsHitTestVisible = false;
        _card.Opacity = 0;
        _card.RowDefinitions.Add(new RowDefinition());
        _card.RowDefinitions.Add(new RowDefinition { Height = new GridLength(TrackHeight) });

        var content = new Grid { ColumnSpacing = ContentGap };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ContentSize) });
        content.ColumnDefinitions.Add(new ColumnDefinition());
        _icon.Foreground = _text.Foreground;
        _waiting.Foreground = _text.Foreground;
        _text.FontSize = ContentSize;
        _text.LineHeight = LineHeight;
        _text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _text.MaxLines = MaximumLines;
        var firstLineIcons = new Grid { Height = LineHeight, VerticalAlignment = VerticalAlignment.Top };
        firstLineIcons.Children.Add(_icon);
        firstLineIcons.Children.Add(_waiting);
        content.Children.Add(firstLineIcons);
        Grid.SetColumn(_text, 1);
        content.Children.Add(_text);
        _body.Content = content;
        _body.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _body.VerticalContentAlignment = VerticalAlignment.Top;
        _body.HorizontalAlignment = HorizontalAlignment.Stretch;
        _body.VerticalAlignment = VerticalAlignment.Stretch;
        _body.Padding = new Thickness(HorizontalPadding, VerticalPadding,
            HorizontalPadding + CloseSize + ContentGap, VerticalPadding);
        _card.Children.Add(_body);

        var closeIcon = ActionIcon.Glyph(ActionIcon.Cancel, ContentSize);
        closeIcon.Foreground = _text.Foreground;
        _close.Content = closeIcon;
        _close.Width = _close.Height = CloseSize;
        _close.Margin = new Thickness(0, VerticalPadding + (LineHeight - CloseSize) / 2, HorizontalPadding, 0);
        _close.HorizontalAlignment = HorizontalAlignment.Right;
        _close.VerticalAlignment = VerticalAlignment.Top;
        _close.HorizontalContentAlignment = HorizontalAlignment.Center;
        _close.VerticalContentAlignment = VerticalAlignment.Center;
        _card.Children.Add(_close);

        var track = new Grid { Background = Brush(36), IsHitTestVisible = false };
        var fill = (Border)XamlReader.Load("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                Background="{ThemeResource AccentFillColorDefaultBrush}" RenderTransformOrigin="0.5,0.5" />
            """);
        fill.RenderTransform = _progress;
        track.Children.Add(fill);
        Grid.SetRow(track, 1);
        _card.Children.Add(track);
        Children.Add(_card);
        if (followWallStyle)
            VisualStyles.TrackChrome(this, rounded =>
            {
                _card.CornerRadius = new CornerRadius(rounded ? FloatingPanelFrame.CornerRadiusDip : 0);
                _card.BorderThickness = new Thickness(rounded ? 1 : 0);
                _close.CornerRadius = new CornerRadius(rounded ? 4 : 0);
                InvalidateArrange();
            });

        AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Polite);
        _body.Click += (_, _) => Dismiss(invokeAction: true, manual: true);
        _close.Click += (_, _) => Dismiss(invokeAction: false, manual: true);
        _timer = DispatcherQueue.CreateTimer();
        _timer.IsRepeating = true;
        _timer.Interval = TimeSpan.FromMilliseconds(33);
        _timer.Tick += (_, _) => Tick();
        _waitingTimer = DispatcherQueue.CreateTimer();
        _waitingTimer.Interval = WaitingDelay;
        _waitingTimer.IsRepeating = false;
        _waitingTimer.Tick += (_, _) =>
        {
            if (_pendingWaiting is { } message) Present(message, FeedbackKind.Waiting, duration: null);
        };
        Unloaded += (_, _) => Reset(immediate: true);
        ActualThemeChanged += (_, _) =>
        {
            _icon.Foreground = _waiting.Foreground = closeIcon.Foreground = _text.Foreground;
        };
        SetKind(FeedbackKind.Information);
    }

    internal string Text => _pendingWaiting ?? (_active ? _message : string.Empty);
    internal long PresentationOrder { get; private set; }
    internal bool NeedsSlot => _active || _presented;
    internal bool HasTransient => _durationMs > 0;
    internal event Action? TransientExpired;
    internal event Action? Dismissed;

    internal bool Owns(DependencyObject? source)
    {
        for (var element = source; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, _card)) return true;
        return false;
    }

    internal void Show(string? message, bool transient = false, bool renew = false,
        FeedbackKind kind = FeedbackKind.Information)
    {
        if (string.IsNullOrEmpty(message)) { Clear(); return; }
        if (transient && !renew && _lastTransient == message) return;
        if (kind == FeedbackKind.Waiting && !transient && (!_active || _kind != FeedbackKind.Waiting))
        {
            if (_pendingWaiting is null) _waitingTimer.Start();
            _pendingWaiting = message;
            return;
        }
        Present(message, kind, transient ? DefaultDuration : null);
    }

    protected void Present(string message, FeedbackKind kind, TimeSpan? duration, Action? clicked = null,
        string? actionLabel = null)
    {
        CancelPendingWaiting();
        _timer.Stop();
        _durationMs = _remainingMs = duration?.TotalMilliseconds ?? 0;
        _lastTransient = duration is null ? null : message;
        _clicked = clicked;
        if (!_active)
        {
            StopAnimation();
            _active = true;
        }
        PresentationOrder = Interlocked.Increment(ref _nextOrder);
        SetKind(kind);
        SetText(message, actionLabel);
        _progress.ScaleX = 1;
        _card.Visibility = Visibility.Visible;
        if (_presented)
        {
            _card.IsHitTestVisible = true;
            StartVisibleClock();
            Announce(message);
        }
        InvalidateHost();
    }

    internal void SetPresented(bool presented)
    {
        if (_presented == presented) return;
        _presented = presented;
        _card.IsHitTestVisible = presented && _active;
        _waiting.IsActive = presented && _active && _kind == FeedbackKind.Waiting;
        if (presented)
        {
            _card.Opacity = 1;
            Animate(entering: true);
            StartVisibleClock();
            Announce(_message);
            return;
        }

        if (_active && HasTransient)
            _remainingMs = Math.Max(0, _remainingMs - (Environment.TickCount64 - _visibleSince));
        _timer.Stop();
        StopAnimation();
        _card.Opacity = 0;
        if (!_active) HideCard();
    }

    private void StartVisibleClock()
    {
        _visibleSince = Environment.TickCount64;
        if (HasTransient) _timer.Start();
    }

    private void Announce(string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_presented && _active && _message == message)
                FrameworkElementAutomationPeer.CreatePeerForElement(_text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        });
    }

    protected void SetText(string message, string? actionLabel = null)
    {
        _message = message;
        _text.Text = LimitExplicitLines(message);
        AutomationProperties.SetName(_body, message);
        AutomationProperties.SetHelpText(_body, actionLabel ?? ProductStrings.Get("Common.Close"));
        AutomationProperties.SetName(_close, ProductStrings.Get("Common.Close"));
    }

    private static string LimitExplicitLines(string message)
    {
        // MaxLines hides later paragraphs without drawing an ellipsis after a hard line break.
        var lineEnd = -1;
        for (var line = 0; line < MaximumLines; line++)
        {
            lineEnd = message.IndexOf('\n', lineEnd + 1);
            if (lineEnd < 0) return message;
        }
        return message[..lineEnd].TrimEnd('\r') + "…";
    }

    protected void SetAutomationIds(string body, string close)
    {
        AutomationProperties.SetAutomationId(_body, body);
        AutomationProperties.SetAutomationId(_close, close);
    }

    internal void Clear()
    {
        _lastTransient = null;
        Reset();
    }

    private void Dismiss(bool invokeAction, bool manual)
    {
        if (Text.Length == 0) return;
        var clicked = invokeAction ? _clicked : null;
        var wasTransient = HasTransient;
        Reset();
        if (manual) Dismissed?.Invoke();
        if (wasTransient) TransientExpired?.Invoke();
        clicked?.Invoke();
    }

    private void Reset(bool immediate = false)
    {
        CancelPendingWaiting();
        _timer.Stop();
        _clicked = null;
        var wasActive = _active;
        _active = false;
        _durationMs = 0;
        _waiting.IsActive = false;
        if (immediate || !_presented)
        {
            if (immediate) _lastTransient = null;
            StopAnimation();
            HideCard();
        }
        else if (wasActive)
        {
            _card.IsHitTestVisible = false;
            Animate(entering: false);
        }
    }

    private void CancelPendingWaiting()
    {
        _waitingTimer.Stop();
        _pendingWaiting = null;
    }

    private void Tick()
    {
        if (!HasTransient || !_presented) return;
        var ratio = (_remainingMs - (Environment.TickCount64 - _visibleSince)) / _durationMs;
        _progress.ScaleX = Math.Max(0, ratio);
        if (ratio <= 0) Dismiss(invokeAction: false, manual: false);
    }

    private void SetKind(FeedbackKind kind)
    {
        _kind = kind;
        var waiting = kind == FeedbackKind.Waiting;
        _waiting.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        _waiting.IsActive = waiting && _presented;
        _icon.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
        _icon.Glyph = kind switch
        {
            FeedbackKind.Success => ActionIcon.Confirm,
            FeedbackKind.Failure => "\uE7BA",
            FeedbackKind.Error => "\uEA39",
            FeedbackKind.Discovery => "\uE8D6",
            _ => "\uE946",
        };
    }

    private void Animate(bool entering)
    {
        StopAnimation();
        if (!IsLoaded || !MotionSettings.AnimationsEnabled)
        {
            if (!entering) HideCard();
            return;
        }
        var animation = new Storyboard();
        AddMotion(_slide, "Y", 16, 0);
        AddMotion(_card, "Opacity", 0, 1);
        _animation = animation;
        animation.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_animation, animation)) return;
            StopAnimation();
            if (!entering) HideCard();
        };
        animation.Begin();

        void AddMotion(DependencyObject target, string property, double outside, double inside)
        {
            var motion = new DoubleAnimation
            {
                From = entering ? outside : inside, To = entering ? inside : outside,
                Duration = new Duration(TimeSpan.FromMilliseconds(140)), EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(motion, target);
            Storyboard.SetTargetProperty(motion, property);
            animation.Children.Add(motion);
        }
    }

    private void StopAnimation()
    {
        _animation?.Stop();
        _animation = null;
    }

    private void HideCard()
    {
        _presented = false;
        _card.Visibility = Visibility.Collapsed;
        _card.IsHitTestVisible = false;
        _card.Opacity = 0;
        _message = string.Empty;
        _text.Text = string.Empty;
        InvalidateHost();
    }

    private void InvalidateHost()
    {
        InvalidateMeasure();
        if (VisualTreeHelper.GetParent(this) is FeedbackHost host) host.InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _card.Measure(availableSize);
        return _card.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var slot = new Rect(0, 0, finalSize.Width, finalSize.Height);
        _slotClip.Rect = slot;
        _card.Arrange(slot);
        ClipCardContents(finalSize);
        return finalSize;
    }

    private void ClipCardContents(Size size)
    {
        var radius = Math.Min(_card.CornerRadius.TopLeft, Math.Min(size.Width, size.Height) / 2);
        if (radius == 0 && _cardClip is null) return;
        var visual = ElementCompositionPreview.GetElementVisual(_card);
        if (radius == 0)
        {
            if (visual.Clip == _cardClip) visual.Clip = null;
            return;
        }
        // The grid rounds its own frame. Clip its children too, including the countdown at the bottom.
        _cardGeometry ??= visual.Compositor.CreateRoundedRectangleGeometry();
        _cardClip ??= visual.Compositor.CreateGeometricClip(_cardGeometry);
        _cardGeometry.Size = new Vector2((float)size.Width, (float)size.Height);
        _cardGeometry.CornerRadius = new Vector2((float)radius);
        if (visual.Clip != _cardClip) visual.Clip = _cardClip;
    }

    private static Button CreateButton()
    {
        var button = new Button
        {
            AllowFocusOnInteraction = false, Background = Brush(0), Foreground = Brush(255),
            BorderThickness = new Thickness(0), Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
        };
        button.Resources["ButtonBackgroundPointerOver"] = Brush(28);
        button.Resources["ButtonBackgroundPressed"] = Brush(48);
        button.Resources["ButtonForegroundPointerOver"] = Brush(255);
        button.Resources["ButtonForegroundPressed"] = Brush(255);
        return button;
    }

    private static SolidColorBrush Brush(byte alpha) => new(Color.FromArgb(alpha, 255, 255, 255));
}
