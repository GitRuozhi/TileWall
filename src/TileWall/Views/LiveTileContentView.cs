using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using TileWall.Core.Grid;
using TileWall.Core.LiveTiles;
using TileWall.Core.Wall;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace TileWall.Views;

/// <summary>Native in-wall WinUI 3 renderer for Windows Live Tiles (Adaptive/Legacy templates, badges, peek slide, and 5-item queue cycling).</summary>
internal sealed class LiveTileContentView : Grid
{
    private static readonly UISettings MotionSettings = new();
    private static readonly TimeSpan PeekToggleInterval = TimeSpan.FromSeconds(4.5);
    private static readonly TimeSpan QueueCycleInterval = TimeSpan.FromSeconds(5.5);

    private readonly WallVisualStyle _style;
    private readonly Border _clipHost;
    private readonly Grid _stage;
    private readonly Grid _badgeHost;
    private readonly DispatcherQueueTimer _cycleTimer;

    private TileMember? _member;
    private LiveTileSnapshot? _snapshot;
    private Func<string, string, string?>? _resolveImage;
    private string _displayTitle = string.Empty;
    private double _width;
    private double _height;
    private int _entryIndex;
    private bool _showingPeek;
    private bool _running;
    private UIElement? _peekLayer;
    private UIElement? _contentLayer;
    private TranslateTransform? _peekTransform;
    private TranslateTransform? _contentTransform;
    private Storyboard? _activeStoryboard;

    internal bool HasActiveSurface { get; private set; }

    internal LiveTileContentView(WallVisualStyle style)
    {
        _style = style;
        IsHitTestVisible = false;

        _stage = new Grid { IsHitTestVisible = false };
        _badgeHost = new Grid
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 6, 5),
        };

        var root = new Grid { IsHitTestVisible = false };
        root.Children.Add(_stage);
        root.Children.Add(_badgeHost);

        _clipHost = new Border
        {
            CornerRadius = WallCornerStyle.TileCorners(style),
            Child = root,
            IsHitTestVisible = false,
        };
        Children.Add(_clipHost);

        _cycleTimer = DispatcherQueue.CreateTimer();
        _cycleTimer.IsRepeating = true;
        _cycleTimer.Tick += OnCycleTick;

        ActualThemeChanged += (_, _) => RenderCurrent(animate: false);
        Unloaded += (_, _) => StopAnimations();
    }

    internal void Update(
        TileMember member,
        LiveTileSnapshot? snapshot,
        Func<string, string, string?>? resolveImage,
        string displayTitle,
        double width,
        double height)
    {
        var snapshotChanged = !ReferenceEquals(_snapshot, snapshot) ||
            _member?.LocalBounds.Size != member.LocalBounds.Size;
        _member = member;
        _snapshot = snapshot;
        _resolveImage = resolveImage;
        _displayTitle = displayTitle;
        _width = width;
        _height = height;
        Width = width;
        Height = height;
        _clipHost.Width = width;
        _clipHost.Height = height;
        _clipHost.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, Math.Max(0, width), Math.Max(0, height)) };

        if (snapshotChanged)
        {
            _entryIndex = 0;
            _showingPeek = false;
        }
        else if (_snapshot is { Entries.Count: > 0 } s && _entryIndex >= s.Entries.Count)
        {
            _entryIndex = 0;
        }

        RenderCurrent(animate: false);
        UpdateTimerState();
    }

    internal void SetRunning(bool running)
    {
        if (_running == running) return;
        _running = running;
        if (!running) StopAnimations();
        UpdateTimerState();
    }

    internal void RefreshTheme() => RenderCurrent(animate: false);

    private void UpdateTimerState()
    {
        if (!_running || _snapshot is null || _member is null)
        {
            _cycleTimer.Stop();
            return;
        }
        var matching = _snapshot.SelectMatchingBindings(_member.LocalBounds.Size);
        var binding = matching.Count > 0 ? matching[_entryIndex % matching.Count] : null;
        var hasPeek = binding?.PeekImage is not null && ResolveImage(binding.PeekImage.Source) is not null;
        var hasMultiple = matching.Count > 1;
        if (!hasPeek && !hasMultiple)
        {
            _cycleTimer.Stop();
            return;
        }
        _cycleTimer.Interval = hasPeek ? PeekToggleInterval : QueueCycleInterval;
        if (!_cycleTimer.IsRunning) _cycleTimer.Start();
    }

    private void OnCycleTick(DispatcherQueueTimer sender, object args)
    {
        if (!_running || _snapshot is null || _member is null)
        {
            _cycleTimer.Stop();
            return;
        }

        var matching = _snapshot.SelectMatchingBindings(_member.LocalBounds.Size);
        var binding = matching.Count > 0 ? matching[_entryIndex % matching.Count] : null;
        var hasPeek = binding?.PeekImage is not null && ResolveImage(binding.PeekImage.Source) is not null;
        if (hasPeek && !_showingPeek)
        {
            _showingPeek = true;
            AnimatePeekState(showPeek: true);
            return;
        }

        _showingPeek = false;
        if (matching.Count > 1)
        {
            _entryIndex = (_entryIndex + 1) % matching.Count;
            RenderCurrent(animate: AnimationsEnabled());
        }
        else if (hasPeek)
        {
            AnimatePeekState(showPeek: false);
        }
    }

    private LiveTileBinding? CurrentBinding() =>
        _snapshot is null || _member is null
            ? null
            : _snapshot.SelectBinding(_entryIndex, _member.LocalBounds.Size);

    private void RenderCurrent(bool animate)
    {
        StopAnimations();
        _stage.Children.Clear();
        _badgeHost.Children.Clear();
        _peekLayer = null;
        _contentLayer = null;
        _peekTransform = null;
        _contentTransform = null;

        if (_snapshot is null || _snapshot.IsEmpty || _member is null)
        {
            HasActiveSurface = false;
            Visibility = Visibility.Collapsed;
            return;
        }

        var binding = CurrentBinding();
        var hasBadge = _snapshot.HasBadge;
        HasActiveSurface = binding is not null;
        if (binding is null && !hasBadge)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;
        var isDark = ActualTheme != ElementTheme.Light;

        if (binding is not null)
        {
            var isSmall = LiveTileSizeRules.ForGridSize(_member.LocalBounds.Size) == LiveTileSize.Small;
            var surface = BuildTileSurface(binding, _member, isDark, isSmall, hasBadge);
            _stage.Children.Add(surface);

            if (animate && _height > 0)
            {
                var slide = new TranslateTransform { Y = _height };
                surface.RenderTransform = slide;
                RunSlideAnimation(slide, _height, 0, 380);
            }
        }

        if (hasBadge && _snapshot.Badge is { } badge)
        {
            _badgeHost.Children.Add(BuildBadgeElement(badge, binding is not null, isDark));
        }
    }

    private UIElement BuildTileSurface(LiveTileBinding binding, TileMember member, bool isDark, bool isSmall, bool hasBadge)
    {
        var container = new Grid { Width = _width, Height = _height, IsHitTestVisible = false };

        // Base surface matches the member's themed background color so the Live Tile blends seamlessly into the wall.
        var bg = MemberBackgroundRules.GetColor(member, isDark);
        var baseOpacity = Math.Max(0.88, bg.Opacity);
        container.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(bg.A, bg.R, bg.G, bg.B)),
            Opacity = baseOpacity,
        });

        var hasBackgroundImage = false;
        if (binding.BackgroundImage is { } bgImg && ResolveImage(bgImg.Source) is { } bgPath)
        {
            hasBackgroundImage = true;
            container.Children.Add(CreateImageControl(bgPath, bgImg.Crop, fill: true));
            var overlayPercent = binding.Overlay ?? bgImg.Overlay ?? (binding.Children.Count > 0 ? 30 : 0);
            if (overlayPercent > 0)
            {
                var alpha = (byte)Math.Clamp((int)Math.Round(overlayPercent * 2.55), 0, 230);
                container.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0)),
                });
            }
        }

        // Foreground text uses crisp white over dark or background-image tiles, dark ink over light non-image tiles.
        var lightForeground = isDark || hasBackgroundImage;
        var primaryBrush = new SolidColorBrush(lightForeground ? Colors.White : Color.FromArgb(255, 24, 24, 24));
        var subtleBrush = new SolidColorBrush(lightForeground ? Color.FromArgb(190, 255, 255, 255) : Color.FromArgb(170, 24, 24, 24));

        var contentGrid = new Grid { IsHitTestVisible = false };
        var showBranding = !isSmall && binding.Branding != LiveTileBranding.None;
        var bottomReserve = showBranding || hasBadge ? 22 : (isSmall ? 4 : 8);
        var pad = isSmall ? 4 : 10;

        var bodyHost = BuildNodesPanel(binding.Children, binding.TextStacking, primaryBrush, subtleBrush, isSmall);
        bodyHost.Margin = new Thickness(pad, isSmall ? 4 : 8, pad, bottomReserve);
        contentGrid.Children.Add(bodyHost);

        if (showBranding)
        {
            var brandName = !string.IsNullOrWhiteSpace(binding.DisplayName) ? binding.DisplayName : _displayTitle;
            if (!string.IsNullOrWhiteSpace(brandName) &&
                binding.Branding is LiveTileBranding.Auto or LiveTileBranding.Name or LiveTileBranding.NameAndLogo)
            {
                var brandLabel = new TextBlock
                {
                    Text = brandName,
                    FontSize = 11,
                    Foreground = subtleBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(pad, 0, hasBadge ? 34 : pad, 5),
                };
                contentGrid.Children.Add(brandLabel);
            }
        }

        _contentLayer = contentGrid;
        _contentTransform = new TranslateTransform();
        contentGrid.RenderTransform = _contentTransform;
        container.Children.Add(contentGrid);

        if (binding.PeekImage is { } peekImg && ResolveImage(peekImg.Source) is { } peekPath)
        {
            var peekGrid = new Grid { Width = _width, Height = _height, IsHitTestVisible = false };
            peekGrid.Children.Add(CreateImageControl(peekPath, peekImg.Crop, fill: true));
            if (showBranding)
            {
                peekGrid.Children.Add(new Border
                {
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Height = 24,
                    Background = new SolidColorBrush(Color.FromArgb(115, 0, 0, 0)),
                });
                var peekBrand = !string.IsNullOrWhiteSpace(binding.DisplayName) ? binding.DisplayName : _displayTitle;
                if (!string.IsNullOrWhiteSpace(peekBrand))
                {
                    peekGrid.Children.Add(new TextBlock
                    {
                        Text = peekBrand,
                        FontSize = 11,
                        Foreground = new SolidColorBrush(Colors.White),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(pad, 0, hasBadge ? 34 : pad, 5),
                    });
                }
            }
            _peekLayer = peekGrid;
            _peekTransform = new TranslateTransform { Y = _showingPeek ? 0 : -_height };
            peekGrid.RenderTransform = _peekTransform;
            if (_showingPeek) _contentTransform.Y = _height;
            container.Children.Add(peekGrid);
        }

        return container;
    }

    private FrameworkElement BuildNodesPanel(
        IReadOnlyList<LiveTileNode> nodes,
        LiveTileStacking stacking,
        Brush primaryBrush,
        Brush subtleBrush,
        bool isSmall)
    {
        var panel = new StackPanel
        {
            Spacing = isSmall ? 1 : 2,
            VerticalAlignment = stacking switch
            {
                LiveTileStacking.Center => VerticalAlignment.Center,
                LiveTileStacking.Bottom => VerticalAlignment.Bottom,
                _ => VerticalAlignment.Top,
            },
        };

        foreach (var node in nodes)
        {
            switch (node)
            {
                case LiveTileTextNode text:
                    panel.Children.Add(CreateTextControl(text, primaryBrush, subtleBrush, isSmall));
                    break;
                case LiveTileImageNode img when ResolveImage(img.Source) is { } localPath:
                    var imgCtrl = CreateImageControl(localPath, img.Crop, fill: false);
                    imgCtrl.MaxHeight = Math.Max(28, _height * 0.48);
                    imgCtrl.Margin = img.RemoveMargin ? new Thickness(0) : new Thickness(0, 2, 0, 2);
                    imgCtrl.HorizontalAlignment = ToHorizontalAlignment(img.Align);
                    panel.Children.Add(imgCtrl);
                    break;
                case LiveTileGroupNode group when group.Subgroups.Count > 0:
                    panel.Children.Add(CreateGroupControl(group, primaryBrush, subtleBrush, isSmall));
                    break;
            }
        }
        return panel;
    }

    private Grid CreateGroupControl(LiveTileGroupNode group, Brush primaryBrush, Brush subtleBrush, bool isSmall)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        var visibleSubgroups = new List<(LiveTileSubgroup Sub, StackPanel Panel)>(group.Subgroups.Count);
        foreach (var sub in group.Subgroups)
        {
            var subPanel = (StackPanel)BuildNodesPanel(sub.Children, sub.TextStacking, primaryBrush, subtleBrush, isSmall);
            if (subPanel.Children.Count > 0)
                visibleSubgroups.Add((sub, subPanel));
        }
        for (var i = 0; i < visibleSubgroups.Count; i++)
        {
            var (sub, subPanel) = visibleSubgroups[i];
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(sub.Weight ?? 1, GridUnitType.Star),
            });
            Grid.SetColumn(subPanel, i);
            grid.Children.Add(subPanel);
        }
        return grid;
    }

    private static TextBlock CreateTextControl(LiveTileTextNode node, Brush primaryBrush, Brush subtleBrush, bool isSmall)
    {
        var (fontSize, weight, subtle) = node.Style switch
        {
            LiveTileTextStyle.Caption => (11d, FontWeights.Normal, false),
            LiveTileTextStyle.CaptionSubtle => (11d, FontWeights.Normal, true),
            LiveTileTextStyle.Body => (13d, FontWeights.Normal, false),
            LiveTileTextStyle.BodySubtle => (13d, FontWeights.Normal, true),
            LiveTileTextStyle.Base => (13d, FontWeights.SemiBold, false),
            LiveTileTextStyle.BaseSubtle => (13d, FontWeights.SemiBold, true),
            LiveTileTextStyle.Subtitle => (16d, FontWeights.SemiBold, false),
            LiveTileTextStyle.SubtitleSubtle => (16d, FontWeights.SemiBold, true),
            LiveTileTextStyle.Title => (20d, FontWeights.Normal, false),
            LiveTileTextStyle.TitleSubtle => (20d, FontWeights.Normal, true),
            LiveTileTextStyle.TitleNumeral => (20d, FontWeights.Light, false),
            LiveTileTextStyle.Subheader => (26d, FontWeights.Light, false),
            LiveTileTextStyle.SubheaderSubtle => (26d, FontWeights.Light, true),
            LiveTileTextStyle.SubheaderNumeral => (26d, FontWeights.Light, false),
            LiveTileTextStyle.Header => (34d, FontWeights.Light, false),
            LiveTileTextStyle.HeaderSubtle => (34d, FontWeights.Light, true),
            LiveTileTextStyle.HeaderNumeral => (34d, FontWeights.Light, false),
            _ => (13d, FontWeights.Normal, false),
        };
        if (isSmall && fontSize > 18) fontSize = 18;

        return new TextBlock
        {
            Text = node.Text,
            FontSize = fontSize,
            FontWeight = weight,
            Foreground = subtle ? subtleBrush : primaryBrush,
            TextWrapping = node.Wrap ? TextWrapping.WrapWholeWords : TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = node.MaxLines ?? (node.Wrap ? 3 : 1),
            HorizontalAlignment = ToHorizontalAlignment(node.Align),
            TextAlignment = node.Align switch
            {
                LiveTileTextAlign.Center => TextAlignment.Center,
                LiveTileTextAlign.Right => TextAlignment.Right,
                _ => TextAlignment.Left,
            },
        };
    }

    private FrameworkElement CreateImageControl(string localPath, LiveTileImageCrop crop, bool fill)
    {
        var decodeWidth = (int)Math.Clamp(Math.Ceiling(_width * 2), 64, 512);
        var bitmap = new BitmapImage
        {
            DecodePixelWidth = decodeWidth,
            UriSource = new Uri(localPath, UriKind.Absolute),
        };
        if (crop == LiveTileImageCrop.Circle)
        {
            var size = fill ? Math.Min(_width, _height) : Math.Min(42, Math.Max(28, _height * 0.4));
            return new Ellipse
            {
                Width = size,
                Height = size,
                Fill = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.UniformToFill },
            };
        }
        return new Image
        {
            Source = bitmap,
            Stretch = fill ? Stretch.UniformToFill : Stretch.Uniform,
        };
    }

    private static Border BuildBadgeElement(LiveTileBadge badge, bool hasLiveSurface, bool isDark)
    {
        var bgColor = hasLiveSurface
            ? Color.FromArgb(190, 0, 0, 0)
            : (isDark ? Color.FromArgb(220, 20, 20, 20) : Color.FromArgb(220, 32, 32, 32));
        var pill = new Border
        {
            Background = new SolidColorBrush(bgColor),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(5, 1, 5, 1),
            MinWidth = 16,
            MinHeight = 16,
        };

        if (badge.DisplayNumber is { } number)
        {
            pill.Child = new TextBlock
            {
                Text = number,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        else
        {
            var glyph = badge.Glyph switch
            {
                LiveTileBadgeGlyph.NewMessage => "\uE715",
                LiveTileBadgeGlyph.Alert => "\uE7BA",
                LiveTileBadgeGlyph.Alarm => "\uE823",
                LiveTileBadgeGlyph.Available => "\uE73E",
                LiveTileBadgeGlyph.Away => "\uE823",
                LiveTileBadgeGlyph.Busy => "\uE711",
                LiveTileBadgeGlyph.Paused => "\uE769",
                LiveTileBadgeGlyph.Playing => "\uE768",
                LiveTileBadgeGlyph.Unavailable => "\uE711",
                LiveTileBadgeGlyph.Error => "\uE783",
                LiveTileBadgeGlyph.Attention => "\uE7BA",
                _ => "\uE946",
            };
            pill.Child = new FontIcon
            {
                Glyph = glyph,
                FontSize = 10,
                Foreground = new SolidColorBrush(Colors.White),
            };
        }
        return pill;
    }

    private void AnimatePeekState(bool showPeek)
    {
        if (_peekTransform is null || _contentTransform is null || _height <= 0) return;
        StopAnimations();
        var peekTarget = showPeek ? 0d : -_height;
        var contentTarget = showPeek ? _height : 0d;

        if (!AnimationsEnabled())
        {
            _peekTransform.Y = peekTarget;
            _contentTransform.Y = contentTarget;
            return;
        }

        var sb = new Storyboard();
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(420));

        var a1 = new DoubleAnimation { To = peekTarget, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(a1, _peekTransform);
        Storyboard.SetTargetProperty(a1, "Y");
        sb.Children.Add(a1);

        var a2 = new DoubleAnimation { To = contentTarget, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(a2, _contentTransform);
        Storyboard.SetTargetProperty(a2, "Y");
        sb.Children.Add(a2);

        _activeStoryboard = sb;
        sb.Begin();
    }

    private void RunSlideAnimation(TranslateTransform target, double from, double to, int milliseconds)
    {
        var sb = new Storyboard();
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Y");
        sb.Children.Add(anim);
        _activeStoryboard = sb;
        sb.Begin();
    }

    private void StopAnimations()
    {
        if (_activeStoryboard is not null)
        {
            try { _activeStoryboard.Stop(); } catch { }
            _activeStoryboard = null;
        }
    }

    private string? ResolveImage(string? sourceUri) =>
        _snapshot is null || string.IsNullOrWhiteSpace(sourceUri)
            ? null
            : _resolveImage?.Invoke(_snapshot.AppIdentity, sourceUri);

    private static HorizontalAlignment ToHorizontalAlignment(LiveTileTextAlign align) => align switch
    {
        LiveTileTextAlign.Center => HorizontalAlignment.Center,
        LiveTileTextAlign.Right => HorizontalAlignment.Right,
        _ => HorizontalAlignment.Left,
    };

    private static bool AnimationsEnabled()
    {
        try { return MotionSettings.AnimationsEnabled; }
        catch { return true; }
    }
}
