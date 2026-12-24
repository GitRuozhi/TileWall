using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TileWall.Core.Application;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Resources;
using TileWall.Views.Feedback;

namespace TileWall.Views;

internal sealed class MenuStartView
{
    private readonly WallSurface _surface;
    private readonly WallImageService _images;
    private readonly Action<string> _launch;
    private readonly Action _openSearch;
    private readonly Func<double> _scale;
    private readonly Func<bool> _canInteract;
    private readonly MenuGroupExpansion _menuExpansion;
    private readonly Action<IReadOnlyList<string>>? _expansionChanged;
    private sealed class MenuImageRows(WallMember member)
    {
        public WallMember Member { get; } = member;
        public List<PuzzleCanvasView> Icons { get; } = [];
    }
    private readonly Dictionary<string, MenuImageRows> _menuIcons = new(StringComparer.Ordinal);
    private readonly List<Action> _menuStringRefreshers = [];
    private sealed class MenuImageRequest(PuzzleFrame frame, int edge)
    {
        public PuzzleFrame Frame { get; } = frame;
        public int Edge { get; } = edge;
        public PuzzleFrame? Display;
    }
    private readonly Dictionary<string, MenuImageRequest> _menuImageRequests = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _menuImageLoads = [];
    private CancellationTokenSource _menuImageCancellation = new();
    private Action? _refreshRecentGroup;
    private double _verticalOffset;
    private int _imageEdge;
    private bool _stopped;

    internal MenuStartView(WallSurface surface, WallImageService images, Action<string> launch, Action openSearch,
        Func<double> scale, Func<bool> canInteract, MenuGroupExpansion expansion,
        Action<IReadOnlyList<string>>? expansionChanged = null)
    {
        _surface = surface;
        _images = images;
        _launch = launch;
        _openSearch = openSearch;
        _scale = scale;
        _canInteract = canInteract;
        _menuExpansion = expansion;
        _expansionChanged = expansionChanged;
        AutomationProperties.SetAutomationId(Element, "menu-start-list");
    }

    internal ScrollViewer Element { get; } = new()
    {
        Width = WallViewportPolicy.MenuWidthDip, HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Stretch, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 8, 0, 8),
        Visibility = Visibility.Collapsed,
    };
    internal IReadOnlyList<string> ExpandedGroups => _menuExpansion.Expanded;
    internal event Action? RowsChanged;

    internal void Position(AnchorCorner anchor, double width = WallViewportPolicy.MenuWidthDip, bool floating = false)
    {
        var right = anchor is AnchorCorner.TopRight or AnchorCorner.BottomRight;
        var inset = floating ? FloatingPanelFrame.WallInset : 0;
        // The inset moves the sidebar and menu inward within their fixed rail.
        // Keep the opposite edge at the tile viewport boundary on either anchor.
        Element.Width = Math.Max(0, width - inset);
        Element.HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        Element.Margin = right ? new Thickness(0, inset, WallViewportPolicy.SidebarWidthDip + inset, inset)
            : new Thickness(WallViewportPolicy.SidebarWidthDip + inset, inset, 0, inset);
    }

    internal void Render(WallDocument document, bool active)
    {
        if (_stopped) return;
        var preserveOffset = _surface.IsSecondaryView;
        if (preserveOffset && Element.Content is not null) _verticalOffset = Element.VerticalOffset;
        Element.Visibility = document.Settings.MenuStart ? Visibility.Visible : Visibility.Collapsed;
        _menuImageCancellation.Cancel(); _menuImageCancellation.Dispose();
        _menuImageCancellation = new();
        _imageEdge = ImagePixelEdge();
        _menuImageRequests.Clear();
        _menuIcons.Clear();
        _menuStringRefreshers.Clear();
        _refreshRecentGroup = null;
        var groups = document.Lanes.SelectMany(lane => lane.Groups).ToArray();
        if (_menuExpansion.Retain(groups.Select(group => group.Id))) _expansionChanged?.Invoke(_menuExpansion.Expanded);
        if (!document.Settings.MenuStart || !active) { Element.Content = null; return; }
        var panel = new StackPanel { Spacing = 0 };
        var updateExpansions = new List<Action>();
        var unnamedIndex = 0;
        foreach (var group in groups)
        {
            var isRecent = group.IsAutomatic;
            var entries = isRecent ? ReadRecentEntries(group) :
                MemberLayoutOrder.Order(group.Members).Where(member => member.Entry is not null || member is SearchMember).ToArray();
            if (!isRecent && entries.Length == 0) continue;
            var unnamedNumber = !isRecent && string.IsNullOrWhiteSpace(group.Title) ? ++unnamedIndex : 0;
            string? ReadGroupTitle() => unnamedNumber == 0 ? WallSurface.GroupTitle(group) :
                string.Format(System.Globalization.CultureInfo.InvariantCulture, ProductStrings.Get("MenuStart.Unnamed"), unnamedNumber);
            var groupTitle = ReadGroupTitle();
            var header = new Grid { Height = 32 };
            header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new() { Width = new GridLength(32) });
            var title = new TextBlock
            {
                Text = groupTitle, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            AutomationProperties.SetAutomationId(title, "menu-group-title-" + group.Id);
            header.Children.Add(title);
            var chevron = new FontIcon { FontSize = 12 };
            Grid.SetColumn(chevron, 1); header.Children.Add(chevron);
            var toggle = new Button
            {
                Content = header, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            };
            AutomationProperties.SetAutomationId(toggle, "menu-group-toggle-" + group.Id);
            toggle.Click += (_, _) =>
            {
                if (!_canInteract()) return;
                _menuExpansion.Toggle(group.Id);
                _expansionChanged?.Invoke(_menuExpansion.Expanded);
                var offset = Element.VerticalOffset;
                // Keep the pressed/focused header in the live tree. Replacing the
                // whole menu here can relocate focus into the adjacent rail.
                foreach (var update in updateExpansions) update();
                Element.UpdateLayout();
                Element.ChangeView(null, Math.Min(offset, Element.ScrollableHeight), null, true);
                RowsChanged?.Invoke();
            };
            panel.Children.Add(toggle);
            var entryPanel = new StackPanel { Spacing = 0 };
            panel.Children.Add(entryPanel);
            var registeredIcons = new List<(string Id, PuzzleCanvasView Icon)>();
            var emptyLabel = group.IsRecentlyUsed || group.Kind == StartGroupKind.Folder ? new TextBlock
            {
                Text = ProductStrings.Get(group.Kind == StartGroupKind.Folder ? "AutoGroup.FolderEmpty" : "MenuStart.RecentEmpty"),
                Margin = new Thickness(28, 6, 12, 6),
                TextWrapping = TextWrapping.Wrap,
            } : null;
            Action? refreshSearchRow = null;
            bool? displayedExpanded = null;
            void RefreshExpansionText()
            {
                var action = ProductStrings.Get(_menuExpansion.Contains(group.Id) ? "MenuStart.Collapse" : "MenuStart.Expand");
                AutomationProperties.SetName(toggle, action + " " + groupTitle);
                ActionIcon.SetTip(toggle, action);
            }
            _menuStringRefreshers.Add(() =>
            {
                title.Text = groupTitle = ReadGroupTitle();
                if (emptyLabel is not null) emptyLabel.Text = ProductStrings.Get(group.Kind == StartGroupKind.Folder ? "AutoGroup.FolderEmpty" : "MenuStart.RecentEmpty");
                refreshSearchRow?.Invoke();
                RefreshExpansionText();
            });
            void UpdateExpansion()
            {
                var expanded = _menuExpansion.Contains(group.Id);
                if (displayedExpanded == expanded) return;
                displayedExpanded = expanded;
                chevron.Glyph = expanded ? "\uE70E" : "\uE70D";
                RefreshExpansionText();
                // A source can also be visible in its original group.
                foreach (var (id, icon) in registeredIcons)
                {
                    if (!_menuIcons.TryGetValue(id, out var rows)) continue;
                    rows.Icons.Remove(icon);
                    if (rows.Icons.Count == 0) _menuIcons.Remove(id);
                }
                registeredIcons.Clear();
                refreshSearchRow = null;
                entryPanel.Children.Clear();
                if (!expanded) return;
                if (entries.Length == 0 && emptyLabel is not null) entryPanel.Children.Add(emptyLabel);
                foreach (var member in entries)
                {
                    var isSearch = member is SearchMember;
                    var content = new Grid { Margin = new Thickness(16, 0, 0, 0) };
                    content.ColumnDefinitions.Add(new() { Width = new GridLength(44) });
                    content.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                    if (isSearch)
                    {
                        var icon = ActionIcon.Glyph(ActionIcon.Search, 20);
                        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
                        content.Children.Add(icon);
                    }
                    else
                    {
                        var frame = FrameFor(member.Id);
                        var icon = WallMemberVisualFactory.CreateMenuIcon(member, frame, _scale());
                        content.Children.Add(icon);
                        if (!_menuIcons.TryGetValue(member.Id, out var rows))
                            _menuIcons[member.Id] = rows = new(member);
                        rows.Icons.Add(icon);
                        registeredIcons.Add((member.Id, icon));
                        UpdateFrame(member.Id, frame);
                    }
                    var label = new TextBlock { Text = WallMemberVisualFactory.ResolveTitle(member),
                        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(0, 0, 12, 0) };
                    Grid.SetColumn(label, 1); content.Children.Add(label);
                    var row = CreateRow(content);
                    if (isSearch)
                    {
                        AutomationProperties.SetAutomationId(row, "menu-start-search");
                        refreshSearchRow = () =>
                        {
                            label.Text = WallMemberVisualFactory.ResolveTitle(member);
                            AutomationProperties.SetName(row, label.Text);
                            ActionIcon.SetTip(row, ProductStrings.Get("Catalog.Tool.taskbar-search"));
                        };
                        refreshSearchRow();
                        row.Click += (_, _) => { if (_canInteract()) _openSearch(); };
                    }
                    else
                    {
                        _surface.AttachMemberContextMenu(row, member, recentlyUsed: isRecent, canOpen: isRecent ? _canInteract : null);
                        row.Click += (_, _) => { if (_canInteract()) _launch(member.Id); };
                        AutomationProperties.SetAutomationId(row, (group.Kind switch
                        {
                            StartGroupKind.RecentlyUsed => "menu-recently-used-member-",
                            StartGroupKind.RecentlyAdded => "menu-recently-added-member-",
                            StartGroupKind.Folder => "menu-folder-member-",
                            _ => "menu-member-",
                        }) + member.Id);
                        AutomationProperties.SetName(row, label.Text);
                        if (group.Kind is not (StartGroupKind.RecentlyAdded or StartGroupKind.Folder))
                            WallMemberVisualFactory.SetTargetTooltip(row, member,
                                command: _surface.ResolveTargetCommand?.Invoke(member.Id), hoverRegion: Element, isTile: false);
                    }
                    entryPanel.Children.Add(row);
                }
            }
            updateExpansions.Add(UpdateExpansion);
            UpdateExpansion();
            if (isRecent) _refreshRecentGroup += () =>
            {
                var updated = ReadRecentEntries(group);
                if (entries.SequenceEqual(updated)) return;
                entries = updated;
                if (displayedExpanded != true) return;
                displayedExpanded = null;
                UpdateExpansion();
                RowsChanged?.Invoke();
            };
        }
        Element.Content = panel;
        RowsChanged?.Invoke();
        if (preserveOffset && _verticalOffset > 0)
            Element.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!ReferenceEquals(Element.Content, panel)) return;
                Element.UpdateLayout();
                Element.ChangeView(null, Math.Min(_verticalOffset, Element.ScrollableHeight), null, true);
            });
    }

    private WallMember[] ReadRecentEntries(StartGroup group) =>
        _surface.ReadAutomaticItems(group).Select(item => item.Source).ToArray();

    private PuzzleFrame? FrameFor(string id) => _surface.ResolveMenuFrame?.Invoke(id) ??
        _surface.ResolveRecentTransition?.Invoke(id)?.NextFrame;

    internal void RefreshRecentlyUsed() => _refreshRecentGroup?.Invoke();

    private static Button CreateRow(UIElement content) => new()
    {
        Content = content, Height = 36, Padding = new Thickness(0), BorderThickness = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
    };

    internal void RefreshStrings()
    {
        foreach (var refresh in _menuStringRefreshers) refresh();
    }

    internal void AddVisibleMembers(HashSet<string> members)
    {
        if (Element.Visibility != Visibility.Visible || Element.ViewportHeight <= 0) return;
        const double approachMargin = 36; // One shortcut row.
        foreach (var (id, rows) in _menuIcons)
        {
            foreach (var icon in rows.Icons)
            {
                if (!icon.IsLoaded || icon.ActualHeight <= 0) continue;
                var y = icon.TransformToVisual(Element).TransformPoint(default).Y;
                if (y >= Element.ViewportHeight + approachMargin || y + icon.ActualHeight <= -approachMargin) continue;
                members.Add(id);
                break;
            }
        }
    }

    private int ImagePixelEdge() => Math.Max(1, checked((int)Math.Ceiling(WallMemberVisualFactory.MenuIconSize * _scale())));

    internal void RefreshImageScale()
    {
        if (_stopped || _menuIcons.Count == 0) return;
        var edge = ImagePixelEdge();
        if (_imageEdge == edge) return;
        _imageEdge = edge;
        foreach (var id in _menuIcons.Keys) UpdateFrame(id, FrameFor(id));
    }

    internal void UpdateFrame(string memberId, PuzzleFrame? frame)
    {
        if (_stopped || !_menuIcons.TryGetValue(memberId, out var rows)) return;
        if (frame is null) { foreach (var icon in rows.Icons) icon.UpdateFrame(null); _menuImageRequests.Remove(memberId); return; }
        var edge = ImagePixelEdge();
        if (_menuImageRequests.TryGetValue(memberId, out var existing) && ReferenceEquals(existing.Frame, frame) && existing.Edge == edge)
        {
            if (existing.Display is { } display) foreach (var icon in rows.Icons) icon.UpdateFrame(display);
            return;
        }
        var request = new MenuImageRequest(frame, edge);
        _menuImageRequests[memberId] = request;
        var work = PrepareMenuImageAsync(rows.Member, request, _menuImageCancellation.Token);
        _menuImageLoads.Add(work);
        _ = work.ContinueWith(_ => Element.DispatcherQueue.TryEnqueue(() => _menuImageLoads.Remove(work)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task PrepareMenuImageAsync(WallMember member, MenuImageRequest request, CancellationToken token)
    {
        try
        {
            var result = await _images.PrepareMenuDisplayFrameAsync(member, request.Frame, request.Edge,
                WallMemberVisualFactory.MenuIconDisplay, _surface.ResolvePreparedIconSeries?.Invoke(member.Id), token);
            if (token.IsCancellationRequested || _stopped ||
                !_menuImageRequests.TryGetValue(member.Id, out var current) || !ReferenceEquals(current, request)) return;
            request.Display = result;
            if (_menuIcons.TryGetValue(member.Id, out var rows)) foreach (var icon in rows.Icons) icon.UpdateFrame(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Warn("MenuImages", ex.Message); }
    }

    internal async Task ShutdownAsync()
    {
        _stopped = true;
        _menuImageCancellation.Cancel();
        _menuImageCancellation.Dispose();
        Element.Content = null;
        _menuIcons.Clear();
        _menuStringRefreshers.Clear();
        _refreshRecentGroup = null;
        _menuImageRequests.Clear();
        if (_menuImageLoads.Count != 0) await Task.WhenAll(_menuImageLoads.ToArray());
        _menuImageLoads.Clear();
    }
}
