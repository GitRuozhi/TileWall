using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Shell;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace TileWall.Views;

/// <summary>A fixed Windows destination rail; expanded text overlays the wall.</summary>
internal sealed class WindowsSidebar : Panel
{
    internal const double ExpandedWidth = WallViewportPolicy.MenuWidthDip;
    private const double CollapsedWidth = 48;
    private const double RowHeight = 48;
    private sealed record Row(string Key, WindowsShortcut? Shortcut, Button Button, Grid Content, TextBlock Label, Ellipse? Badge);
    private readonly List<Row> _rows = [];
    private readonly StackPanel _items = new();
    private readonly Grid _itemsHost = new();
    private readonly Grid _rail = new();
    private readonly Row[] _hidePriority;
    private readonly Button _brand;
    private readonly Action<string> _status;
    private readonly Action<bool> _menuVisibility;
    private readonly Func<bool> _showUnavailableControls;
    private readonly Func<bool>? _canInteract;
    private readonly AccessibilitySettings _accessibility = new();
    private readonly UISettings _colors = new();
    private UIElement? _pointerTrackingRoot;
    private PointerEventHandler? _pointerMovedHandler;
    private AnchorCorner? _anchor;
    private WallLanguageMode? _language;
    private bool _expanded, _pointerInside, _menuOpen;
    private bool _updateAvailable;
    private MenuFlyoutItem? _updateMenuItem;
    private UpdateBadge? _updateBadge;
    private DispatcherQueueTimer? _updateProbeDelay;

    internal WindowsSidebar(Action<string> status, Action<bool> menuVisibility, Func<bool> showUnavailableControls,
        Func<bool>? canInteract = null)
    {
        _status = status; _menuVisibility = menuVisibility; _showUnavailableControls = showUnavailableControls;
        _canInteract = canInteract;
        Width = CollapsedWidth;
        AutomationProperties.SetAutomationId(this, "windows-sidebar");
        _itemsHost.Children.Add(_items);
        // Standard Button visual states provide pointer, pressed, disabled and keyboard
        // focus feedback. Only the rail's transparent resting fill is overridden.
        Resources["ButtonBackground"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Resources["ButtonBorderBrush"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Add("Power", "\uE7E8", null);
        Add("Settings", "\uE713", WindowsShortcut.Settings);
        Add("Explorer", "\uEC50", WindowsShortcut.Explorer);
        Add("Profile", "\uEC25", WindowsShortcut.Profile);
        Add("Network", "\uEC27", WindowsShortcut.Network);
        Add("Videos", "\uE714", WindowsShortcut.Videos);
        Add("Pictures", "\uEB9F", WindowsShortcut.Pictures);
        Add("Music", "\uEC4F", WindowsShortcut.Music);
        Add("Downloads", "\uE896", WindowsShortcut.Downloads);
        Add("Documents", "\uE7C3", WindowsShortcut.Documents);
        Add("User", "\uE77B", null);
        Add("TileWall", string.Empty, null);
        string[] hideOrder = ["Music", "Pictures", "Videos", "Network", "Documents", "Profile",
            "Downloads", "Explorer", "Settings", "User", "Power"];
        _hidePriority = hideOrder.Select(key => _rows.Single(row => row.Key == key)).ToArray();
        _brand = _rows.Single(row => row.Key == "TileWall").Button;
        _rail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _rail.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_brand, 0); _rail.Children.Add(_brand);
        Grid.SetRow(_itemsHost, 1); _rail.Children.Add(_itemsHost);
        Children.Add(_rail);
        PointerEntered += (_, args) =>
        {
            // Routed pointer transitions can outlive the layout that caused them.
            // Only the currently arranged rail, on either anchor, owns its hover.
            if (!ContainsPointer(args)) return;
            _pointerInside = true;
            SetExpanded(true);
        };
        PointerExited += (_, args) =>
        {
            if (ContainsPointer(args)) return;
            _pointerInside = false;
            if (!_menuOpen) SetExpanded(false);
        };
        GotFocus += (_, _) =>
        {
            // Pointer hover opens the rail above. Automatic/programmatic focus
            // relocation from another control must not open it over that control.
            if (XamlRoot is { } root && FocusManager.GetFocusedElement(root) is UIElement focused &&
                focused.FocusState == FocusState.Keyboard) SetExpanded(true);
        };
        LostFocus += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_pointerInside || _menuOpen || XamlRoot is null) return;
            var current = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            while (current is not null)
            {
                if (ReferenceEquals(current, this)) return;
                current = VisualTreeHelper.GetParent(current);
            }
            SetExpanded(false);
        });
        KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Escape || _menuOpen) return;
            SetExpanded(false); args.Handled = true;
        };
        ActualThemeChanged += (_, _) => RefreshBrush();
        Loaded += (_, _) =>
        {
            RefreshBrush();
        };
        VisualStyles.TrackChrome(this, _ => RebuildMenus());
        Unloaded += (_, _) =>
        {
            foreach (var row in _rows) row.Button.Flyout?.Hide();
            _updateProbeDelay?.Stop();
            StopPointerTracking();
            _pointerInside = false; SetExpanded(false);
        };
    }

    private void Add(string key, string glyph, WindowsShortcut? shortcut)
    {
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CollapsedWidth) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        FrameworkElement icon = key == "User" ? CreateUserIcon() : key == "TileWall" ?
            new Image { Width = 16, Height = 16, Source = BrandSource() } : ActionIcon.Glyph(glyph);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        var iconHost = new Grid
        {
            Width = 24, Height = 24,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        iconHost.Children.Add(icon);
        Ellipse? badge = null;
        if (key == "Power")
        {
            badge = new Ellipse
            {
                Width = 8, Height = 8,
                Fill = new SolidColorBrush(Color.FromArgb(255, 232, 17, 35)),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            iconHost.Children.Add(badge);
        }
        content.Children.Add(iconHost);
        var label = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0),
            TextTrimming = TextTrimming.CharacterEllipsis, Visibility = Visibility.Collapsed,
        };
        Grid.SetColumn(label, 1); content.Children.Add(label);
        var button = new Button
        {
            Content = content, Height = RowHeight, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(button, "windows-sidebar-" + key.ToLowerInvariant());
        if (key == "TileWall") { button.IsTabStop = false; button.AllowFocusOnInteraction = false; }
        if (shortcut is { } action) button.Click += async (_, _) => await InvokeAsync(action);
        _rows.Add(new Row(key, shortcut, button, content, label, badge));
    }

    private static PersonPicture CreateUserIcon()
    {
        var icon = new PersonPicture
        {
            Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
        };
        icon.Resources["SymbolThemeFontFamily"] = new FontFamily("Segoe MDL2 Assets");

        var path = LocalAccountPicture.FindSmallPicturePath();
        if (path is null) return icon;

        try
        {
            icon.ProfilePicture = new BitmapImage { UriSource = new Uri(path, UriKind.Absolute) };
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or
            System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            // PersonPicture shows its built-in MDL2 person glyph when the photo is unavailable.
        }
        return icon;
    }

    internal void Configure(AnchorCorner anchor, bool fullScreen)
    {
        // The caller owns all viewport geometry. In both modes this is an overlay host;
        // only the caller budgets the collapsed 48 DIP rail into windowed wall sizing.
        Tag = fullScreen ? "fullscreen" : "windowed";
        if (_anchor != anchor)
        {
            _anchor = anchor;
            var right = anchor is AnchorCorner.TopRight or AnchorCorner.BottomRight;
            var bottom = anchor is AnchorCorner.BottomLeft or AnchorCorner.BottomRight;
            _rail.RowDefinitions[0].Height = bottom ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            _rail.RowDefinitions[1].Height = bottom ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            Grid.SetRow(_brand, bottom ? 0 : 1);
            Grid.SetRow(_itemsHost, bottom ? 1 : 0);
            _items.VerticalAlignment = bottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            _items.Children.Clear();
            var entries = _rows.Where(row => row.Key != "TileWall");
            var ordered = bottom ? entries.Reverse() : entries;
            foreach (var row in ordered) _items.Children.Add(row.Button);
            foreach (var row in _rows)
            {
                row.Content.ColumnDefinitions[0].Width = right ? new GridLength(1, GridUnitType.Star) : new GridLength(CollapsedWidth);
                row.Content.ColumnDefinitions[1].Width = right ? new GridLength(CollapsedWidth) : new GridLength(1, GridUnitType.Star);
                Grid.SetColumn((FrameworkElement)row.Content.Children[0], right ? 1 : 0);
                Grid.SetColumn(row.Label, right ? 0 : 1);
                row.Label.Margin = right ? new Thickness(12, 0, 0, 0) : new Thickness(0, 0, 12, 0);
                if (row.Button.Flyout is { } flyout) flyout.Hide();
            }
        }
        RefreshStrings();
    }

    internal void RefreshStrings()
    {
        if (_language == ProductStrings.Language) return;
        _language = ProductStrings.Language;
        foreach (var row in _rows)
        {
            var text = row.Key == "TileWall" ? "TileWall" : ProductStrings.Get("Sidebar." + row.Key);
            row.Label.Text = text;
            AutomationProperties.SetName(row.Button, text);
            ActionIcon.SetTip(row.Button, _expanded ? null : text);
        }
        UpdatePowerAccessibility(_rows.Single(row => row.Key == "Power"));
        RebuildMenus();
    }

    private void RebuildMenus()
    {
        if (_language is null) return;
        foreach (var row in _rows)
        {
            if (row.Shortcut is not null || row.Key == "TileWall") continue;
            row.Button.Flyout?.Hide();
            row.Button.Flyout = CreateMenu(row.Key == "Power");
        }
    }

    private MenuFlyout CreateMenu(bool power)
    {
        // Auto is rejected by WinUI's native Flyout placement validator when assigned directly.
        var presenterStyle = (Style)XamlReader.Load($$"""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="MenuFlyoutPresenter">
                <Setter Property="MinWidth" Value="{{ExpandedWidth}}" />
                <Setter Property="Width" Value="{{ExpandedWidth}}" />
                <Setter Property="MaxWidth" Value="{{ExpandedWidth}}" />
            </Style>
            """);
        // Keep the shared MenuFlyoutPresenter theme while pinning all size constraints.
        if (Application.Current.Resources.TryGetValue(typeof(MenuFlyoutPresenter), out var sharedStyle)
            && sharedStyle is Style baseStyle)
            presenterStyle.BasedOn = baseStyle;
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Top, MenuFlyoutPresenterStyle = presenterStyle };
        var actions = power
            ? new (WindowsShortcut Action, string Key)[]
            {
                (WindowsShortcut.Lock, "Sidebar.ReturnToLogin"),
                (WindowsShortcut.Sleep, "Sidebar.Sleep"),
                (WindowsShortcut.Hibernate, "Sidebar.Hibernate"),
                (WindowsShortcut.ShutDown, "Sidebar.ShutDown"),
                (WindowsShortcut.Restart, "Sidebar.Restart"),
            }
            : [
                (WindowsShortcut.AccountSettings, "Sidebar.AccountSettings"),
                (WindowsShortcut.Lock, "Sidebar.Lock"),
                (WindowsShortcut.SignOut, "Sidebar.SignOut"),
            ];
        var actionItems = new List<(WindowsShortcut Action, MenuFlyoutItem Item)>();
        if (power)
        {
            var updateItem = new MenuFlyoutItem
            {
                Text = ProductStrings.Get("Sidebar.WindowsUpdate"),
                Icon = UpdateIcon(),
                Visibility = Visibility.Visible,
            };
            _updateBadge = new UpdateBadge(updateItem);
            _updateBadge.SetVisible(_updateAvailable);
            AutomationProperties.SetAutomationId(updateItem, "windows-sidebar-windowsupdate");
            AutomationProperties.SetName(updateItem, updateItem.Text);
            updateItem.Click += async (_, _) => await OpenWindowsUpdateAsync();
            menu.Items.Add(updateItem);
            _updateMenuItem = updateItem;
            ApplyUpdateItemState(updateItem);
        }
        foreach (var (action, key) in actions)
        {
            var item = new MenuFlyoutItem { Text = ProductStrings.Get(key), Icon = ActionIcon.Glyph(action switch
            {
                WindowsShortcut.Sleep or WindowsShortcut.Hibernate => "\uE708", WindowsShortcut.ShutDown => "\uE7E8", WindowsShortcut.Restart => "\uE72C",
                WindowsShortcut.AccountSettings => "\uE713", WindowsShortcut.Lock => "\uE72E", _ => "\uF3B1",
            }) };
            AutomationProperties.SetAutomationId(item, "windows-sidebar-" + key["Sidebar.".Length..].ToLowerInvariant());
            AutomationProperties.SetName(item, item.Text);
            item.Click += async (_, _) => await InvokeAsync(action);
            menu.Items.Add(item);
            actionItems.Add((action, item));
        }
        menu.Opening += (_, _) =>
        {
            foreach (var (action, item) in actionItems)
            {
                item.IsEnabled = WindowsShortcutLauncher.IsAvailable(action);
                UnavailableControls.Project(item, _showUnavailableControls());
                var tip = item.IsEnabled ? item.Text : ProductStrings.Get("Sidebar.Unavailable");
                ActionIcon.SetTip(item, string.Equals(tip, item.Text, StringComparison.Ordinal) ? null : tip);
                AutomationProperties.SetHelpText(item, item.IsEnabled ? "" : tip);
            }
            if (power && _updateMenuItem is { } update) ApplyUpdateItemState(update);
            _menuOpen = true; SetExpanded(true); _menuVisibility(true);
        };
        menu.Opened += (_, _) =>
        {
            if (_canInteract?.Invoke() == false || menu.Items.All(item => item.Visibility == Visibility.Collapsed)) menu.Hide();
        };
        menu.Closed += (_, _) =>
        {
            _menuOpen = false; _menuVisibility(false);
            if (!_pointerInside) SetExpanded(false);
        };
        return menu;
    }

    private async Task InvokeAsync(WindowsShortcut action)
    {
        if (_canInteract?.Invoke() == false) return;
        var error = await WindowsShortcutLauncher.OpenAsync(action);
        if (error is not null) _status(string.Format(ProductStrings.Get("Sidebar.OpenFailed"), error));
    }

    private async Task RefreshUpdateStateAsync()
    {
        try
        {
            var state = await WindowsUpdateProbe.GetAsync();
            if (XamlRoot is null) return;
            DispatcherQueue.TryEnqueue(() => SetUpdateAvailable(state.HasUpdates));
        }
        catch (Exception) { }
    }

    internal void OnWallShown()
    {
        _updateProbeDelay ??= DispatcherQueue.CreateTimer();
        _updateProbeDelay.Stop();
        _updateProbeDelay.Interval = TimeSpan.FromSeconds(2);
        _updateProbeDelay.IsRepeating = false;
        _updateProbeDelay.Tick -= OnUpdateProbeDelayTick;
        _updateProbeDelay.Tick += OnUpdateProbeDelayTick;
        _updateProbeDelay.Start();
    }

    internal void OnWallHidden() => _updateProbeDelay?.Stop();

    private void OnUpdateProbeDelayTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        _ = RefreshUpdateStateAsync();
    }

    private void SetUpdateAvailable(bool available)
    {
        if (_updateAvailable == available) return;
        _updateAvailable = available;
        var power = _rows.Single(row => row.Key == "Power");
        if (power.Badge is not null)
            power.Badge.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        _updateBadge?.SetVisible(available);
        if (_updateMenuItem is { } update) ApplyUpdateItemState(update);
        UpdatePowerAccessibility(power);
    }

    private void ApplyUpdateItemState(MenuFlyoutItem item)
    {
        item.IsEnabled = _updateAvailable;
        UnavailableControls.Project(item, _showUnavailableControls());
        var tip = item.IsEnabled ? item.Text : ProductStrings.Get("Sidebar.Unavailable");
        ActionIcon.SetTip(item, string.Equals(tip, item.Text, StringComparison.Ordinal) ? null : tip);
        AutomationProperties.SetHelpText(item, item.IsEnabled ? "" : tip);
    }

    private static PathIcon UpdateIcon() => AppIcons.WindowsUpdate();

    private void UpdatePowerAccessibility(Row power)
    {
        var text = ProductStrings.Get("Sidebar.Power");
        var extra = _updateAvailable ? ProductStrings.Get("Sidebar.UpdateAvailable") : null;
        var accessibleName = extra is null ? text : text + " · " + extra;
        AutomationProperties.SetName(power.Button, accessibleName);
        ActionIcon.SetTip(power.Button, _expanded ? extra : accessibleName);
        AutomationProperties.SetHelpText(power.Button, extra ?? "");
    }

    private async Task OpenWindowsUpdateAsync()
    {
        if (_canInteract?.Invoke() == false) return;
        try
        {
            if (!await Launcher.LaunchUriAsync(new Uri("ms-settings:windowsupdate")))
                _status(ProductStrings.Get("Sidebar.WindowsUpdateFailed"));
        }
        catch (Exception)
        {
            _status(ProductStrings.Get("Sidebar.WindowsUpdateFailed"));
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        ApplyHeightBudget(availableSize.Height);
        _rail.Measure(availableSize);
        return _rail.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // The final slot can be smaller than the measure constraint. Re-measure
        // changed visibility before arranging, so every retained row remains whole.
        if (ApplyHeightBudget(finalSize.Height)) _rail.Measure(finalSize);
        _rail.Arrange(new Rect(new Point(), finalSize));
        return finalSize;
    }

    private bool ApplyHeightBudget(double height)
    {
        var slots = double.IsFinite(height)
            ? (int)Math.Clamp(Math.Floor(height / RowHeight), 0, _rows.Count)
            : _rows.Count;
        // Branding stays at the far end when it and at least Power fit. It must
        // yield the last complete slot to Power instead of clipping that action.
        var showBrand = slots >= 2;
        var actionSlots = slots - (showBrand ? 1 : 0);
        var hiddenCount = _hidePriority.Length - Math.Min(actionSlots, _hidePriority.Length);
        var changed = SetRowVisibility(_brand, showBrand);
        for (var i = 0; i < _hidePriority.Length; i++)
            changed |= SetRowVisibility(_hidePriority[i].Button, i >= hiddenCount);
        return changed;
    }

    private static bool SetRowVisibility(Button button, bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (button.Visibility == visibility) return false;
        if (!visible) button.Flyout?.Hide();
        button.Visibility = visibility;
        return true;
    }

    internal void Collapse()
    {
        foreach (var row in _rows) row.Button.Flyout?.Hide();
        _pointerInside = false;
        SetExpanded(false);
    }

    private void SetExpanded(bool expanded)
    {
        if (_expanded == expanded)
        {
            if (expanded) StartPointerTracking();
            return;
        }
        _expanded = expanded; Width = expanded ? ExpandedWidth : CollapsedWidth;
        foreach (var row in _rows)
        {
            row.Label.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            if (row.Key == "Power") UpdatePowerAccessibility(row);
            else ActionIcon.SetTip(row.Button, expanded ? null : row.Label.Text);
        }
        if (expanded) StartPointerTracking(); else StopPointerTracking();
        RefreshBrush();
    }

    private void StartPointerTracking()
    {
        if (_pointerTrackingRoot is not null || XamlRoot?.Content is not UIElement root) return;
        _pointerTrackingRoot = root;
        _pointerMovedHandler = TrackPointerPosition;
        root.AddHandler(UIElement.PointerMovedEvent, _pointerMovedHandler, true);
    }

    private void StopPointerTracking()
    {
        if (_pointerTrackingRoot is { } root && _pointerMovedHandler is { } handler)
            root.RemoveHandler(UIElement.PointerMovedEvent, handler);
        _pointerTrackingRoot = null;
        _pointerMovedHandler = null;
    }

    private void TrackPointerPosition(object sender, PointerRoutedEventArgs args)
    {
        if (!_expanded || _pointerTrackingRoot is null || ActualWidth <= 0 || ActualHeight <= 0) return;
        var inside = ContainsPointer(args);
        _pointerInside = inside;
        if (!inside && !_menuOpen) SetExpanded(false);
    }

    private bool ContainsPointer(PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(this).Position;
        // Width changes before the next arrange updates ActualWidth. Do not let a
        // just-collapsed rail keep claiming its old expanded rectangle meanwhile.
        var width = Math.Min(Width, ActualWidth);
        var left = _anchor is AnchorCorner.TopRight or AnchorCorner.BottomRight ? ActualWidth - width : 0;
        return point.X >= left && point.Y >= 0 && point.X < left + width && point.Y < ActualHeight;
    }

    private void RefreshBrush()
    {
        // ActualTheme inherits the wall's explicit/system theme. Native Button styles
        // retain their own high-contrast hover, pressed and keyboard focus resources.
        var contrast = _accessibility.HighContrast;
        var color = ActualTheme == ElementTheme.Dark ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 243, 243, 243);
        Background = contrast ? new SolidColorBrush(_colors.GetColorValue(UIColorType.Background))
            : !_expanded ? new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            : !_colors.AdvancedEffectsEnabled ? new SolidColorBrush(color)
            : new AcrylicBrush { TintColor = color, TintOpacity = .65, FallbackColor = color };
        foreach (var row in _rows.Where(row => row.Key == "TileWall"))
            if (row.Content.Children[0] is Image brand) brand.Source = BrandSource();
    }

    private SvgImageSource BrandSource() => new(new Uri(ActualTheme == ElementTheme.Dark
        ? "ms-appx:///Assets/TileWallMonochromeLight.svg" : "ms-appx:///Assets/TileWallMonochrome.svg"));
}
