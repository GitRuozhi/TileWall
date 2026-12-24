using System.Globalization;
using Microsoft.UI.Xaml;
using System.Numerics;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using TileWall.Core.Grid;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Core.Components;
using TileWall.Resources;
using TileWall.Graphics;
using TileWall.Views.Feedback;
using Windows.Foundation;
using Windows.UI;
using Colors = Microsoft.UI.Colors;
using MenuAction = TileWall.Core.Settings.WallContextMenuActions;

namespace TileWall.Views;

/// <summary>Projection of the committed document or an explicit layout proposal.</summary>
public sealed partial class WallSurface : Canvas
{
    private const byte GridCellOpacity = 13;
    private const double UnmatchedSearchOpacity = 0.12;
    private readonly WallMetrics _metrics = new();
    internal WallMetrics Metrics => _metrics;
    private WallMemberVisualFactory.ButtonInteraction? _dropHover;
    internal bool HasDropHover => _dropHover is not null;
    private readonly Dictionary<string, Border> _cues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MemberTile> _puzzles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PuzzleFrame?> _puzzleFrames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> _titleEditors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<bool, string?>> _titleEditFinishers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action> _titleEditReleases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Border> _groupTitleFeedback = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _titleViews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _groupTitles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WallMember> _memberModels = new(StringComparer.Ordinal);
    private (int Columns, int Rows, WallVisualStyle Style, ElementTheme Theme, bool Show, string Titles)? _gridKey;
    private double _renderScale;
    private WallLanguageMode? _renderLanguage;
    private bool _animatePlacement;
    private readonly Windows.UI.ViewManagement.UISettings _motionSettings = new();
    public long VisualCreationCount { get; private set; }
    public long GridCreationCount { get; private set; }
    private readonly HashSet<MenuFlyout> _openContextMenus = [];
    private Canvas? _gridBackground;
    private double _viewportMinimumWidth, _viewportMinimumHeight;
    private bool _automaticHeightPresentation;
    private double _heightPresentationMinimum;
    private double _heightGridProgress, _heightGridFromProgress;
    private readonly Dictionary<Canvas, double> _heightGridLayers = [];
    private CalendarMemberView? _calendarWithFeedback;
    private CalendarBrowseSession _calendarBrowsing = new();
    private DateOnly _calendarDate = CalendarMemberView.LocalDate(DateTimeOffset.Now);
    private string? _searchId;
    private string _searchQuery = string.Empty;
    private IReadOnlySet<string>? _searchNonMatches;
    private WallDocument? _document;
    private string? _dragMemberId;
    private string? _dragGroupId;
    private bool _dragAllowed;
    private Border? _groupDragVisual, _groupDropTarget;
    private CornerRadius WallCorners => WallCornerStyle.Corners(_document!.Settings.VisualStyle);

    public Func<WallMember, string?>? ResolveEntryPath { get; set; }
    internal Func<string, string?>? ResolveTargetCommand { get; set; }
    public Func<WallMember, string?>? ResolveLocationTarget { get; set; }
    public Func<string, PuzzleFrame?>? ResolvePuzzleFrame { get; set; }
    internal Func<string, PuzzleFrame?>? ResolveMenuFrame { get; set; }
    internal Func<string, PreparedAutomaticIconSeries?>? ResolvePreparedIconSeries { get; set; }
    public Func<string, double>? ResolvePuzzleProgress { get; set; }
    public Func<string, MemberTransition?>? ResolvePuzzleTransition { get; set; }
    public Func<string, bool>? CanAdvanceMemberImage { get; set; }
    internal Func<WallSettings>? ReadCommittedMenuSettings { get; set; }
    private bool _imagesActive;
    public bool ImagesActive
    {
        get => _imagesActive;
        set
        {
            if (_imagesActive == value) return;
            _imagesActive = value;
            UpdateSearchSelectionMotion();
        }
    }
    internal bool IsSecondaryView { get; init; }
    internal bool HasDateTimeComponents => _puzzles.Values.Any(tile => tile.Clock is not null || tile.Calendar is not null);

    public WallGeometry? Geometry { get; private set; }
    public event Action<string>? MemberInvoked;
    internal event Action<string>? MemberPinRequested;
    internal Func<WallMember, bool?>? CanPinMember { get; set; }
    internal Func<WallMember, WallMember?>? FindPinnedMember { get; set; }
    internal Func<WallMember, bool?>? CanAdminRecent { get; set; }
    internal Func<WallMember, bool?>? CanLocateRecent { get; set; }
    internal Func<WallMember, MemberContextMenuScope, MemberContextMenuCapabilities>? ResolveMemberMenuCapabilities { get; set; }
    public event Action<string>? MemberEditRequested;
    public event Action<string>? MemberRemoveRequested;
    public event Action<string>? MemberAdminRequested;
    public event Action<string>? MemberLocationRequested;
    public event Action<string>? MemberAppSettingsRequested;
    public event Action<string>? MemberUninstallRequested;
    public event Action<string>? MemberEmptyRecycleBinRequested;
    public event Action<string>? MemberComputerManagementRequested;
    public event Action<string>? MemberSystemPropertiesRequested;
    public event Action<string, GridSize>? MemberSizeRequested;
    internal event Action<string, string>? SecondaryCalendarRequested;
    internal event Action<string?>? CalendarFeedbackChanged;
    public event Func<string, string?, string?>? GroupRenameRequested;
    public event Action<string>? GroupEditRequested;
    public event Action<string>? GroupUnpinRequested;
    internal event Action<string>? AutomaticGroupEditRequested;
    public event Action<string?, int>? NewTileRequested;
    public event Action<string>? MemberNextImageRequested;
    public event Action<string?, int>? NewClockRequested;
    internal event Action<string?, int>? NewCalendarRequested;
    internal event Action<string?, int>? NewSearchRequested;
    internal event Action<string>? SearchQueryChanged, SearchSubmitted;
    internal event Action? SearchEscapeRequested;
    public event Action? SettingsRequested;
    public event Action<string?, int>? ImportRequested;
    public event Action? TitleEditFinished;
    public event Action<bool>? ContextMenuVisibilityChanged;
    public bool HasActiveTitleEdit => _titleEditors.Values.Any(editor => editor.Visibility == Visibility.Visible);

    public void FocusMember(string id)
    {
        if (id == _searchId) FocusSearch();
        else if (_puzzles.TryGetValue(id, out var tile))
        {
            if (tile.Activation is { } button) button.Focus(FocusState.Programmatic);
            else if (tile.Calendar is { } calendar) calendar.FocusDragSurface();
            else if (tile.Search is { } search) search.FocusInput();
            else if (tile.View is { } view)
                view.Children.OfType<Button>().FirstOrDefault()?.Focus(FocusState.Programmatic);
        }
    }

    private MemberTile? SearchTile() =>
        _searchId is { } id && _puzzles.TryGetValue(id, out var tile) ? tile : null;
    internal bool FocusSearch() => !HasActiveTitleEdit && SearchTile()?.Search?.FocusInput() == true;
    internal void ResetSearchInput() => SearchTile()?.Search?.ResetSession();

    internal void ApplySearch(string query, IReadOnlySet<string>? nonMatches)
    {
        _searchQuery = query;
        SearchTile()?.Search?.SetQuery(query);
        if (ReferenceEquals(_searchNonMatches, nonMatches)) return;
        _searchNonMatches = nonMatches;
        foreach (var (id, tile) in _puzzles) ApplySearchAppearance(id, tile);
        UpdateRecentItemInteraction();
    }

    private void ApplySearchAppearance(string id, FrameworkElement view)
    {
        var matches = _searchNonMatches?.Contains(id) != true;
        view.Opacity = SearchOpacity(id);
        if (!matches && view is PuzzleCanvasView puzzle) puzzle.StopTransientFeedback();
        if (!matches && view is CalendarMemberView calendar) calendar.EndDateEdit();
        view.IsHitTestVisible = matches;
    }

    private void ApplySearchAppearance(string id, MemberTile tile)
    {
        var matches = _searchNonMatches?.Contains(id) != true;
        tile.Root.Opacity = SearchOpacity(id);
        tile.Root.IsHitTestVisible = matches;
        if (tile.View is { } view)
        {
            view.IsHitTestVisible = matches;
            if (!matches) view.StopTransientFeedback();
        }
        if (!matches) tile.Calendar?.EndDateEdit();
    }

    private double SearchOpacity(string id) => _searchNonMatches?.Contains(id) == true ? UnmatchedSearchOpacity : 1;

    public WallSurface()
    {
        _calendarBrowsing.Changed += ApplyCalendarPosition;
        Background = new SolidColorBrush(Colors.Transparent);
        XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled;
        AutomationProperties.SetAutomationId(this, "wall-surface");
        RightTapped += OnBackgroundRightTapped;
        AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler(OnWallDoubleTapped), true);
        Unloaded += (_, _) => { ClearGroupFeedback(); EndAutomaticHeightPresentation(); };
        ActualThemeChanged += (_, _) =>
        {
            RefreshGridBackground();
            foreach (var tile in _puzzles.Values) tile.Clock?.RefreshAppearance();
            RefreshCalendarAppearance();
            RefreshWeatherAppearance();
            foreach (var feedback in _groupTitleFeedback.Values)
                feedback.Background = WallGroupVisualFactory.TitleFeedback(_document!.Settings.VisualStyle, ActualTheme == ElementTheme.Dark).Background;
            if (_dragGroupId is not null) ApplyDragCue(_dragMemberId, _dragAllowed, _dragGroupId);
        };
    }

    public void SetViewportMinimum(double width, double height)
    {
        width = Math.Max(0, double.IsFinite(width) ? width : 0);
        height = Math.Max(0, double.IsFinite(height) ? height : 0);
        if (_viewportMinimumWidth == width && _viewportMinimumHeight == height) return;
        _viewportMinimumWidth = width;
        _viewportMinimumHeight = height;
        if (Geometry is null) return;
        Width = Math.Max(Geometry.WallWidth, _viewportMinimumWidth);
        Height = Math.Max(Math.Max(Geometry.WallHeight, _viewportMinimumHeight), _heightPresentationMinimum);
        RefreshGridBackground();
    }

    // Presentation only: neither this envelope nor the fading grid layers supplies
    // geometry, hit targets, rows or capacity to the layout engine.
    public void BeginAutomaticHeightPresentation()
    {
        _automaticHeightPresentation = true;
        _heightGridProgress = _heightGridFromProgress = 0;
        _heightPresentationMinimum = Math.Max(_heightPresentationMinimum, Height);
        foreach (var layer in _heightGridLayers.Keys.ToArray())
        {
            if (!ReferenceEquals(layer, _gridBackground) && layer.Opacity < .002)
            { Children.Remove(layer); _heightGridLayers.Remove(layer); }
            else _heightGridLayers[layer] = layer.Opacity;
        }
        if (_gridBackground is { } grid) _heightGridLayers[grid] = grid.Opacity;
    }

    public void AdvanceAutomaticHeightPresentation(double progress)
    {
        if (!_automaticHeightPresentation) return;
        _heightGridProgress = progress;
        var segment = Math.Clamp((progress - _heightGridFromProgress) /
            Math.Max(.000001, 1 - _heightGridFromProgress), 0, 1);
        foreach (var (layer, opacity) in _heightGridLayers)
            if (!ReferenceEquals(layer, _gridBackground)) layer.Opacity = opacity * (1 - segment);
        if (_gridBackground is { } grid)
        {
            var from = _heightGridLayers.GetValueOrDefault(grid);
            grid.Opacity = from + (1 - from) * segment;
        }
    }

    public void EndAutomaticHeightPresentation()
    {
        if (!_automaticHeightPresentation) return;
        _automaticHeightPresentation = false;
        foreach (var layer in _heightGridLayers.Keys)
            if (!ReferenceEquals(layer, _gridBackground)) Children.Remove(layer);
        _heightGridLayers.Clear();
        _heightPresentationMinimum = 0;
        if (_gridBackground is { } grid) grid.Opacity = 1;
        if (Geometry is not null) Height = Math.Max(Geometry.WallHeight, _viewportMinimumHeight);
        RefreshGridBackground();
    }

    public void Render(WallDocument document, WallGeometry? measuredGeometry = null, double? rasterizationScale = null)
    {
        var scale = rasterizationScale ?? XamlRoot?.RasterizationScale ?? 1;
        var resetAppearance = _document is not null && (_document.Settings.VisualStyle != document.Settings.VisualStyle ||
            _document.Settings.LanguageMode != document.Settings.LanguageMode ||
            _renderLanguage != ProductStrings.Language || _renderScale != scale);
        _animatePlacement = !IsSecondaryView && _document is not null && !resetAppearance && PlacementAnimationsEnabled();
        if (resetAppearance) ResetProjection();
        _renderScale = scale;
        _renderLanguage = ProductStrings.Language;
        var geometry = measuredGeometry ?? WallLayoutEngine.Measure(document, _metrics);
        var groups = document.Lanes.SelectMany(l => l.Groups).ToDictionary(g => g.Id, StringComparer.Ordinal);
        var members = groups.Values.SelectMany(g => g.Members).ToDictionary(m => m.Id, StringComparer.Ordinal);
        _document = document;
        Geometry = geometry;
        Width = Math.Max(geometry.WallWidth, _viewportMinimumWidth);
        Height = Math.Max(Math.Max(geometry.WallHeight, _viewportMinimumHeight), _heightPresentationMinimum);
        foreach (var id in _memberModels.Keys.Where(id => !members.ContainsKey(id)).ToArray()) RemoveMemberView(id);
        foreach (var id in _titleViews.Keys.Where(id => !groups.ContainsKey(id)).ToArray()) RemoveGroupView(id);
        RefreshGridBackground();
        foreach (var placed in geometry.Groups)
        {
            var group = groups[placed.GroupId];
            if (!_titleViews.TryGetValue(group.Id, out var title) || _groupTitles[group.Id] != group.Title)
            {
                RemoveGroupView(group.Id);
                _titleViews[group.Id] = title = CreateTitle(group, placed.TitleBounds);
                _groupTitles[group.Id] = group.Title;
                VisualCreationCount++;
            }
            AddAt(title, WallGroupVisualFactory.TitleControlBounds(placed.TitleBounds, _metrics.TitleInteractionHeight));
            foreach (var memberPlace in placed.Members)
            {
                var member = members[memberPlace.MemberId];
                // Placement and import-claim metadata do not change a member's visual scene.
                // Retaining this tree preserves image requests, transitions, menus and clock fits.
                var reusable = _memberModels.TryGetValue(member.Id, out var old) && SamePresentation(old, member);
                if (!reusable) RemoveMemberView(member.Id);
                if (member is TileMember or PuzzleMember)
                {
                    var created = false;
                    if (!_puzzles.TryGetValue(member.Id, out var tile))
                    {
                        _puzzles.Add(member.Id, tile = CreateMemberTile(member));
                        VisualCreationCount++;
                        created = true;
                    }
                    else if (member.Images.Kind == MemberImageSourceKind.Single)
                        PresentAnimatedPuzzleFrame(member.Id, WallPuzzleFrameFor(member.Id));
                    var viewBefore = tile.View;
                    tile.Apply(member, WallMemberVisualFactory.ResolveTitle(member),
                        ResolveTargetCommand?.Invoke(member.Id), null,
                        memberPlace.Bounds.Width, memberPlace.Bounds.Height, true, null);
                    if (created || !ReferenceEquals(tile.View, viewBefore))
                    {
                        tile.SetFrame(WallPuzzleFrameFor(member.Id));
                        if (ResolveAnimatedPuzzleFrame?.Invoke(member.Id) is null &&
                            ResolvePuzzleTransition?.Invoke(member.Id) is { } transition)
                            tile.UpdateTransition(transition);
                    }
                    ApplySearchAppearance(member.Id, tile);
                    if (tile.View is { } view)
                        AutomationProperties.SetAutomationId(view, $"puzzle-{member.Id}");
                    AddAt(tile.Root, memberPlace.Bounds);
                    _memberModels[member.Id] = member;
                    continue;
                }
                if (!_puzzles.TryGetValue(member.Id, out var componentTile))
                {
                    _puzzles.Add(member.Id, componentTile = CreateMemberTile(member));
                    VisualCreationCount++;
                }
                if (member is SearchMember) _searchId = member.Id;
                if (member is CalendarMember)
                    componentTile.CalendarPosition = _calendarBrowsing.PositionFor(member.Id);
                componentTile.Apply(member, WallMemberVisualFactory.ResolveTitle(member), null, null,
                    memberPlace.Bounds.Width, memberPlace.Bounds.Height, true, null);
                if (member is SearchMember) componentTile.Search?.SetQuery(_searchQuery);
                else if (member is CalendarMember) componentTile.Calendar?.RefreshDate(_calendarDate);
                else if (member is WeatherMember) PresentWeatherAccessibility(componentTile);
                ApplySearchAppearance(member.Id, componentTile);
                AddAt(componentTile.Root, memberPlace.Bounds);
                _memberModels[member.Id] = member;
            }
            if (!_groupTitleFeedback.TryGetValue(placed.GroupId, out var feedback))
                _groupTitleFeedback.Add(placed.GroupId, feedback = WallGroupVisualFactory.TitleFeedback(document.Settings.VisualStyle, ActualTheme == ElementTheme.Dark));
            AddAt(feedback, WallGroupVisualFactory.TitleControlBounds(placed.TitleBounds, _metrics.TitleInteractionHeight));
            Canvas.SetZIndex(feedback, -1);
        }
        RefreshRecentlyUsedItems();
        if (_dragMemberId is not null || _dragGroupId is not null)
            ApplyDragCue(_dragMemberId, _dragAllowed, _dragGroupId);
        RefreshSearchSelection();
    }

    private bool SamePresentation(WallMember old, WallMember member)
    {
        // Sync runs before Render. Only its verified legacy binding keeps the exact
        // displayed frame; a genuine source change clears or replaces that frame.
        var retainsPreparedAutomaticFrame = old.ResourceOrigin == MemberResourceOrigin.Local &&
            member.ResourceOrigin == MemberResourceOrigin.Local &&
            old.Images is { Kind: MemberImageSourceKind.Automatic, IconSeries: null } &&
            member.Images is { Kind: MemberImageSourceKind.Automatic, IconSeries: not null } &&
            _puzzleFrames.TryGetValue(member.Id, out var displayed) && displayed is not null &&
            ReferenceEquals(displayed, WallPuzzleFrameFor(member.Id));
        return MemberPresentationRules.CanReuseVisualScene(old, member, retainsPreparedAutomaticFrame);
    }

    private void RemoveMemberView(string id)
    {
        if (_puzzles.Remove(id, out var tile))
        {
            tile.Weather?.SetRunning(false);
            if (tile.Calendar is { } calendar) SetCalendarFeedback(calendar, null);
            tile.Interaction?.Reset();
            tile.View?.StopTransientFeedback();
            tile.Release();
            Children.Remove(tile.Root);
        }
        if (_searchId == id) _searchId = null;
        _memberModels.Remove(id); _puzzleFrames.Remove(id); _cues.Remove(id);
    }

    private void RemoveGroupView(string id)
    {
        // Rendering an accepted document may replace a title independently of a
        // rename. Release its text service while attached, without committing an
        // older editor draft back into the new document through LostFocus.
        if (_titleEditReleases.Remove(id, out var release)) release();
        if (_titleViews.Remove(id, out var title)) Children.Remove(title);
        if (_groupTitleFeedback.Remove(id, out var feedback)) Children.Remove(feedback);
        _titleEditors.Remove(id); _titleEditFinishers.Remove(id); _groupTitles.Remove(id);
    }

    public void ResetProjection()
    {
        EndAutomaticHeightPresentation();
        HideSearchSelection();
        ClearRecentItemViews();
        foreach (var id in _memberModels.Keys.ToArray()) RemoveMemberView(id);
        foreach (var id in _titleViews.Keys.ToArray()) RemoveGroupView(id);
        if (_gridBackground is not null) Children.Remove(_gridBackground);
        _gridBackground = null; _gridKey = null;
    }

    private void RefreshGridBackground()
    {
        if (_document is null) return;
        var visibleColumns = WallViewportPolicy.CompleteColumns(_viewportMinimumWidth, _metrics);
        // A narrow empty wall still accepts creation and retains its scrollable tail,
        // but that empty tail must not paint a misleading partial grid lane.
        var columns = _document.Settings.ExpandColumns && Geometry?.Groups.Count == 0
            ? visibleColumns : Math.Max(_document.Columns, visibleColumns);
        // Rows is the same complete-cell budget used by placement. Row zero belongs to titles.
        var rows = _document.Rows;
        var titleRows = Geometry?.Groups.Select(group => (group.LaneIndex,
            Row: (int)Math.Round((group.TitleBounds.Y - _metrics.TopMargin) / _metrics.Pitch))).ToHashSet() ?? [];
        var titleMask = string.Join(";", titleRows.OrderBy(item => item.LaneIndex).ThenBy(item => item.Row));
        var key = (columns, rows, _document.Settings.VisualStyle, ActualTheme, _document.Settings.ShowGrid, titleMask);
        if (_gridKey == key)
        {
            if (_gridBackground is not null)
            {
                _gridBackground.Width = Width; _gridBackground.Height = Height;
                if (_gridBackground.Clip is RectangleGeometry clip) clip.Rect = new Rect(0, 0, Width, Height);
            }
            return;
        }
        _gridKey = key;
        if (_automaticHeightPresentation)
        {
            foreach (var layer in _heightGridLayers.Keys.ToArray()) _heightGridLayers[layer] = layer.Opacity;
            _heightGridFromProgress = _heightGridProgress;
        }
        if (_gridBackground is { } previous)
        {
            if (_automaticHeightPresentation) _heightGridLayers[previous] = previous.Opacity;
            else Children.Remove(previous);
        }
        _gridBackground = null;
        if (!_document.Settings.ShowGrid) return;
        GridCreationCount++;
        var background = new Canvas { Width = Width, Height = Height, IsHitTestVisible = false,
            Opacity = _automaticHeightPresentation ? 0 : 1,
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, Width, Height) } };
        // Fill each complete lane independently of its objects, preserving the lane gaps.
        var channel = ActualTheme == ElementTheme.Dark ? (byte)255 : (byte)0;
        var brush = new SolidColorBrush(Color.FromArgb(GridCellOpacity, channel, channel, channel));
        var radius = WallCornerStyle.Radius(_document!.Settings.VisualStyle);
        var cells = new GeometryGroup();
        var interiors = radius > 0 ? new GeometryGroup() : null;
        for (var lane = 0; lane < columns; lane++)
        for (var row = 1; row < rows; row++)
        for (var column = 0; column < 8; column++)
        {
            if (titleRows.Contains((lane, row))) continue;
            var x = _metrics.Margin + lane * (_metrics.LaneWidth + _metrics.ColumnGap) + column * _metrics.Pitch;
            var y = _metrics.TopMargin + row * _metrics.Pitch;
            cells.Children.Add(new RectangleGeometry
            {
                Rect = new Rect(x + radius, y + radius, _metrics.Cell - 2 * radius, _metrics.Cell - 2 * radius),
            });
            if (interiors is not null)
                interiors.Children.Add(new RectangleGeometry
                {
                    Rect = new Rect(x + 2 * radius, y + 2 * radius, _metrics.Cell - 4 * radius, _metrics.Cell - 4 * radius),
                });
        }
        var grid = new Microsoft.UI.Xaml.Shapes.Path { Data = cells, Fill = brush, IsHitTestVisible = false };
        if (interiors is not null)
        {
            // The 8 DIP rounded stroke of the inset 40 DIP rectangle has a 32 DIP
            // rectangular hole. Fill that exact hole in a separate path, so the two
            // Alpha=13 brushes do not paint the same area twice.
            grid.Fill = null;
            grid.Stroke = brush;
            grid.StrokeThickness = 2 * radius;
            grid.StrokeLineJoin = PenLineJoin.Round;
        }
        background.Children.Add(grid);
        if (interiors is not null)
            background.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = interiors, Fill = brush, Stroke = null, IsHitTestVisible = false });
        _gridBackground = background;
        Canvas.SetZIndex(background, -2);
        Children.Insert(0, background);
    }

    private void ClearGroupFeedback()
    {
        foreach (var feedback in _groupTitleFeedback.Values) feedback.Visibility = Visibility.Collapsed;
    }

    private void OnWallDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, this);
            node = VisualTreeHelper.GetParent(node))
            if (node is TextBox) return;
        var hit = Hit(e.GetPosition(this));
        if (hit.MemberId is not null || !hit.GroupHandle || hit.GroupId is null || IsAutomaticGroup(hit.GroupId)) return;
        BeginGroupTitleEdit(hit.GroupId);
        e.Handled = true;
    }

    public (string? MemberId, string? GroupId, bool GroupHandle) Hit(Point position)
    {
        if (Geometry is null || _document is null) return (null, null, false);
        foreach (var placement in Geometry.Groups)
        {
            foreach (var member in placement.Members)
            {
                if (!Contains(member.Bounds, position)) continue;
                if (_searchNonMatches?.Contains(member.MemberId) == true) return (null, placement.GroupId, false);
                var model = _memberModels[member.MemberId];
                if (model is PuzzleMember puzzle && !puzzle.Partitions.Any(p =>
                    ContainsPartition(p, member.Bounds, position)))
                    return (null, placement.GroupId, false);
                return (member.MemberId, placement.GroupId, false);
            }
            if (Contains(WallGroupVisualFactory.TitleControlBounds(placement.TitleBounds, _metrics.TitleInteractionHeight), position))
            {
                var editing = _titleEditors.TryGetValue(placement.GroupId, out var editor) &&
                    editor.Visibility == Visibility.Visible;
                return (null, placement.GroupId, !editing);
            }
            if (Contains(placement.Bounds, position)) return (null, placement.GroupId, false);
        }
        return (null, null, false);
    }

    private bool ContainsPartition(GridRect partition, DipRect memberBounds, Point position)
    {
        var scale = _renderScale;
        var pixels = PuzzleSceneGeometry.ToPixelRect(new DipRect(partition.Column * _metrics.Pitch,
            partition.Row * _metrics.Pitch, partition.Width * _metrics.Pitch - _metrics.Gap,
            partition.Height * _metrics.Pitch - _metrics.Gap), scale);
        return Contains(new DipRect(memberBounds.X + pixels.X / scale, memberBounds.Y + pixels.Y / scale,
            pixels.Width / scale, pixels.Height / scale), position);
    }

    private WallMemberVisualFactory.ButtonInteraction? MemberInteractionAt(Point position)
    {
        var hit = Hit(position);
        if (hit.MemberId is not { } id) return RecentMemberInteractionAt(position);
        if (!_puzzles.TryGetValue(id, out var tile)) return null;
        if (tile.Interaction is { } interaction) return interaction;
        var bounds = Geometry!.Groups.First(group => group.GroupId == hit.GroupId)
            .Members.First(member => member.MemberId == id).Bounds;
        return tile.View?.InteractionAt(new Point(position.X - bounds.X, position.Y - bounds.Y));
    }

    internal void UpdateDropHover(Point? position, bool restore = true)
    {
        var current = position is { } point ? MemberInteractionAt(point) : null;
        if (!restore && ReferenceEquals(_dropHover, current)) return;
        var previous = _dropHover;
        _dropHover = restore ? current : null;
        if (!ReferenceEquals(previous, _dropHover)) previous?.SetHover(false);
        _dropHover?.SetHover(true);
    }

    public void ShowDragCue(string? memberId, bool allowed, string? groupId = null)
    {
        if (_dragMemberId == memberId && _dragGroupId == groupId && _dragAllowed == allowed &&
            !(memberId is null && groupId is null && _groupDragVisual is not null)) return;
        ApplyDragCue(memberId, allowed, groupId);
    }

    private void ApplyDragCue(string? memberId, bool allowed, string? groupId)
    {
        var wasDragging = _dragMemberId is not null || _dragGroupId is not null;
        var dragging = memberId is not null || groupId is not null;
        if (wasDragging != dragging)
        {
            UpdateDropHover(null);
            foreach (var tile in _puzzles.Values)
            {
                tile.Interaction?.Reset();
                tile.View?.StopTransientFeedback();
            }
        }
        ClearGroupFeedback();
        _dragMemberId = memberId;
        _dragGroupId = groupId;
        _dragAllowed = allowed;
        if (wasDragging != dragging) RefreshSearchSelection();
        UpdateRecentItemInteraction();
        var groupMembers = groupId is null ? null : _document?.Lanes.SelectMany(l => l.Groups)
            .FirstOrDefault(g => g.Id == groupId)?.Members.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        double MemberOpacity(string id) => SearchOpacity(id) *
            (!dragging ? 1 : id == memberId || groupMembers?.Contains(id) == true ? 0 : 0.42);
        foreach (var (id, tile) in _puzzles)
        {
            tile.Root.Opacity = MemberOpacity(id);
            if (_cues.TryGetValue(id, out var cue))
                cue.BorderBrush = new SolidColorBrush(Colors.Transparent);
        }
        foreach (var (id, title) in _titleViews) title.Opacity = !dragging ? 1 : id == groupId ? 0 : 0.42;
        if (!IsSecondaryView && groupId is not null && _groupTitleFeedback.TryGetValue(groupId, out var target))
        {
            target.Background = new SolidColorBrush(allowed ? SystemAccentColor() : Colors.OrangeRed);
            Canvas.SetZIndex(target, 10);
            target.Visibility = Visibility.Visible;
        }
        if (_groupDragVisual is not null)
        {
            _groupDragVisual.BorderBrush = new SolidColorBrush(allowed ? SystemAccentColor() : Colors.OrangeRed);
            if (!dragging) _groupDragVisual = null;
        }
        if (!dragging)
            foreach (var feedback in _groupTitleFeedback.Values)
            {
                Canvas.SetZIndex(feedback, -1);
                feedback.Background = WallGroupVisualFactory.TitleFeedback(_document!.Settings.VisualStyle, ActualTheme == ElementTheme.Dark).Background;
            }
    }

    internal void ShowGroupDropTarget(DipRect? titleBounds)
    {
        if (titleBounds is not { } bounds)
        {
            if (_groupDropTarget is { } previous) Children.Remove(previous);
            _groupDropTarget = null;
            return;
        }

        if (_groupDropTarget is null)
        {
            _groupDropTarget = WallGroupVisualFactory.TitleFeedback(_document!.Settings.VisualStyle, ActualTheme == ElementTheme.Dark);
            _groupDropTarget.Background = new SolidColorBrush(SystemAccentColor());
            _groupDropTarget.Visibility = Visibility.Visible;
            SetZIndex(_groupDropTarget, 10);
        }
        AddAt(_groupDropTarget, WallGroupVisualFactory.TitleControlBounds(bounds, _metrics.TitleInteractionHeight),
            animatePlacement: PlacementAnimationsEnabled());
    }

    public void BeginGroupTitleEdit(string groupId)
    {
        if (!_titleEditors.TryGetValue(groupId, out var editor)) return;
        editor.Visibility = Visibility.Visible;
        editor.Focus(FocusState.Programmatic);
        editor.SelectAll();
    }

    public string? FinishActiveTitleEdit(bool save)
    {
        string? activeGroupId = null;
        foreach (var (groupId, editor) in _titleEditors)
        {
            if (editor.Visibility != Visibility.Visible) continue;
            activeGroupId = groupId;
            break;
        }
        return activeGroupId is not null && _titleEditFinishers.TryGetValue(activeGroupId, out var finish)
            ? finish(save)
            : null;
    }

    public void ClearTransientInteraction()
    {
        HoverTip.Dismiss(this);
        UpdateDropHover(null);
        ClearGroupFeedback();
        foreach (var tile in _puzzles.Values)
        {
            tile.Interaction?.Reset();
            tile.Calendar?.EndDateEdit();
            tile.View?.StopTransientFeedback();
        }
        foreach (var item in _recentViews.Values) item.Tile.View?.StopTransientFeedback();
    }

    public FrameworkElement? CreateDragVisual(string? memberId, string? groupId)
    {
        if (Geometry is null || _document is null) return null;
        if (memberId is not null && _puzzles.TryGetValue(memberId, out var tile))
        {
            if (tile.View is not null) return ClonePuzzle(memberId);
            if (tile.Calendar is { } calendar) return calendar.CloneForDrag();
            if (tile.Search is { } search)
                return new SearchMemberView(_document.Settings.VisualStyle, interactive: false)
                {
                    Width = search.Width, Height = search.Height,
                };
            if (tile.Clock is { } clock) return clock.CloneForDrag();
            if (tile.Weather is { } weather) return weather.CloneForDrag();
        }
        if (groupId is null) return null;
        var placed = Geometry.Groups.FirstOrDefault(g => g.GroupId == groupId);
        var group = _document.Lanes.SelectMany(l => l.Groups).FirstOrDefault(g => g.Id == groupId);
        if (placed is null || group is null) return null;
        var accent = new SolidColorBrush(SystemAccentColor());
        var heading = WallGroupVisualFactory.Label(GroupTitle(group) ?? ProductStrings.Get("Wall.UntitledGroup"), placed.Bounds.Width - 4);
        heading.Foreground = new SolidColorBrush(Colors.White);
        heading.Margin = new Thickness(5, 0, 0, 0);
        return _groupDragVisual = new Border
        {
            Width = placed.Bounds.Width, Height = _metrics.TitleInteractionHeight,
            CornerRadius = WallCorners, Background = accent,
            BorderThickness = new Thickness(2), BorderBrush = accent,
            Child = heading, IsHitTestVisible = false,
        };
    }

    private PuzzleCanvasView? ClonePuzzle(string id)
    {
        var source = _document?.Lanes.SelectMany(l => l.Groups).SelectMany(g => g.Members)
            .FirstOrDefault(p => p.Id == id);
        if (source is not (TileMember or PuzzleMember)) return null;
        var puzzle = WallMemberVisualFactory.Project(source);
        var copy = new PuzzleCanvasView { IsHitTestVisible = false, RevealTitles = true };
        copy.SetScene(puzzle, WallPuzzleFrameFor(id), _metrics, XamlRoot?.RasterizationScale ?? 1,
            _document!.Settings.VisualStyle);
        return copy;
    }

    private MemberTile CreateMemberTile(WallMember member)
    {
        if (member is TileMember or PuzzleMember)
            _puzzleFrames[member.Id] = WallPuzzleFrameFor(member.Id);
        var tile = new MemberTile(null, null, _metrics, _document!.Settings.VisualStyle, _renderScale,
            hideWeatherLocation: false, shell: MemberTileShell.Grid, contentMode: MemberTileContentMode.Wall);
        tile.CalendarPosition = _calendarBrowsing.PositionFor(member.Id);
        tile.ContentChanged += () => WireMemberTileContent(tile, member.Id);
        tile.PartitionCreated += (button, _) =>
        {
            button.Click += (_, _) =>
            {
                if (_searchNonMatches?.Contains(member.Id) != true) MemberInvoked?.Invoke(member.Id);
            };
            AttachMemberContextMenu(button, tile.Member ?? member);
        };
        return tile;
    }

    private void WireMemberTileContent(MemberTile tile, string id)
    {
        if (tile.Member is not { } member) return;
        if (tile.Activation is { } button)
        {
            if (member is WeatherMember weatherMember && tile.Weather is { } weather)
            {
                AutomationProperties.SetAccessibilityView(weather, AccessibilityView.Raw);
                weather.Update(ResolveWeather?.Invoke(weatherMember));
                button.Click += (_, _) =>
                {
                    if (_searchNonMatches?.Contains(id) != true) MemberInvoked?.Invoke(id);
                };
            }
            else if (member is ClockMember)
                AutomationProperties.SetName(button, ProductStrings.Get("Wall.Clock"));
            AttachMemberContextMenu(button, member);
            if (tile.WallContentHost is { } host)
            {
                var corners = WallCornerStyle.TileCorners(_document!.Settings.VisualStyle);
                var cue = new Border
                {
                    CornerRadius = corners, BorderThickness = new Thickness(2),
                    BorderBrush = new SolidColorBrush(Colors.Transparent), IsHitTestVisible = false,
                };
                host.Children.Add(cue);
                _cues[id] = cue;
            }
        }
        else if (tile.Calendar is { } calendar)
        {
            calendar.Tag = $"member:{id}";
            calendar.PositionChanged += position =>
            {
                _calendarBrowsing.SetPosition(id, position);
                tile.CalendarPosition = position;
            };
            calendar.DateEditFeedbackChanged += message => SetCalendarFeedback(calendar, message);
            AttachMemberContextMenu(calendar, member);
        }
        else if (tile.Search is { } search)
        {
            search.Tag = $"member:{id}";
            search.QueryChanged += query => SearchQueryChanged?.Invoke(query);
            search.Submitted += query => SearchSubmitted?.Invoke(query);
            search.EscapeRequested += () => SearchEscapeRequested?.Invoke();
            AttachMemberContextMenu(search, member);
        }
    }

    public void UpdatePuzzleFrame(string id, PuzzleFrame? frame, double progress)
    {
        var transition = ResolvePuzzleTransition?.Invoke(id);
        if (ResolveAnimatedPuzzleFrame?.Invoke(id) is { } animated)
        {
            PresentAnimatedPuzzleFrame(id, animated);
            return;
        }
        if (!_puzzles.TryGetValue(id, out var tile) || tile.View is not { } view) return;
        if (frame is null && transition is null)
        {
            // Eviction clears both transition layers even if the cached visible frame was already null.
            view.UpdateFrame(null);
            _puzzleFrames[id] = null;
            return;
        }
        if (transition is not null)
        {
            view.UpdateTransition(transition);
            _puzzleFrames[id] = frame;
            return;
        }
        if (!_puzzleFrames.TryGetValue(id, out var previous) || !ReferenceEquals(previous, frame))
        {
            view.UpdateFrame(frame);
            _puzzleFrames[id] = frame;
        }
    }

    public void RefreshPuzzlePresentation(WallDocument document)
    {
        // Used only for a carousel-only commit; geometry, controls and editing focus stay intact.
        _document = document;
        foreach (var id in _puzzles.Keys)
            UpdatePuzzleFrame(id, ResolvePuzzleFrame?.Invoke(id), ResolvePuzzleProgress?.Invoke(id) ?? 1);
    }

    public void RefreshClocks(DateTimeOffset utcNow)
    {
        foreach (var tile in _puzzles.Values) tile.Clock?.Refresh(utcNow);
        if (!_puzzles.Values.Any(tile => tile.Calendar is not null)) return;
        var today = CalendarMemberView.LocalDate(utcNow);
        if (_calendarDate == today) return;
        _calendarDate = today;
        foreach (var tile in _puzzles.Values) tile.Calendar?.RefreshDate(today);
    }

    internal CalendarBrowseSession CalendarBrowsing => _calendarBrowsing;

    private void SetCalendarFeedback(CalendarMemberView calendar, string? message)
    {
        if (message is null && !ReferenceEquals(_calendarWithFeedback, calendar)) return;
        _calendarWithFeedback = message is null ? null : calendar;
        CalendarFeedbackChanged?.Invoke(message);
    }

    internal void UseCalendarBrowsing(CalendarBrowseSession browsing)
    {
        DetachCalendarBrowsing();
        _calendarBrowsing = browsing;
        _calendarBrowsing.Changed += ApplyCalendarPosition;
    }

    internal void DetachCalendarBrowsing() => _calendarBrowsing.Changed -= ApplyCalendarPosition;

    internal void ResetCalendarBrowsing(DependencyObject? source = null)
    {
        var keepMemberId = CalendarMemberView.SourceMemberId(source);
        foreach (var (memberId, tile) in _puzzles)
            if (memberId != keepMemberId) tile.Calendar?.EndDateEdit();
        _calendarBrowsing.ResetExcept(keepMemberId);
    }

    private void ApplyCalendarPosition(string id, CalendarBrowsePosition position)
    {
        if (_puzzles.TryGetValue(id, out var tile)) tile.Calendar?.SetPosition(position);
    }

    internal void RefreshCalendarAppearance()
    {
        foreach (var tile in _puzzles.Values) tile.Calendar?.RefreshAppearance();
    }

    private void OnBackgroundRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null;
            node = VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement { Tag: string tag } &&
                tag.StartsWith("member:", StringComparison.Ordinal)) return;
            if (ReferenceEquals(node, this)) break;
        }
        var position = e.GetPosition(this);
        var hit = Hit(position);
        var ordinaryGroupId = IsAutomaticGroup(hit.GroupId) ? null : hit.GroupId;
        var lane = _document is null ? 0 : Math.Max(0,
            (int)Math.Floor((position.X - _metrics.Margin) /
                (_metrics.LaneWidth + _metrics.ColumnGap)));
        var settings = ReadCommittedMenuSettings?.Invoke() ?? _document?.Settings;
        var menu = CreateContextMenu();
        WallContextMenu.AddItems(menu.Items, WallContextMenu.WallActions,
            settings?.HiddenWallMenuActions ?? MenuAction.None, settings?.ShowUnavailableControls == true,
            item => item.Id switch
            {
                MenuAction.NewTile => new(() => NewTileRequested?.Invoke(ordinaryGroupId, lane), LogClick: true),
                MenuAction.NewClock => new(() => NewClockRequested?.Invoke(ordinaryGroupId, lane)),
                MenuAction.NewCalendar => new(() => NewCalendarRequested?.Invoke(ordinaryGroupId, lane)),
                MenuAction.NewWeather when item.WeatherProvider is { } provider =>
                    new(() => NewWeatherRequested?.Invoke(ordinaryGroupId, lane, provider)),
                MenuAction.NewSearch => new(() => NewSearchRequested?.Invoke(ordinaryGroupId, lane),
                    _searchId is null, "Search.Duplicate"),
                MenuAction.NewRecentlyUsedGroup when _recentGroupId is null =>
                    new(() => NewRecentlyUsedGroupRequested?.Invoke(lane)),
                MenuAction.NewRecentlyAddedGroup when _recentlyAddedGroupId is null =>
                    new(() => NewRecentlyAddedGroupRequested?.Invoke(lane)),
                MenuAction.NewFolderGroup =>
                    new(() => NewFolderGroupRequested?.Invoke(lane)),
                MenuAction.Import => new(() => ImportRequested?.Invoke(ordinaryGroupId, lane), LogClick: true),
                MenuAction.Settings => new(() => SettingsRequested?.Invoke(), LogClick: true),
                _ => null,
            });
        e.Handled = true;
        if (menu.Items.Count != 0) menu.ShowAt(this, position);
    }

    private FrameworkElement CreateTitle(StartGroup group, DipRect bounds)
    {
        var controlBounds = WallGroupVisualFactory.TitleControlBounds(bounds, _metrics.TitleInteractionHeight);
        var grid = new Grid { CornerRadius = WallCorners };
        var titleContent = WallGroupVisualFactory.TitleContent(GroupTitle(group), bounds.Width);
        AutomationProperties.SetAutomationId(grid, $"group-title-{group.Id}");
        var title = new Button
        {
            Content = titleContent,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Width = bounds.Width,
            Height = controlBounds.Height,
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Bottom,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(5, 0, 0, 0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = WallCorners,
            Tag = $"title:{group.Id}",
        };
        AutomationProperties.SetName(title, group.IsAutomatic ? GroupTitle(group) :
            string.IsNullOrEmpty(group.Title) ? ProductStrings.Get("Wall.EditUntitledGroup") : string.Format(ProductStrings.Get("Wall.EditGroup"), group.Title));
        if (!group.IsAutomatic) ConnectTitleRenameInput(title, group.Id);
        MenuFlyout? groupMenu = null;
        title.ContextRequested += (sender, args) =>
        {
            args.Handled = true;
            var settings = ReadCommittedMenuSettings?.Invoke() ?? _document?.Settings;
            var menu = CreateContextMenu();
            WallContextMenu.AddItems(menu.Items, WallContextMenu.GroupActions,
                settings?.HiddenGroupMenuActions ?? MenuAction.None, settings?.ShowUnavailableControls == true,
                item => item.Id switch
                {
                    MenuAction.RenameGroup when !group.IsAutomatic => new(() => RunAfterMenu(() => BeginGroupTitleEdit(group.Id))),
                    MenuAction.EditGroup when !group.IsAutomatic => new(() => RunAfterMenu(() => GroupEditRequested?.Invoke(group.Id)), group.Members.Count > 0),
                    MenuAction.UnpinGroup when !group.IsAutomatic => new(() => RunAfterMenu(() => GroupUnpinRequested?.Invoke(group.Id)), group.Members.Count > 0),
                    MenuAction.EditAutomaticGroup when group.IsAutomatic =>
                        new(() => RunAfterMenu(() => AutomaticGroupEditRequested?.Invoke(group.Id)), LogClick: true),
                    MenuAction.RemoveRecentlyUsedGroup when group.IsAutomatic =>
                        new(() => RunAfterMenu(() => RemoveRecentlyUsedGroupRequested?.Invoke(group.Id)),
                            settings?.LayoutLocked != true, settings?.LayoutLocked == true ? "Wall.LayoutLocked" : null),
                    _ => null,
                });
            if (menu.Items.Count == 0) return;
            groupMenu = menu;
            menu.Closed += (_, _) => groupMenu = null;
            if (args.TryGetPosition(sender, out var position)) menu.ShowAt(sender, position);
            else menu.ShowAt(title);

            void RunAfterMenu(Action action)
            {
                menu.Hide();
                title.DispatcherQueue.TryEnqueue(() => action());
            }
        };
        title.ContextCanceled += (_, _) => groupMenu?.Hide();
        var hovering = false;
        var focused = false;
        void UpdateGroupFeedback()
        {
            if (_groupTitleFeedback.TryGetValue(group.Id, out var feedback))
                feedback.Visibility = _dragMemberId is null && _dragGroupId is null && (hovering || focused)
                    ? Visibility.Visible : Visibility.Collapsed;
        }
        WallMemberVisualFactory.ConfigureInteraction(title, titleContent, WallCorners,
            hover => { hovering = hover; UpdateGroupFeedback(); }, drawHoverEdge: false);
        title.GotFocus += (_, _) => { focused = title.FocusState == FocusState.Keyboard; UpdateGroupFeedback(); };
        title.LostFocus += (_, _) => { focused = false; UpdateGroupFeedback(); };
        title.PointerCanceled += (_, _) => { hovering = false; focused = false; UpdateGroupFeedback(); };
        title.PointerCaptureLost += (_, _) => { hovering = false; focused = false; UpdateGroupFeedback(); };
        grid.Children.Add(title);
        if (group.IsAutomatic) return grid;
        var editor = new TextBox
        {
            Text = group.Title ?? string.Empty,
            PlaceholderText = ProductStrings.Get("Wall.GroupName"),
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
            Width = bounds.Width,
            Height = controlBounds.Height,
            MinHeight = 0,
            Padding = new Thickness(4, 0, 4, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed,
            CornerRadius = new CornerRadius(0),
            Tag = $"title:{group.Id}",
        };
        var original = editor.Text;
        var finishing = false;
        string? Finish(bool save)
        {
            if (finishing || editor.Visibility != Visibility.Visible) return null;
            finishing = true;
            try
            {
                // Move text focus while the editor still belongs to its live XamlRoot.
                // A successful synchronous rename can remove this entire title view.
                var hadTextFocus = editor.FocusState != FocusState.Unfocused;
                if (hadTextFocus) title.Focus(FocusState.Programmatic);
                if (!save || editor.Text == original)
                {
                    editor.Text = original;
                    editor.Visibility = Visibility.Collapsed;
                    TitleEditFinished?.Invoke();
                    return null;
                }

                // Keep the editor in place until the synchronous commit returns. A
                // successful commit may rebuild this title view; while that happens,
                // the guard prevents its detach-induced LostFocus from committing twice.
                var error = GroupRenameRequested?.Invoke(group.Id, editor.Text);
                if (error is null)
                {
                    // A no-op rename may keep the existing title view. Only touch the
                    // editor if it is still the live one; a successful changed rename
                    // has already replaced it during the synchronous view refresh.
                    if (_titleEditors.TryGetValue(group.Id, out var current) && ReferenceEquals(current, editor))
                    {
                        editor.Text = original;
                        editor.Visibility = Visibility.Collapsed;
                    }
                    TitleEditFinished?.Invoke();
                }
                else if (hadTextFocus && editor.XamlRoot is not null)
                    editor.Focus(FocusState.Programmatic);
                return error;
            }
            finally { finishing = false; }
        }
        editor.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { Finish(true); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Escape) { Finish(false); e.Handled = true; }
        };
        editor.LostFocus += (_, _) => Finish(true);
        _titleEditors[group.Id] = editor;
        _titleEditFinishers[group.Id] = Finish;
        _titleEditReleases[group.Id] = () =>
        {
            finishing = true;
            if (editor.FocusState != FocusState.Unfocused) title.Focus(FocusState.Programmatic);
        };
        grid.Children.Add(editor);
        return grid;
    }

    private void ConnectTitleRenameInput(Button title, string groupId)
    {
        ActionIcon.SetTip(title, ProductStrings.Get("Wall.GroupTitleHint"));
        AutomationProperties.SetHelpText(title, ProductStrings.Get("Wall.GroupTitleHint"));
        var pointerActivation = false;
        void ClearPointerActivationLater()
        {
            var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (dispatcher is null || !dispatcher.TryEnqueue(() => pointerActivation = false)) pointerActivation = false;
        }
        title.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.GetCurrentPoint(title).Properties.IsLeftButtonPressed) pointerActivation = true;
        }), true);
        title.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => ClearPointerActivationLater()), true);
        title.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => ClearPointerActivationLater()), true);
        title.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => ClearPointerActivationLater()), true);
        // Keyboard and automation activate rename. Pointer clicks belong to the group drag gesture.
        title.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)
            {
                BeginGroupTitleEdit(groupId);
                e.Handled = true;
            }
        }), true);
        title.Click += (_, _) => { if (!pointerActivation) BeginGroupTitleEdit(groupId); };
    }

    private MenuFlyout CreateContextMenu()
    {
        var menu = WallContextMenu.Create();
        menu.Opened += (_, _) =>
        {
            _openContextMenus.Add(menu);
            ContextMenuVisibilityChanged?.Invoke(true);
        };
        menu.Closed += (_, _) =>
        {
            _openContextMenus.Remove(menu);
            ContextMenuVisibilityChanged?.Invoke(_openContextMenus.Count != 0);
        };
        return menu;
    }

    internal void AttachMemberContextMenu(FrameworkElement element, WallMember member, bool recentlyUsed = false,
        Func<bool>? canOpen = null)
    {
        MenuFlyout? activeMenu = null;
        element.ContextRequested += (target, args) =>
        {
            args.Handled = true;
            if (canOpen?.Invoke() == false) return;
            var isFolderGroup = false;
            var recent = recentlyUsed ? FindAutomaticItem(member.Id, out isFolderGroup) : null;
            if (recentlyUsed && recent is null) return;
            // Project before showing so an empty menu stays closed.
            var menu = CreateMemberContextMenu(recent?.Source ?? member, recent, isFolderGroup: isFolderGroup);
            if (menu.Items.Count == 0) return;
            activeMenu = menu;
            menu.Closed += (_, _) =>
            {
                if (ReferenceEquals(activeMenu, menu)) activeMenu = null;
            };
            if (args.TryGetPosition(target, out var position)) menu.ShowAt(target, position);
            else menu.ShowAt(element);
        };
        element.ContextCanceled += (_, _) => activeMenu?.Hide();
        if (recentlyUsed) element.Unloaded += (_, _) => activeMenu?.Hide();
    }

    private MenuFlyout CreateMemberContextMenu(WallMember member, RecentWallItem? recent,
        WallMember? commandMember = null, bool isFolderGroup = false)
    {
        // A "刚刚" entry is a synthetic install record. When the application is already
        // pinned, project the real wall member so admin/location use its managed entry.
        if (commandMember is null && recent?.IsRecentlyAdded == true &&
            FindPinnedMember?.Invoke(member) is { } pinned && pinned.Id != member.Id)
            return CreateMemberContextMenu(pinned, recent, pinned, isFolderGroup: false);
        commandMember ??= member;
        var id = commandMember.Id;
        var settings = ReadCommittedMenuSettings?.Invoke() ?? _document?.Settings;
        var menu = CreateContextMenu();
        var scope = recent is null ? MemberContextMenuScope.PinnedWall
            : isFolderGroup ? MemberContextMenuScope.FolderGroup
            : recent.IsRecentlyAdded ? MemberContextMenuScope.RecentlyAdded
            : MemberContextMenuScope.RecentlyUsed;
        bool? entryExists = null;
        MemberContextMenuCapabilities? capabilities = null;
        var actions = member switch
        {
            SearchMember => WallContextMenu.SearchActions,
            ClockMember => WallContextMenu.ClockActions,
            CalendarMember calendar => WallContextMenu.CalendarActions(calendar),
            WeatherMember => WallContextMenu.WeatherActions,
            _ => WallContextMenu.MemberActions,
        };
        WallContextMenu.AddItems(menu.Items, actions,
            settings?.HiddenMemberMenuActions ?? MenuAction.None, settings?.ShowUnavailableControls == true,
            ResolveCommand);
        return menu;

        MemberContextMenuCapabilities ReadCapabilities() => capabilities ??=
            ResolveMemberMenuCapabilities?.Invoke(commandMember, scope) ??
            EvaluateFallbackCapabilities();

        MemberContextMenuCapabilities EvaluateFallbackCapabilities()
        {
            var isPinned = CanPinMember?.Invoke(commandMember) == false;
            if (recent?.IsRecentlyAdded == true && commandMember.Entry is null)
            {
                var canAdmin = CanAdminRecent?.Invoke(commandMember) == true;
                var canLocate = CanLocateRecent?.Invoke(commandMember) == true;
                return new MemberContextMenuCapabilities(
                    CanNextImage: false,
                    CanRunAsAdmin: canAdmin,
                    CanOpenLocation: canLocate,
                    CanEmptyRecycleBin: false,
                    CanOpenComputerManagement: false,
                    CanOpenSystemProperties: false,
                    CanOpenAppSettings: false,
                    CanUninstallApp: false,
                    IsPackagedAppUninstall: false,
                    CanResize: false,
                    CanEdit: false,
                    CanRemove: false,
                    CanPinToWall: !isPinned,
                    AdminUnavailableReasonKey: canAdmin ? null : "Wall.NoManagedEntry");
            }
            entryExists ??= commandMember.Entry is not null && ResolveEntryPath?.Invoke(commandMember) is { } path && File.Exists(path);
            var localTarget = entryExists == true ? ResolveLocationTarget?.Invoke(commandMember) : null;
            return MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
                Scope: scope,
                HasEntry: commandMember.Entry is not null,
                EntryExists: entryExists == true,
                IsPinned: isPinned || scope == MemberContextMenuScope.PinnedWall,
                HasImageGallery: commandMember.Images.Kind == MemberImageSourceKind.Folder,
                LocalTargetPath: localTarget,
                LocalTargetIsDirectory: localTarget is not null && Directory.Exists(localTarget),
                IsUrl: commandMember.Entry?.Kind == ManagedEntryKind.Url));
        }

        string? MissingEntryHelpKey()
        {
            if (recent?.IsRecentlyAdded == true && commandMember.Entry is null) return null;
            if (commandMember.Entry is null) return "Wall.NoManagedEntry";
            entryExists ??= ResolveEntryPath?.Invoke(commandMember) is { } path && File.Exists(path);
            return entryExists == true ? null : "Wall.EntryMissing";
        }

        WallMenuCommand CapabilityCommand(Action execute, bool enabled, string? unavailableHelpKey = null) =>
            new(execute, enabled, enabled ? null : unavailableHelpKey);

        WallMenuCommand? ResolveCommand(WallMenuItemDefinition item)
        {
            // Automatic-group entries share the normal member menu catalog.
            // Only pinning and applicable target actions appear there; Size / Edit / Remove / NextImage
            // do not apply to automatic-group projections.
            if (recent is not null && item.Id is not (
                    MenuAction.PinToWall or MenuAction.Admin or MenuAction.Location or
                    MenuAction.EmptyRecycleBin or MenuAction.ComputerManagement or
                    MenuAction.SystemProperties or MenuAction.AppSettings or MenuAction.UninstallApp))
                return null;
            if (item.Id == MenuAction.PinToWall)
            {
                if (recent is null) return null;
                return CanPinMember?.Invoke(commandMember) is { } canPin
                    ? new(() => MemberPinRequested?.Invoke(id), canPin, canPin ? null : "Wall.AlreadyPinned")
                    : null;
            }
            if (item.Size is { } size)
                return commandMember is TileMember or SearchMember or ClockMember or CalendarMember or WeatherMember
                    ? new(() => MemberSizeRequested?.Invoke(id, size)) : null;
            if (item.CalendarIdentifier is { } identifier && commandMember is CalendarMember calendar)
                return new(() => SecondaryCalendarRequested?.Invoke(id, identifier),
                    IsChecked: identifier == CalendarSecondaryDates.GetEffectiveIdentifier(calendar.SecondaryCalendar));
            if (item.WeatherUnit is { } unit && commandMember is WeatherMember weather)
                return new(() => WeatherUnitRequested?.Invoke(id, unit), IsChecked: unit == weather.TemperatureUnit);
            return item.Id switch
            {
                MenuAction.NextImage when commandMember.Images.Kind == MemberImageSourceKind.Folder => NextImageCommand(),
                MenuAction.Admin => ResolveAdminCommand(),
                MenuAction.Location => ResolveLocationCommand(),
                MenuAction.EmptyRecycleBin when ReadCapabilities().IsRecycleBin =>
                    CapabilityCommand(() => MemberEmptyRecycleBinRequested?.Invoke(id),
                        ReadCapabilities().CanEmptyRecycleBin, "Wall.RecycleBinEmpty"),
                MenuAction.ComputerManagement when ReadCapabilities().CanOpenComputerManagement =>
                    new(() => MemberComputerManagementRequested?.Invoke(id)),
                MenuAction.SystemProperties when ReadCapabilities().CanOpenSystemProperties =>
                    new(() => MemberSystemPropertiesRequested?.Invoke(id)),
                MenuAction.AppSettings when ReadCapabilities().CanOpenAppSettings =>
                    new(() => MemberAppSettingsRequested?.Invoke(id)),
                MenuAction.UninstallApp when ReadCapabilities().CanUninstallApp =>
                    new(() => MemberUninstallRequested?.Invoke(id)),
                MenuAction.Edit => new(() => MemberEditRequested?.Invoke(id), LogClick: true),
                MenuAction.WeatherLocation => new(() => WeatherLocationRequested?.Invoke(id)),
                MenuAction.Remove => new(() => MemberRemoveRequested?.Invoke(id), LogClick: true),
                _ => null,
            };
        }

        WallMenuCommand? ResolveAdminCommand()
        {
            var caps = ReadCapabilities();
            if (caps.CanRunAsAdmin) return new(() => MemberAdminRequested?.Invoke(id));
            // Keep special system/packaged/web tiles concise instead of graying out irrelevant Admin.
            if (caps.IsRecycleBin || caps.CanOpenComputerManagement || caps.CanOpenAppSettings) return null;
            return caps.AdminUnavailableReasonKey is "Wall.EntryMissing" or "Wall.NoManagedEntry"
                ? CapabilityCommand(() => MemberAdminRequested?.Invoke(id), false, caps.AdminUnavailableReasonKey)
                : null;
        }

        WallMenuCommand? ResolveLocationCommand()
        {
            var caps = ReadCapabilities();
            if (caps.CanOpenLocation) return new(() => MemberLocationRequested?.Invoke(id));
            if (caps.IsRecycleBin || caps.CanOpenComputerManagement || caps.CanOpenAppSettings) return null;
            return MissingEntryHelpKey() is { } helpKey
                ? CapabilityCommand(() => MemberLocationRequested?.Invoke(id), false, helpKey)
                : null;
        }

        WallMenuCommand NextImageCommand()
        {
            var enabled = CanAdvanceMemberImage?.Invoke(id) == true;
            var requested = false;
            menu.Closed += (_, _) =>
            {
                if (!requested) return;
                requested = false;
                MemberNextImageRequested?.Invoke(id);
            };
            return new(() => requested = true, enabled, enabled ? "Wall.NextImage" : "Wall.NextImageUnavailable", LogClick: true);
        }
    }

    private bool PlacementAnimationsEnabled()
    {
        try { return _motionSettings.AnimationsEnabled; }
        catch { return true; }
    }

    private void AddAt(FrameworkElement element, DipRect rect, bool animatePlacement = false)
    {
        var retained = Children.Contains(element);
        var previousX = GetLeft(element); var previousY = GetTop(element);
        // Retaining the tree must also retain unchanged layout properties. Most wall
        // elements are unaffected by a new drop target; avoid invalidating their layout.
        if (element.Width != rect.Width) element.Width = rect.Width;
        if (element.Height != rect.Height) element.Height = rect.Height;
        if (previousX != rect.X) SetLeft(element, rect.X);
        if (previousY != rect.Y) SetTop(element, rect.Y);
        if (!retained) Children.Add(element);
        else if ((_animatePlacement || animatePlacement) && double.IsFinite(previousX) && double.IsFinite(previousY) &&
            (previousX != rect.X || previousY != rect.Y))
        {
            // Final coordinates remain in layout; visual compensation redirects yielding
            // neighbors from the displayed position without easing the pointer ghost.
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
            animation.SetVector3Parameter("displacement", new Vector3((float)(previousX - rect.X), (float)(previousY - rect.Y), 0));
            animation.InsertExpressionKeyFrame(0, "this.StartingValue + displacement");
            animation.InsertKeyFrame(1, Vector3.Zero);
            animation.Duration = TimeSpan.FromMilliseconds(180);
            visual.StartAnimation("Translation", animation);
        }
    }

    private static bool Contains(DipRect r, Point p) =>
        p.X >= r.X && p.Y >= r.Y && p.X < r.X + r.Width && p.Y < r.Y + r.Height;

    public static Color ParseColor(string? value, Color fallback)
    {
        if (value is null || !value.StartsWith('#')) return fallback;
        var hex = value.AsSpan(1);
        if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb))
            return Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        return fallback;
    }

    public static Color SystemAccentColor()
    {
        try
        {
            return new Windows.UI.ViewManagement.UISettings()
                .GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
        }
        catch (Exception)
        {
            return Color.FromArgb(255, 32, 114, 154);
        }
    }
}
