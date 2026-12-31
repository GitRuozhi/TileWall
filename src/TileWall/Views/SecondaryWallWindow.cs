using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TileWall.ApplicationModel;
using TileWall.Core.Application;
using TileWall.Core.Shell;
using TileWall.Core.Updates;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Resources;
using TileWall.Shell.Interop;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI.ViewManagement;

namespace TileWall.Views;

// A projection of the primary wall's committed document. This window does not own a session.
internal sealed partial class SecondaryWallWindow : Window
{
    private readonly Grid _root = new();
    private readonly StatusOverlay _status = new(followWallStyle: true);
    private readonly StatusOverlay _calendarFeedback = new(followWallStyle: true);
    private readonly FeedbackHost _feedbackHost;
    private UpdateNoticeOverlay? _updateNotice;
    private readonly Grid _sidebarHost = new() { VerticalAlignment = VerticalAlignment.Top };
    private readonly WindowsSidebar _sidebar;
    private readonly MenuStartView _menu;
    private readonly ScrollViewer _scroll = new()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollMode = ScrollMode.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalContentAlignment = HorizontalAlignment.Left,
        VerticalContentAlignment = VerticalAlignment.Top,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        IsTabStop = true,
        ZoomMode = ZoomMode.Disabled,
    };
    private readonly RectangleGeometry _dragClip = new();
    private readonly WallScrollRail _horizontalRail = new();
    private readonly IntPtr _hwnd;
    private readonly NativeBackdropSurface _nativeBackdropSurface;
    private readonly NativeWallBackground _background;
    private FloatingPanelOutline? _outline;
    private readonly WallBackdrop _backdrop;
    private readonly UISettings _colors = new();
    private readonly SemaphoreSlim _snapshotSlot;
    private readonly Action<Task> _trackAppearance;
    private DisplayMonitor _display;
    private RectInt32? _taskbarArea;
    private TaskbarWindowAnchor _taskbarAnchor;
    private bool? _excludeFromFullscreen;
    private WallDocument? _document;
    private DecodedImageFrame? _customImage, _snapshot;
    private MicaWallpaper.Frame? _micaWallpaperFrame;
    private DesktopBackdropSnapshot.CapturedFrame? _capture;
    private AcrylicSnapshotRecipe? _snapshotRecipe;
    private CancellationTokenSource? _snapshotRequest;
    private XamlRoot? _xamlRoot;
    private Size? _fixedWindowSize;
    private (PointInt32 Position, SizeInt32 Size)? _committedCoverPlacement;
    private double _renderScale, _captureScale;
    private WallLanguageMode _language = ProductStrings.Language;
    private bool _dark, _highContrast, _reduced, _fallback = true, _materialReduced, _active, _closing;
    private bool _preparedToShow, _sharedCapture, _focusSearchOnActivation;
    private bool _tileMenuOpen, _sidebarMenuOpen, _interactionEnabled = true;

    internal SecondaryWallWindow(DisplayMonitor display, SemaphoreSlim snapshotSlot, Action<Task> trackAppearance, bool isTest,
        WallImageService images, IReadOnlyList<string> expandedMenuGroups,
        Action<IReadOnlyList<string>>? saveMenuExpansion = null)
    {
        _display = display;
        _snapshotSlot = snapshotSlot;
        _trackAppearance = trackAppearance;
        _menu = new MenuStartView(Surface, images, id => MenuEntryInvoked?.Invoke(id),
            () => MenuSearchInvoked?.Invoke(), () => CurrentScale, CanInteract,
            new MenuGroupExpansion(expandedMenuGroups), saveMenuExpansion);
        _sidebar = new WindowsSidebar(ShowStatus, OnSidebarMenuVisibilityChanged,
            () => _document?.Settings.ShowUnavailableControls == true, CanInteract);
        _sidebarHost.Children.Add(_sidebar);
        _scroll.Content = Surface;
        _root.Children.Add(_scroll);
        DragOverlay.Clip = _dragClip;
        _root.Children.Add(DragOverlay);
        _horizontalRail.Connect(_scroll, Surface.Metrics);
        _root.Children.Add(_horizontalRail);
        _root.Children.Add(_menu.Element);
        _root.Children.Add(_sidebarHost);
        InitializeResizeZones();
        _feedbackHost = new FeedbackHost(_status, _calendarFeedback)
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _root.Children.Add(_feedbackHost);
        _horizontalRail.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => PositionFeedbackHost());
        Surface.CalendarFeedbackChanged += message => _calendarFeedback.Show(message, kind: FeedbackKind.Failure);
        AutomationProperties.SetAutomationId(_root, "secondary-wall-root");
        AutomationProperties.SetAutomationId(_scroll, "secondary-wall-scroll");
        Content = _root;
        Title = $"TileWall {ProductVersion.Display}";
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var style = Win32Api.GetWindowLongPtrW(_hwnd, -16).ToInt64();
        Win32Api.SetWindowLongPtrW(_hwnd, -16, new IntPtr(style & ~0x00C40000L)); // WS_CAPTION | WS_THICKFRAME
        Win32Api.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0037); // FRAMECHANGED | NOACTIVATE | NOZORDER | NOMOVE | NOSIZE
        _nativeBackdropSurface = new(_hwnd);
        // A first move flush with an adjoining display can retain the old
        // window DPI on Windows 10. Enter the target monitor before positioning the wall.
        var screen = display.OuterBounds;
        AppWindow.MoveAndResize(new RectInt32(screen.X + screen.Width / 4, screen.Y + screen.Height / 4,
            Math.Max(1, screen.Width / 2), Math.Max(1, screen.Height / 2)));
        _background = new NativeWallBackground(_hwnd);
        _backdrop = new WallBackdrop(DispatcherQueue, OnMaterialChanged, isTest, _background)
        {
            HasOpaqueSnapshotCover = () => _snapshot is not null && _background.HasOpaqueSnapshotCover,
            WaitForFallbackCommit = WaitForCoverAsync,
            SimulatedMicaChanged = () =>
            {
                DispatcherQueue.TryEnqueue(() => { if (IsVisible) RefreshBackdrop(); });
                MicaWallpaperRefreshRequested?.Invoke(false);
            },
        };
        SystemBackdrop = _backdrop;
        _root.Loaded += (_, _) =>
        {
            if (_xamlRoot is not null) return;
            _xamlRoot = _root.XamlRoot;
            if (_xamlRoot is not null) _xamlRoot.Changed += XamlRootChanged;
            UpdateFloatingFrame();
            RefreshScale();
            if (_active) FocusContent();
        };
        _root.KeyDown += (_, e) =>
        {
            if (!_interactionEnabled || e.Key != Windows.System.VirtualKey.Escape || MenuOpen) return;
            e.Handled = true;
            SearchEscapeRequested?.Invoke();
        };
        _root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!_calendarFeedback.Owns(e.OriginalSource as DependencyObject))
                Surface.ResetCalendarBrowsing(e.OriginalSource as DependencyObject);
        }), true);
        _scroll.ViewChanged += (_, _) => ViewChanged?.Invoke();
        _scroll.SizeChanged += (_, _) => ViewChanged?.Invoke();
        _menu.Element.ViewChanged += (_, _) => ViewChanged?.Invoke();
        _menu.Element.SizeChanged += (_, _) => ViewChanged?.Invoke();
        _menu.RowsChanged += () => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => { if (IsVisible) ViewChanged?.Invoke(); });
        Surface.ContextMenuVisibilityChanged += open =>
        {
            _tileMenuOpen = open;
            if (!open) ForegroundChanged?.Invoke();
        };
        Activated += (_, args) =>
        {
            _active = args.WindowActivationState != WindowActivationState.Deactivated;
            if (_active && _focusSearchOnActivation) FocusContent();
            _backdrop.SetFocusIntent(_active);
            if (AppWindow.IsVisible)
            {
                UpdateZOrder();
                RefreshBackdrop();
            }
            if (_active && NeedsSimulatedMica) MicaWallpaperRefreshRequested?.Invoke(true);
            if (!_active) ForegroundChanged?.Invoke();
        };
        AppWindow.Closing += (_, args) =>
        {
            if (_closing) return;
            args.Cancel = true;
            ExitRequested?.Invoke();
        };
        Closed += (_, _) => DisposeResources();
    }

    internal Grid CaptureRoot => _root;
    internal WallSurface Surface { get; } = new() { IsSecondaryView = true };
    internal ScrollViewer Scroll => _scroll;
    internal Canvas DragOverlay { get; } = new()
    {
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
    };
    internal bool IsVisible => !_closing && AppWindow.IsVisible;
    internal bool UsesSimulatedMica => !_closing && _backdrop.UseSimulatedMica;
    internal bool NeedsSimulatedMica => IsVisible && UsesSimulatedMica;
    internal RectInt32 DisplayBounds => _display.OuterBounds;
    internal nint WindowHandle => _hwnd;
    internal bool MenuOpen => _tileMenuOpen || _sidebarMenuOpen;
    internal event Action<string>? MenuEntryInvoked;
    internal event Action? MenuSearchInvoked;
    internal event Action? ExitRequested, SearchEscapeRequested, ForegroundChanged, ViewChanged;
    internal event Action? DialogAcrylicSnapshotChanged;
    internal event Action<bool>? MicaWallpaperRefreshRequested;

    internal void ShowStatus(string message) => ShowStatus(message, FeedbackKind.Failure);

    internal void ShowStatus(string message, FeedbackKind kind) => _status.Show(message, transient: true, kind: kind);

    internal (DecodedImageFrame Image, RectInt32 Bounds, double Scale)? GetDialogAcrylicSnapshot(WallSettings settings)
    {
        if (settings.BackgroundMode != WallBackgroundMode.Acrylic || _highContrast || _reduced || _materialReduced ||
            _snapshot is not { } image || _snapshotRecipe is not { } recipe || _captureScale != CurrentScale ||
            recipe.EffectiveOpacity != Math.Round((float)AcrylicSnapshotRecipe.BackgroundOpacity(settings.BackgroundTransparency) * 255) / 255d)
            return null;
        return (image, _display.OuterBounds, _captureScale);
    }

    internal (DecodedImageFrame Image, RectInt32 Bounds)? TryGetOpaqueAcrylicBackdrop(bool dark, CancellationToken token)
    {
        if (_highContrast || _reduced || _materialReduced) return null;
        if (_snapshot is { } existing && _snapshotRecipe is { EffectiveOpacity: >= 0.999 })
            return (existing, _display.OuterBounds);
        if (_capture is not { } capture) return null;
        var recipe = _backdrop.SnapshotRecipe(dark) ?? _snapshotRecipe ?? _backdrop.PrepareHiddenSnapshotRecipe(dark);
        if (recipe is null) return null;
        return (DesktopBackdropSnapshot.BlurAndTint(capture, recipe.Value with { EffectiveOpacity = 1.0 }, token), _display.OuterBounds);
    }

    internal bool TryShowUpdateNotice(UpdateNotice notice, Action open)
    {
        if (!CanInteract() || MenuOpen || _root.XamlRoot is null) return false;
        if (_updateNotice is null)
        {
            _updateNotice = new();
            _feedbackHost.Children.Add(_updateNotice);
        }
        _updateNotice.Show(notice, open);
        return true;
    }

    internal void ClearUpdateNotice() => _updateNotice?.Clear();

    internal bool CanInteract() => _interactionEnabled && IsVisible;

    private void OnSidebarMenuVisibilityChanged(bool open)
    {
        _sidebarMenuOpen = open;
        if (!open) ForegroundChanged?.Invoke();
    }

    internal void SetInteractionEnabled(bool enabled)
    {
        if (_interactionEnabled == enabled) return;
        _interactionEnabled = enabled;
        _root.IsHitTestVisible = enabled;
        _scroll.IsEnabled = enabled;
        _menu.Element.IsEnabled = enabled;
        if (_document is { } document) UpdateResizeZones(document.Settings);
        if (!enabled)
        {
            _sidebar.Collapse();
            Surface.ClearTransientInteraction();
        }
    }

    internal void SetTaskbarPlacement(RectInt32? effectiveArea, TaskbarWindowAnchor anchor)
    {
        var geometryChanged = _taskbarArea != effectiveArea;
        _taskbarArea = effectiveArea;
        _taskbarAnchor = anchor;
        if (geometryChanged && (IsVisible || _preparedToShow)) Place();
        else if (IsVisible) UpdateZOrder();
    }

    internal RectInt32 ConstrainDialogWorkArea(RectInt32 workArea)
    {
        if (_document?.Settings is not { ActivateTaskbar: true } settings || _taskbarArea is null) return workArea;
        var area = PresentationArea(settings);
        var left = Math.Max(workArea.X, area.X);
        var top = Math.Max(workArea.Y, area.Y);
        var right = Math.Min((long)workArea.X + workArea.Width, (long)area.X + area.Width);
        var bottom = Math.Min((long)workArea.Y + workArea.Height, (long)area.Y + area.Height);
        return right > left && bottom > top ? new(left, top, (int)(right - left), (int)(bottom - top)) : workArea;
    }

    internal void UpdateMenuFrame(string memberId, PuzzleFrame? frame) => _menu.UpdateFrame(memberId, frame);

    internal void RefreshAutomaticGroups()
    {
        Surface.RefreshRecentlyUsedItems();
        _menu.RefreshRecentlyUsed();
    }

    internal void RefreshProductStrings()
    {
        if (_language == ProductStrings.Language) return;
        _language = ProductStrings.Language;
        _sidebar.RefreshStrings();
        _menu.RefreshStrings();
        _horizontalRail.RefreshStrings();
        _updateNotice?.RefreshStrings();
        if (IsVisible && _document is { } document) Surface.Render(document, rasterizationScale: CurrentScale);
    }

    internal void UpdateDisplay(DisplayMonitor display)
    {
        var changed = _display != display;
        if (_display.OuterBounds != display.OuterBounds) ClearSnapshot();
        _display = display;
        if (IsVisible || _preparedToShow && changed) Place();
    }

    internal void Present(WallDocument document)
    {
        if (ReferenceEquals(_document, document)) return;
        var previous = _document;
        _document = document;
        // Member and media changes keep this view's fixed window size. A wall
        // structure change (rows/columns/menu width) is a new wall size and must
        // stay unified with the primary wall.
        if (previous is null || document.Rows != previous.Rows || document.Columns != previous.Columns ||
            document.Settings.MenuStart != previous.Settings.MenuStart ||
            document.Settings.ExpandColumns != previous.Settings.ExpandColumns ||
            document.Settings.WindowedViewportWidthDip != previous.Settings.WindowedViewportWidthDip)
            _fixedWindowSize = null;
        if (IsVisible) Render();
    }

    internal void SetAppearance(bool dark, bool highContrast, bool reduced, DecodedImageFrame? customFrame,
        MicaWallpaper.Frame? micaWallpaperFrame)
    {
        if (_dark != dark || _highContrast != highContrast || _reduced != reduced) ClearSnapshot(keepCapture: true);
        _dark = dark;
        _highContrast = highContrast;
        _reduced = reduced;
        var theme = dark ? ElementTheme.Dark : ElementTheme.Light;
        if (_root.RequestedTheme != theme) _root.RequestedTheme = theme;
        Surface.RefreshCalendarAppearance();
        Surface.RefreshWeatherAppearance();
        var previous = _customImage;
        _customImage = customFrame;
        _micaWallpaperFrame = micaWallpaperFrame;
        if (IsVisible || _preparedToShow && _document?.Settings.BackgroundMode == WallBackgroundMode.Mica)
            RefreshBackdrop();
        if (!ReferenceEquals(previous, customFrame)) _background.ForgetImage(previous);
    }

    internal Task<bool> CommitPreparedMicaWallpaperAsync(CancellationToken token)
    {
        if (!_preparedToShow || !UsesSimulatedMica) return Task.FromResult(true);
        RefreshBackdrop();
        return CommitCoverAsync(token);
    }

    internal void PrepareToShow(bool captureBackdrop)
    {
        if (IsVisible || _document is null) return;
        if (!_preparedToShow) _committedCoverPlacement = null;
        _preparedToShow = true;
        Surface.ImagesActive = true;
        Render();
        if (captureBackdrop && HiddenBackdropRequest() is { } request)
        {
            try
            {
                _captureScale = request.Scale;
                _capture = DesktopBackdropSnapshot.Capture(request.Region, request.Scale);
            }
            catch (Exception ex) when (ex is OutOfMemoryException or COMException or ArgumentException or InvalidOperationException)
            { AppLog.Warn("BackdropSnapshot", $"Secondary capture unavailable: {ex.GetType().Name}"); }
        }
        _backdrop.ResumeSnapshotResidence(visible: true);
        RefreshBackdrop();
    }

    internal DesktopBackdropSnapshot.CaptureRequest? HiddenBackdropRequest() =>
        !_closing && !IsVisible && !_reduced && !_highContrast &&
        _document?.Settings.BackgroundMode == WallBackgroundMode.Acrylic
            ? new(_display.OuterBounds, CurrentScale) : null;

    internal async Task<bool> PrepareSharedBackdropAsync(DesktopBackdropSnapshot.CaptureRequest request,
        DesktopBackdropSnapshot.CapturedFrame frame, CancellationToken token)
    {
        if (token.IsCancellationRequested || !_preparedToShow || HiddenBackdropRequest() != request) return false;
        _active = false;
        _backdrop.SetFocusIntent(active: false);
        if (_backdrop.PrepareHiddenSnapshotRecipe(_dark) is not { } recipe) return false;
        ClearSnapshot();
        _captureScale = request.Scale;
        _capture = frame;
        _sharedCapture = true;
        await StartSnapshotDerivation(frame, recipe, token);

        bool IsCurrent() => !token.IsCancellationRequested && _preparedToShow &&
            HiddenBackdropRequest() == request && ReferenceEquals(_capture, frame) &&
            !_materialReduced && _snapshot is not null && _background.HasOpaqueSnapshotCover;
        // A hidden window can receive its first XAML/composition attachment or
        // bounds update while the cover is committing. Commit the new revision
        // while the same snapshot still covers the same requested display.
        for (var attempt = 0; attempt < 3 && IsCurrent(); attempt++)
        {
            if (await CommitCoverAsync(token) && IsCurrent())
            {
                BackdropTrace.Write($"SharedSummon cover ready id={_display.Id}");
                return true;
            }
        }
        BackdropTrace.Write($"SharedSummon cover unavailable id={_display.Id} requestCurrent={HiddenBackdropRequest() == request} " +
            $"active={_active} materialReduced={_materialReduced} image={_snapshot is not null} opaque={_background.HasOpaqueSnapshotCover}");
        return false;
    }

    internal async Task<bool> CommitPreparedPlacementAsync(bool requireSnapshot, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3 && !token.IsCancellationRequested && _preparedToShow && !_closing; attempt++)
        {
            if (requireSnapshot && !HasPreparedSnapshotCover) return false;
            if (!requireSnapshot && !UsesSimulatedMica || _committedCoverPlacement == (AppWindow.Position, AppWindow.Size))
                return true;
            // Updates received during background preparation can move the wall
            // without changing DPI. Commit the recropped cover while still hidden.
            if (await CommitCoverAsync(token) || !requireSnapshot) return !token.IsCancellationRequested;
        }
        return false;
    }

    private bool HasPreparedSnapshotCover => _sharedCapture && _captureScale == CurrentScale &&
        !_materialReduced && _snapshot is not null && _background.HasOpaqueSnapshotCover;

    internal bool ShowPreparedView(bool requireSnapshot = false)
    {
        if (IsVisible) return true;
        if (_document is null || !_preparedToShow || _closing || requireSnapshot &&
            (!HasPreparedSnapshotCover || _committedCoverPlacement != (AppWindow.Position, AppWindow.Size))) return false;
        AppWindow.Show(activateWindow: false);
        _sidebar.OnWallShown();
        _preparedToShow = false;
        RefreshScale();
        UpdateZOrder();
        RefreshBackdrop();
        if (NeedsSimulatedMica) MicaWallpaperRefreshRequested?.Invoke(true);
        return true;
    }

    internal void FocusView()
    {
        _focusSearchOnActivation = true;
        Activate();
        Win32Api.SetForegroundWindow(_hwnd);
        FocusContent();
    }

    private void FocusContent()
    {
        if (_active && _root.XamlRoot is not null && _focusSearchOnActivation)
        {
            _focusSearchOnActivation = false;
            if (_interactionEnabled && Surface.FocusSearch()) return;
        }
        if (_root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is null)
            _scroll.Focus(FocusState.Programmatic);
    }

    internal void HideView()
    {
        _sidebar.OnWallHidden();
        _focusSearchOnActivation = false;
        if (!IsVisible && !_preparedToShow) return;
        _preparedToShow = false;
        if (IsVisible) AppWindow.Hide();
        if (_document is { } document) _menu.Render(document, active: false);
        _sidebar.Collapse();
        Surface.ImagesActive = false;
        Surface.ClearTransientInteraction();
        ShowResizeHighlight(null);
        _status.Clear();
        _calendarFeedback.Clear();
        ClearUpdateNotice();
        _tileMenuOpen = false;
        _sidebarMenuOpen = false;
        ClearSnapshot();
        _backdrop.ResumeSnapshotResidence(visible: false);
        _background.SetCover(null);
        _background.ReleaseIdleUploadDevice();
        if (_backdrop.UseSimulatedMica) MicaWallpaperRefreshRequested?.Invoke(false);
    }

    internal void CloseView()
    {
        HideView();
        DisposeResources();
        Close();
    }

    internal void AddVisibleMembers(HashSet<string> members, WallMetrics metrics, HashSet<string> animationVisible)
    {
        if (!IsVisible) { Surface.SetWeatherAnimations(null); return; }
        var left = _scroll.HorizontalOffset;
        var right = left + _scroll.ActualWidth;
        var top = _scroll.VerticalOffset;
        var bottom = top + _scroll.ActualHeight;
        Surface.AddVisibleMembers(members, left - metrics.LaneWidth / 2, right + metrics.LaneWidth / 2,
            top - metrics.Pitch, bottom + metrics.Pitch);
        if (Surface.HasWeatherViews)
        {
            var windowAnimations = new HashSet<string>(StringComparer.Ordinal);
            Surface.AddVisibleMembers(windowAnimations, left, right, top, bottom, includeRecent: true);
            Surface.SetWeatherAnimations(windowAnimations);
            animationVisible.UnionWith(windowAnimations);
        }
        else Surface.AddVisibleMembers(animationVisible, left, right, top, bottom, includeRecent: true);
        _menu.AddVisibleMembers(members);
    }

    internal double RasterizationScale => CurrentScale;

    private double CurrentScale
    {
        get
        {
            var dpi = GetDpiForWindow(_hwnd);
            return dpi > 0 ? dpi / 96d : 1;
        }
    }

    private void XamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => RefreshScale();

    private void RefreshScale()
    {
        if (_closing || !AppWindow.IsVisible || _renderScale == CurrentScale) return;
        Render();
        ViewChanged?.Invoke();
    }

    private void Render()
    {
        if (_document is null) return;
        // The HWND is already on the target monitor. XamlRoot can still be
        // unattached when its tile visuals are built for the first show.
        _renderScale = CurrentScale;
        Surface.Render(_document, rasterizationScale: _renderScale);
        Place();
        _menu.Render(_document, active: true);
        RefreshBackdrop();
    }

    private void Place()
    {
        if (_document is null || Surface.Geometry is not { } geometry) return;
        var settings = _document.Settings;
        var screen = _display.OuterBounds;
        var presentationArea = PresentationArea(settings);
        // Keep the first requested DIP size for this view. A smaller work area
        // can clip that size without feeding the clipped dimensions back into it.
        var fixedSize = _fixedWindowSize ??= new Size(
            geometry.WallWidth + WallViewportPolicy.FixedWidth(settings.MenuStart), geometry.WallHeight);
        var scale = CurrentScale;
        ApplyBounds(scale);
        var placedScale = CurrentScale;
        if (placedScale != scale) ApplyBounds(placedScale);
        UpdateZOrder();

        void ApplyBounds(double dpiScale)
        {
            var width = (int)Math.Ceiling(fixedSize.Width * dpiScale);
            var height = (int)Math.Ceiling(fixedSize.Height * dpiScale);
            var placement = WallPresentationGeometry.Anchor(presentationArea,
                width, height, settings.AnchorCorner, settings.FullScreen);
            var rect = new RectInt32(placement.X, placement.Y, placement.Width, placement.Height);
            if (AppWindow.Position != new PointInt32(rect.X, rect.Y) || AppWindow.Size != new SizeInt32(rect.Width, rect.Height))
                AppWindow.MoveAndResize(rect);
            PlaceChrome(rect.Width / dpiScale, rect.Height / dpiScale, settings, geometry, fixedSize.Width);
            _background.SetScreenExtent(screen.Width, screen.Height);
            _background.SetClientBounds(rect);
            UpdateFloatingFrame();
        }
    }

    private WallPresentationBounds PresentationArea(WallSettings settings)
    {
        var screen = _display.OuterBounds;
        var bounds = _taskbarArea ?? _display.WorkArea;
        return WallPresentationGeometry.ResolveArea(new(screen.X, screen.Y, screen.Width, screen.Height),
            new WallPresentationBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height), settings.ActivateTaskbar);
    }

    private void PlaceChrome(double width, double height, WallSettings settings, WallGeometry geometry, double fixedClientWidth)
    {
        var sidebarWidth = Math.Min(WallViewportPolicy.SidebarWidthDip, Math.Max(0, width - 1));
        var menuWidth = settings.MenuStart
            ? Math.Min(WallViewportPolicy.MenuWidthDip, Math.Max(0, width - sidebarWidth - 1)) : 0;
        var fixedWidth = sidebarWidth + menuWidth;
        var right = settings.AnchorCorner is AnchorCorner.TopRight or AnchorCorner.BottomRight;
        var floating = settings.VisualStyle == WallVisualStyle.Win11;
        var inset = floating ? FloatingPanelFrame.WallInset : 0;
        var viewportWidth = Math.Max(1, width - fixedWidth);
        var viewportHeight = height;
        var y = 0d;
        if (settings.FullScreen)
        {
            viewportWidth = Math.Min(viewportWidth, Math.Max(1, fixedClientWidth - fixedWidth));
            viewportHeight = Math.Max(1, height * .9);
            y = height * .05;
        }
        var x = right ? Math.Max(0, width - viewportWidth - fixedWidth) : fixedWidth;
        var region = new Thickness(x, y, 0, 0);
        _scroll.Width = DragOverlay.Width = _feedbackHost.Width = viewportWidth;
        _scroll.Height = DragOverlay.Height = viewportHeight;
        _scroll.Margin = DragOverlay.Margin = _feedbackHost.Margin = region;
        _dragClip.Rect = new Rect(0, 0, viewportWidth, viewportHeight);

        var horizontal = settings.ExpandColumns || geometry.WallWidth > viewportWidth + .01;
        var visibleBottom = Math.Min(viewportHeight, height - y - inset);
        var vertical = Surface.HasContentBelow(visibleBottom + .01);
        var verticalMode = vertical ? ScrollMode.Enabled : ScrollMode.Disabled;
        if (_scroll.VerticalScrollMode != verticalMode)
        {
            _scroll.VerticalScrollMode = verticalMode;
            _scroll.VerticalScrollBarVisibility = vertical ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            if (!vertical) _scroll.ChangeView(null, 0, null, disableAnimation: true);
        }
        _horizontalRail.Place(_scroll, new Rect(x, y, viewportWidth, viewportHeight), horizontal, inset);
        PositionFeedbackHost();
        Surface.SetViewportMinimum(viewportWidth, viewportHeight);

        _sidebarHost.HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _sidebarHost.Margin = new Thickness(inset);
        _sidebarHost.Height = Math.Max(1, height - 2 * inset);
        _sidebar.MaxWidth = Math.Max(WallViewportPolicy.SidebarWidthDip, width - 2 * inset);
        _sidebar.Configure(settings.AnchorCorner, settings.FullScreen);
        _menu.Position(settings.AnchorCorner, menuWidth, floating);
        UpdateResizeZones(settings);
    }

    private void PositionFeedbackHost() =>
        _feedbackHost.Height = _horizontalRail.Visibility == Visibility.Visible
            ? Math.Max(0, _horizontalRail.Margin.Top - _scroll.Margin.Top)
            : _scroll.Height;

    private void UpdateFloatingFrame()
    {
        if (_closing || _document is null) return;
        var size = AppWindow.Size;
        if (size.Width <= 0 || size.Height <= 0) return;
        var scale = CurrentScale;
        FloatingPanelFrame? frame = _document.Settings.VisualStyle == WallVisualStyle.Win11
            ? FloatingPanelFrame.Wall(size.Width, size.Height, scale) : null;
        try
        {
            _background.SetFloatingFrame(frame, drawShadow: !_highContrast);
            if (frame is not null) _outline ??= new(_root);
            _outline?.Apply(frame, scale);
            _nativeBackdropSurface.SetHitFrame(frame);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        { AppLog.Warn("WallBackdrop", $"Secondary frame unavailable: 0x{ex.HResult:X8}"); }
    }

    private void UpdateZOrder()
    {
        if (_closing || _document is not { Settings: var settings } ||
            AppWindow.Presenter is not OverlappedPresenter presenter) return;
        if (_excludeFromFullscreen != settings.ActivateTaskbar)
        {
            TaskbarActivationBackend.PrepareWall(_hwnd, settings.ActivateTaskbar);
            _excludeFromFullscreen = settings.ActivateTaskbar;
        }
        if (presenter.IsAlwaysOnTop != settings.AlwaysOnTop) presenter.IsAlwaysOnTop = settings.AlwaysOnTop;
        if (!settings.ActivateTaskbar || !IsVisible || !settings.AlwaysOnTop) return;
        const int topmostStyle = 8;
        const uint retainGeometry = 0x0013; // SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE
        if (TaskbarActivationBackend.IsCurrentPlacementAnchor(_taskbarAnchor, isPrimary: false) &&
            (Win32Api.GetWindowLongPtrW(_taskbarAnchor.Window, -20).ToInt64() & topmostStyle) != 0)
        {
            Win32Api.SetWindowPos(_hwnd, _taskbarAnchor.Window, 0, 0, 0, 0, retainGeometry);
            if ((Win32Api.GetWindowLongPtrW(_hwnd, -20).ToInt64() & topmostStyle) == 0)
                Win32Api.SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0, retainGeometry);
        }
    }

    private void RefreshBackdrop()
    {
        if (_closing || _document is null) return;
        var settings = _document.Settings;
        UpdateFloatingFrame();
        var reduced = _highContrast || _reduced || _materialReduced;
        var acrylic = settings.BackgroundMode == WallBackgroundMode.Acrylic;
        var custom = settings.BackgroundMode == WallBackgroundMode.Custom;
        var mica = settings.BackgroundMode == WallBackgroundMode.Mica;
        var solid = settings.BackgroundMode == WallBackgroundMode.SolidColor;
        if (_capture is not null && (_captureScale != CurrentScale || !acrylic || reduced)) ClearSnapshot();
        var useSnapshot = acrylic && !reduced && _snapshot is not null && (!_active || _fallback);
        var color = _highContrast ? _colors.GetColorValue(UIColorType.Background)
            : solid ? WallBackdrop.ResolveSolidColor(settings.BackgroundColor) : WallBackdrop.SolidBackgroundColor(_dark);
        var simulatedMica = mica && !reduced && _backdrop.UseSimulatedMica;
        var micaFrame = simulatedMica && _micaWallpaperFrame?.Bounds.Equals(_display.OuterBounds) == true
            ? _micaWallpaperFrame : null;
        var image = useSnapshot ? _snapshot : custom && !reduced ? _customImage : micaFrame?.Image;
        var opacity = reduced || useSnapshot || !mica && !solid && _fallback && _backdrop.NativeMaterialAttached ? 1f
            : (float)WallBackdrop.LinearBackgroundOpacity(settings.BackgroundTransparency);
        _background.SetCover(useSnapshot || custom || solid || _fallback || reduced || simulatedMica
            ? new NativeWallBackground.Cover(color, opacity, image, useSnapshot ? _display.OuterBounds : micaFrame?.Bounds,
                SuppressMaterial: custom || mica || solid) : null);
        _backdrop.Configure(settings, _active, _dark, _snapshot is not null);
        // A staged F already has a resolved recipe. Keep it through the hidden
        // preparation and the handoff to live Acrylic, while allowing policy,
        // theme and display changes to invalidate it through ClearSnapshot.
        var keepSharedSnapshot = _sharedCapture && (_preparedToShow ||
            _snapshot is not null && (!_active || _fallback));
        if (acrylic && !reduced && !keepSharedSnapshot && _capture is { } capture &&
            _backdrop.SnapshotRecipe(_dark) is { } recipe && _snapshotRecipe != recipe)
        {
            ClearSnapshot(keepCapture: true);
            _ = StartSnapshotDerivation(capture, recipe);
        }
    }

    private Task StartSnapshotDerivation(DesktopBackdropSnapshot.CapturedFrame capture, AcrylicSnapshotRecipe recipe,
        CancellationToken token = default)
    {
        _snapshotRecipe = recipe;
        _snapshotRequest = token.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(token) : new();
        var derive = DeriveSnapshotAsync(capture, recipe, _snapshotRequest.Token);
        _trackAppearance(derive);
        return derive;
    }

    private void OnMaterialChanged(bool fallback, bool reduced)
    {
        _fallback = fallback;
        _materialReduced = reduced;
        // The material can notify synchronously from Configure. Settle the new
        // cover after the current system backdrop transition has returned.
        DispatcherQueue.TryEnqueue(() => { if (IsVisible) RefreshBackdrop(); });
    }

    private Task<bool> WaitForCoverAsync() => IsVisible ? CommitCoverAsync(CancellationToken.None) : Task.FromResult(true);

    private async Task<bool> CommitCoverAsync(CancellationToken token)
    {
        var placement = (AppWindow.Position, AppWindow.Size);
        try
        {
            if (!await _background.WaitForCoverCommitAsync(token) || placement != (AppWindow.Position, AppWindow.Size))
                return false;
            if (_preparedToShow) _committedCoverPlacement = placement;
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or OperationCanceledException) { return false; }
    }

    private async Task DeriveSnapshotAsync(DesktopBackdropSnapshot.CapturedFrame capture, AcrylicSnapshotRecipe recipe, CancellationToken token)
    {
        try
        {
            await _snapshotSlot.WaitAsync(token);
            DecodedImageFrame frame;
            try { frame = await Task.Run(() => DesktopBackdropSnapshot.BlurAndTint(capture, recipe, token), token); }
            finally { _snapshotSlot.Release(); }
            if (token.IsCancellationRequested || !(_preparedToShow || IsVisible) || !ReferenceEquals(capture, _capture)) return;
            _snapshot = frame;
            RefreshBackdrop();
            if (_snapshot is not null) DialogAcrylicSnapshotChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is COMException or IOException or ArgumentException or OutOfMemoryException)
        { AppLog.Warn("BackdropSnapshot", $"Secondary snapshot unavailable: {ex.GetType().Name}"); }
    }

    private void ClearSnapshot(bool keepCapture = false)
    {
        _snapshotRequest?.Cancel();
        _snapshotRequest?.Dispose();
        _snapshotRequest = null;
        _snapshotRecipe = null;
        if (!keepCapture)
        {
            _capture = null;
            _sharedCapture = false;
        }
        var previous = _snapshot;
        _snapshot = null;
        _background.ForgetImage(previous);
        if (previous is not null) DialogAcrylicSnapshotChanged?.Invoke();
    }

    private void DisposeResources()
    {
        if (_closing) return;
        _closing = true;
        Surface.DetachCalendarBrowsing();
        if (_xamlRoot is not null) _xamlRoot.Changed -= XamlRootChanged;
        _trackAppearance(_menu.ShutdownAsync());
        ClearSnapshot();
        SystemBackdrop = null;
        _backdrop.ReleaseDetachedMaterials();
        _background.Dispose();
        _outline?.Dispose();
        _nativeBackdropSurface.Dispose();
    }

    [DllImport("user32.dll", ExactSpelling = true)] private static extern uint GetDpiForWindow(IntPtr hwnd);
}
