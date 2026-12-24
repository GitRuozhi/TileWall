using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TileWall.Core.Imaging;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Views.Feedback;

namespace TileWall.Views;

internal enum MemberTileShell { Toggle, Grid }
internal enum MemberTileContentMode { Preview, Batch, Editor, Wall }

/// <summary>
/// Shared member-tile owner for preview rows. The root toggle and its tooltip stay
/// alive while the member and inner view are updated in place.
/// </summary>
internal sealed class MemberTile
{
    private enum ContentKind { None, Image, Clock, Calendar, Weather, Search }

    private readonly FrameworkElement? _host;
    private readonly FrameworkElement? _preview;
    private readonly WallMetrics _metrics;
    private readonly WallVisualStyle _style;
    private readonly double _scale;
    private readonly MemberTileShell _shell;
    private readonly MemberTileContentMode _contentMode;
    private readonly Grid _card = new();
    private readonly List<(Grid Anchor, Border Outline, Border Check)> _selection = [];
    private readonly WallMemberVisualFactory.ButtonInteraction? _interaction;
    private PuzzleCanvasView? _view;
    private ClockMemberView? _clock;
    private CalendarMemberView? _calendar;
    private WeatherMemberView? _weather;
    private SearchMemberView? _search;
    private Button? _activation;
    private Grid? _wallContentHost;
    private WallMemberVisualFactory.ButtonInteraction? _wallInteraction;
    private FrameworkElement? _content;
    private ContentKind _kind;
    private WallMember? _member;
    private ImportCandidateCover? _cover;
    private bool _selected;
    private bool _enabled = true;
    private string? _targetTip;
    private bool _targetSuppressed;
    private bool _hasTooltipOverride;
    private string? _tooltipOverride;
    private CalendarBrowsePosition _calendarPosition;

    internal MemberTile(FrameworkElement? host, FrameworkElement? preview, WallMetrics metrics, WallVisualStyle style,
        double scale, bool hideWeatherLocation = false, MemberTileShell shell = MemberTileShell.Toggle,
        MemberTileContentMode contentMode = MemberTileContentMode.Preview)
    {
        _host = host; _preview = preview; _metrics = metrics; _style = style;
        _scale = double.IsFinite(scale) && scale > 0 ? scale : 1;
        _shell = shell;
        _contentMode = contentMode;
        HideWeatherLocation = hideWeatherLocation;
        var corners = WallCornerStyle.TileCorners(style);
        if (shell == MemberTileShell.Toggle)
        {
            Toggle = new ToggleButton
            {
                Content = _card, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                MinWidth = 0, MinHeight = 0, CornerRadius = corners,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
            _interaction = WallMemberVisualFactory.ConfigureInteraction(Toggle, _card, corners,
                hover =>
                {
                    if (_member is PuzzleMember) { if (!hover) _view?.SetHoveredPartition(null); }
                    else _view?.SetExternalHover(hover);
                }, deferHoverExit: true);
        }
        else _card.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Root = Toggle ?? (FrameworkElement)_card;
        Root.PointerEntered += UpdatePartitionHover;
        Root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(UpdatePartitionHover), true);
        Root.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            _view?.SetHoveredPartition(null);
            _view?.SetExternalHover(false);
        }), true);
    }

    private bool HideWeatherLocation { get; }
    internal ToggleButton? Toggle { get; }
    internal FrameworkElement Root { get; }
    internal WallMember? Member => _member;
    internal Button? Activation => _activation;
    internal Grid? WallContentHost => _wallContentHost;
    internal WeatherMemberView? Weather => _weather;
    internal SearchMemberView? Search => _search;
    internal WallMemberVisualFactory.ButtonInteraction? Interaction => _wallInteraction ?? _calendar?.DragInteraction;
    internal CalendarBrowsePosition CalendarPosition
    {
        get => _calendarPosition;
        set => _calendarPosition = value;
    }
    internal event Action<Button, int>? PartitionCreated;
    internal event Action? ContentChanged;
    private FrameworkElement HitOwner => Toggle ?? _content ?? (FrameworkElement)_card;
    internal Grid Card => _card;
    internal PuzzleCanvasView? View => _view;
    internal ClockMemberView? Clock => _clock;
    internal CalendarMemberView? Calendar => _calendar;

    internal void Apply(WallMember member, string displayName, string? targetCommand, bool? targetIsFolder,
        double width, double height, bool enabled, string? blockedReason)
    {
        Root.Width = width; Root.Height = height;
        _card.Width = width; _card.Height = height;
        var previousMember = _member;
        var kind = KindOf(member);
        var keep = false;
        if (kind == _kind)
        {
            if (kind == ContentKind.Image && _view is { } view && previousMember?.GetType() == member.GetType())
                keep = MemberPresentationRules.CanReuseVisualScene(previousMember, member) ||
                       view.UpdateMember(WallMemberVisualFactory.Project(member), targetIsFolder);
            else if (kind != ContentKind.Image && previousMember is { } previous && previous.Equals(member))
                keep = true;
        }
        _member = member;
        if (!keep)
        {
            ReplaceContent(member, kind, targetIsFolder);
        }
        var targetTip = _hasTooltipOverride ? _tooltipOverride
            : WallMemberVisualFactory.TargetTooltip(member, targetCommand);
        _targetTip = targetTip;
        AutomationProperties.SetName(Root, displayName);
        if (!ReferenceEquals(HitOwner, Root))
        {
            AutomationProperties.SetName(HitOwner, displayName);
            AutomationProperties.SetHelpText(Root, targetTip ?? string.Empty);
        }
        if (_view is { } puzzleView)
        {
            var helpText = targetTip ?? string.Empty;
            foreach (var partButton in puzzleView.Children.OfType<Button>())
                AutomationProperties.SetHelpText(partButton, helpText);
        }
        HoverTip.Set(HitOwner, _targetSuppressed ? null : targetTip, hoverRegion: _preview, isTile: true);
        SetAvailability(enabled, blockedReason);
    }

    internal void SetAvailability(bool enabled, string? reason)
    {
        _enabled = enabled;
        if (Toggle is not null) Toggle.IsEnabled = enabled;
        _card.Opacity = enabled ? 1 : .5;
        if (enabled)
        {
            if (_cover is not null)
            {
                _cover.SetReason(null, _preview);
                _card.Children.Remove(_cover);
                _cover = null;
            }
        }
        else
        {
            _cover ??= new ImportCandidateCover();
            _cover.SetReason(reason, _preview, _host);
            if (!_card.Children.Contains(_cover)) _card.Children.Add(_cover);
            else if (!ReferenceEquals(_card.Children[^1], _cover))
            {
                _card.Children.Remove(_cover);
                _card.Children.Add(_cover);
            }
        }
        AutomationProperties.SetItemStatus(Root, enabled ? string.Empty : reason ?? string.Empty);
        if (Toggle is not null)
            AutomationProperties.SetHelpText(Root, enabled ? (_targetTip ?? string.Empty) : (reason ?? _targetTip ?? string.Empty));
    }

    internal void SetSelected(bool selected)
    {
        _selected = selected;
        ApplySelection();
    }

    internal void SetTargetSuppressed(bool suppressed)
    {
        if (_targetSuppressed == suppressed) return;
        _targetSuppressed = suppressed;
        HoverTip.Set(HitOwner, suppressed ? null : _targetTip, hoverRegion: _preview, isTile: true);
    }

    internal void SetTooltipText(string? text)
    {
        _hasTooltipOverride = true;
        _tooltipOverride = text;
        _targetTip = text;
        HoverTip.Set(HitOwner, _targetSuppressed ? null : text, hoverRegion: _preview, isTile: true);
    }

    internal void SetFrame(PuzzleFrame? frame) => _view?.UpdateFrame(frame);
    internal void UpdateTransition(MemberTransition transition) => _view?.UpdateTransition(transition);

    internal void RefreshComponents(DateTimeOffset instant, DateOnly today)
    {
        _clock?.Refresh(instant);
        _calendar?.RefreshDate(today);
    }

    internal void Release()
    {
        HoverTip.Set(HitOwner, null);
        if (_cover is not null)
        {
            _cover.SetReason(null, _preview);
            _card.Children.Remove(_cover);
            _cover = null;
        }
        RemoveSelection();
        _interaction?.Reset();
        _view?.StopTransientFeedback();
        _view?.UpdateFrame(null);
    }

    private static ContentKind KindOf(WallMember member) => member switch
    {
        ClockMember => ContentKind.Clock,
        CalendarMember => ContentKind.Calendar,
        WeatherMember => ContentKind.Weather,
        SearchMember => ContentKind.Search,
        _ => ContentKind.Image,
    };

    private void ReplaceContent(WallMember member, ContentKind kind, bool? targetIsFolder)
    {
        RemoveSelection();
        if (_content is not null)
        {
            if (!ReferenceEquals(_content, Toggle)) HoverTip.Set(_content, null);
            _view?.StopTransientFeedback();
            _view?.SetHoveredPartition(null);
            _card.Children.Remove(_content);
        }
        _view = null; _clock = null; _calendar = null; _content = null; _kind = ContentKind.None;
        _weather = null; _search = null; _activation = null; _wallContentHost = null; _wallInteraction = null;
        FrameworkElement content;
        if (member is ClockMember clockMember)
        {
            _clock = new ClockMemberView(clockMember, _metrics, _style);
            content = _contentMode == MemberTileContentMode.Wall
                ? WallActivation(member, _clock)
                : _clock;
        }
        else if (member is CalendarMember calendarMember)
        {
            _calendar = WallMemberVisualFactory.CreateCalendar(calendarMember, _metrics, _style,
                interactive: _contentMode == MemberTileContentMode.Wall,
                canDrag: _contentMode == MemberTileContentMode.Wall, position: _calendarPosition);
            content = _calendar;
        }
        else if (member is SearchMember)
        {
            _search = new SearchMemberView(_style, interactive: _contentMode == MemberTileContentMode.Wall,
                canDrag: _contentMode == MemberTileContentMode.Wall);
            content = _search;
        }
        else if (member is WeatherMember weather)
        {
            _weather = WallMemberVisualFactory.CreateWeather(
                HideWeatherLocation ? weather with { LocationKey = null, LocationLabel = null } : weather,
                _metrics, _style);
            content = _contentMode == MemberTileContentMode.Wall
                ? WallActivation(member, _weather)
                : _weather;
        }
        else
        {
            var isPuzzle = member is PuzzleMember;
            var interactive = _contentMode == MemberTileContentMode.Wall;
            var externalInteraction = _contentMode == MemberTileContentMode.Preview && !isPuzzle;
            var previewHover = _contentMode is MemberTileContentMode.Batch or MemberTileContentMode.Editor ||
                _contentMode == MemberTileContentMode.Preview && isPuzzle;
            _view = WallMemberVisualFactory.Create(member, null, _metrics, _scale, _style,
                partitionCreated: (button, index) => PartitionCreated?.Invoke(button, index),
                interactive: interactive, externalInteraction: externalInteraction, targetIsFolder: targetIsFolder,
                previewHover: previewHover);
            if (_contentMode == MemberTileContentMode.Preview) _view.IsHitTestVisible = isPuzzle;
            content = _view;
        }
        _content = content; _kind = kind;
        _card.Children.Insert(0, content);
        BuildSelection();
        if (_cover is not null)
        {
            _card.Children.Remove(_cover);
            _card.Children.Add(_cover);
        }
        ContentChanged?.Invoke();
    }

    private FrameworkElement WallActivation(WallMember member, FrameworkElement view)
    {
        var corners = WallCornerStyle.TileCorners(_style);
        _wallContentHost = new Grid { CornerRadius = corners, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        _wallContentHost.Children.Add(view);
        _activation = new Button
        {
            Content = _wallContentHost, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            CornerRadius = corners, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Tag = $"member:{member.Id}",
        };
        AutomationProperties.SetAutomationId(_activation, $"member-{member.Id}");
        _wallInteraction = WallMemberVisualFactory.ConfigureInteraction(_activation, _wallContentHost, corners);
        return _activation;
    }

    private void BuildSelection()
    {
        if (_contentMode is MemberTileContentMode.Editor or MemberTileContentMode.Wall) return;
        IEnumerable<Grid> surfaces = _view?.PreviewPartitions is { Count: > 0 } partitions ? partitions : [_card];
        foreach (var surface in surfaces)
        {
            var (outline, check) = WallMemberVisualFactory.AddSelection(
                surface, WallCornerStyle.TileCorners(_style));
            _selection.Add((surface, outline, check));
        }
        ApplySelection();
    }

    private void ApplySelection()
    {
        var visibility = _selected ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (_, outline, check) in _selection)
            outline.Visibility = check.Visibility = visibility;
    }

    private void RemoveSelection()
    {
        foreach (var (anchor, outline, check) in _selection)
        {
            anchor.Children.Remove(outline);
            anchor.Children.Remove(check);
        }
        _selection.Clear();
    }

    private void UpdatePartitionHover(object sender, PointerRoutedEventArgs e)
    {
        if (_view is not { PreviewHover: true } view) return;
        view.SetHoveredPartition(_enabled ? view.PartitionAt(e.GetCurrentPoint(view).Position) : null);
    }
}
