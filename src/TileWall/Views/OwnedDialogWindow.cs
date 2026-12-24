using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Shell.Interop;
using TileWall.Views.Feedback;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace TileWall.Views;

/// <summary>A content-sized modal window; the wall remains in its anchored viewport.</summary>
internal sealed class OwnedDialogWindow : Window
{
    internal sealed record WallAppearance(WallBackgroundMode Mode, int Transparency, bool Reduced, Color SolidColor,
        DecodedImageFrame? CustomImage, (DecodedImageFrame Image, RectInt32 Bounds, double Scale)? AcrylicSnapshot,
        Func<RectInt32, MicaWallpaper.Frame?> ResolveMicaWallpaper);

    internal bool NeedsSimulatedMica => !_releasing &&
        (_shown && _backdrop?.UseSimulatedMica == true || _confirmation?.Window?.NeedsSimulatedMica == true);

    internal void CollectMicaWallpaperDisplays(HashSet<RectInt32> displays)
    {
        if (_releasing) return;
        if (_shown && _backdrop?.UseSimulatedMica == true && _micaWallpaperDisplay is { } bounds)
            displays.Add(bounds);
        _confirmation?.Window?.CollectMicaWallpaperDisplays(displays);
    }

    private sealed class ResizeOption { }
    // A backdrop keeps WinUI's default opaque window fill out of the gutter.
    // The native background supplies the panel and shadow once the host is ready.
    private sealed class DialogSurfaceBackdrop : SystemBackdrop { }
    private sealed class PrimaryPage(FrameworkElement content)
    {
        internal FrameworkElement Content { get; } = content;
        internal (double Width, double Height) PreferredSize { get; } = (content.Width, content.Height);
        internal Size MinimumSize { get; } = new(content.MinWidth, content.MinHeight);
        internal string? Name { get; set; }
    }
    private sealed class ConfirmationRequest(ContentDialog dialog)
    {
        internal OwnedDialogWindow? Window { get; set; }
        internal CancellationTokenSource Cancellation { get; } = new();
        internal TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Cancel()
        {
            if (Cancellation.IsCancellationRequested) return;
            Cancellation.Cancel();
            // Before ShowAsync, the token prevents a late open. Once shown, Hide
            // lets WinUI finish its open/close transition and detach the dialog.
            if (Window is { _releasing: false } window && ReferenceEquals(window._dialog, dialog))
                dialog.Hide();
        }
    }
    private static readonly ConditionalWeakTable<ContentDialog, ResizeOption> ResizableDialogs = new();
    private static readonly ConditionalWeakTable<ContentDialog, PrimaryPage> PrimaryPages = new();
    internal static void EnableUserResize(ContentDialog dialog) => ResizableDialogs.GetValue(dialog, static _ => new ResizeOption());

    internal static void EnablePageChrome(ContentDialog dialog, FrameworkElement page)
    {
        PrimaryPages.Add(dialog, new PrimaryPage(page));
        if (page is Panel panel) panel.Background ??= Transparent;
    }

    internal static void SetPageName(ContentDialog dialog, string name)
    {
        if (!PrimaryPages.TryGetValue(dialog, out var page)) return;
        page.Name = name;
        if (GetDialogRoot(dialog.XamlRoot) is { } root) root.Host.UpdatePageName(dialog);
    }

    private static readonly SolidColorBrush Transparent = new(Microsoft.UI.Colors.Transparent);
    private static readonly MemberVisual DefaultTileVisual = new();
    private static DialogRoot? GetDialogRoot(XamlRoot? root) =>
        root?.Content is Border { Child: DialogRoot dialogRoot } ? dialogRoot : null;

    internal static SolidColorBrush? PreviewCardBackground(XamlRoot? root) =>
        GetDialogRoot(root)?.Host._previewCardBackground;
    internal Panel PreviewSceneRoot => _backgroundLayer;
    private bool _resizable, _userSized;
    private uint? _resizePointer;
    private int _resizeEdges;
    private RectInt32 _resizeOrigin;
    private readonly Window _owner;
    private readonly Action<bool> _refreshMicaWallpaper;
    private RectInt32? _micaWallpaperDisplay;
    private readonly DialogRoot _root;
    private readonly Border _host = new();
    private readonly FloatingPanelOutline _outline;
    private NativeBackdropSurface? _nativeSurface;
    private NativeWallBackground? _nativeBackground;
    private FloatingPanelFrame? _hitFrame;
    private int _shadowPixels;
    private bool _rounded;
    private readonly Grid _backgroundLayer = new() { IsHitTestVisible = false };
    private readonly SolidColorBrush _solidBackground = new();
    private readonly SolidColorBrush _previewCardBackground = new();
    private readonly CancellationTokenSource _coverCommitLifetime = new();
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ContentDialog? _dialog;
    private CancellationToken _dialogCancellation;
    private ConfirmationRequest? _confirmation;
    private FrameworkElement? _title, _contentPresenter, _card;
    private Grid? _pageFrame;
    private Panel? _layoutRoot;
    private Thickness _stockFrameBorder;
    private string? _stockName;
    private bool _pageChrome;
    private Color? _highContrastBackground;
    private WallAppearance? _wallAppearance;
    private WallBackdrop? _backdrop;
    private (WallBackgroundMode Mode, int Transparency, bool Dark, bool Active, bool SnapshotAvailable)? _backgroundConfiguration;
    private bool _active, _materialFallback = true, _materialReduced, _coverFailed;
    private Task<bool>? _coverCommit;
    private long _coverCommitRevision;
    private Size _resizeContentInset;
    private Size _manualPageSize;
    private (RectInt32 WorkArea, double Scale)? _measureEnvironment;
    private (FrameworkElement Card, Size Minimum)? _pageCard;
    private bool _releasing, _fitQueued, _fitting, _shown, _opened, _disabledOwner;
    private uint? _dragPointer;
    private NativePoint _dragStart;
    private Point _dragOffset;
    private NativePoint _dragPoint;
    private (int Width, int Height) _regionSize;
    private ElementTheme _pendingTheme;
    private ComboBox? _themeWaitCombo;
    private bool _themeQueued;
    private readonly bool _traceInput = Environment.GetEnvironmentVariable("TILEWALL_TRACE_INPUT") == "1";
    internal OwnedDialogWindow(Window owner, Action dismiss, Action<bool> refreshMicaWallpaper)
    {
        _owner = owner;
        _refreshMicaWallpaper = refreshMicaWallpaper;
        _root = new DialogRoot(this) { Background = Transparent };
        _host.Child = _root;
        _outline = new(_root);
        _rounded = VisualStyles.Rounded;
        _root.Children.Add(_backgroundLayer);
        _root.RequestedTheme = owner is OwnedDialogWindow parent ? parent._root.RequestedTheme
            : (owner.Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default;
        _pendingTheme = _root.RequestedTheme;
        UpdateBackground();
        Title = "TileWall";
        Content = _host;
        Activated += OnActivated;
        if (_rounded) SystemBackdrop = new DialogSurfaceBackdrop();
        _root.Loaded += (_, _) =>
        {
            ApplyFrameVisuals(PanelBounds);
            _loaded.TrySetResult();
        };
        _root.LayoutUpdated += (_, _) => QueueFit();
        // The stock card wraps its title in a ScrollViewer, which may handle pointer
        // events before they bubble here. Observe the complete captured gesture route.
        _root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        _root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
        _root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) => EndDrag(e, "release", consumeFinal: true)), true);
        _root.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, e) => EndDrag(e, "cancel")), true);
        _root.PointerExited += (_, _) =>
        {
            if (!_resizable || _resizePointer is not null) return;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (!GetCursorPos(out var cursor) ||
                GetAncestor(WindowFromPoint(cursor), 2) != hwnd ||
                !Win32Api.GetClientRect(hwnd, out var client))
            {
                _root.SetResizeCursor(0);
                return;
            }
            var origin = new NativePoint();
            var scale = Scale;
            if (!ClientToScreen(hwnd, ref origin) || !double.IsFinite(scale) || scale <= 0)
            {
                _root.SetResizeCursor(0);
                return;
            }
            var clientX = cursor.X - origin.X;
            var clientY = cursor.Y - origin.Y;
            var panelWidth = (client.Right - client.Left - 2 * _shadowPixels) / scale;
            var panelHeight = (client.Bottom - client.Top - 2 * _shadowPixels) / scale;
            var dipPoint = new Point((clientX - _shadowPixels) / scale, (clientY - _shadowPixels) / scale);
            if (_rounded && _hitFrame is { } frame && !frame.Contains(clientX, clientY) ||
                dipPoint.X < 0 || dipPoint.Y < 0 || dipPoint.X >= panelWidth || dipPoint.Y >= panelHeight)
            {
                _root.SetResizeCursor(0);
                return;
            }
            _root.SetResizeCursor(ResizeEdgesAt(dipPoint));
        };
        _root.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, e) =>
        {
            // A child relinquishing capture while the root acquires it is expected.
            if (ReferenceEquals(e.OriginalSource, _root)) EndDrag(e, "capture-lost", releaseCapture: false);
        }), true);
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        // Cloaking permits the bootstrap XamlRoot layout without displaying an empty HWND.
        var cloak = 1;
        Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(hwnd, 13, ref cloak, sizeof(int)));
        // GWLP_HWNDPARENT establishes an owned top-level window, not a child HWND.
        Win32Api.SetWindowLongPtrW(hwnd, -8, WinRT.Interop.WindowNative.GetWindowHandle(owner));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            // Keep chrome removal in RemoveNativeFrame; the SDK title-bar teardown
            // can corrupt the Windows 10 heap while disconnecting its UIA providers.
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = owner.AppWindow.Presenter is OverlappedPresenter { IsAlwaysOnTop: true };
        }
        RemoveNativeFrame(hwnd);
        AppWindow.Changed += (_, e) =>
        {
            if (_releasing) return;
            if (e.DidPositionChange || e.DidSizeChange) UpdateBackground();
            if (e.DidPositionChange) QueueFit();
        };
        AppWindow.Closing += (_, e) =>
        {
            if (_releasing) return;
            e.Cancel = true;
            // A close directed to the disabled parent still dismisses only its
            // active confirmation. Ordinary pages keep their draft/discard policy.
            if (_confirmation is { } confirmation) confirmation.Cancel();
            else dismiss();
        };
    }

    internal async Task InitializeAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var work = WorkArea;
        var scale = WindowScale(_owner);
        // Give WinUI a client on the owner's display while the page is still cloaked.
        var width = Math.Min(work.Width, (int)Math.Ceiling(800 * scale));
        var height = Math.Min(work.Height, (int)Math.Ceiling(780 * scale));
        ApplyPanelBounds(CenteredOnOwner(work, width, height), scale);
        // Bootstrap XAML without activating an invisible window or disabling the current
        // foreground owner. Transfer activation only once the fitted card is visible.
        AppWindow.Show(false);
        await _loaded.Task.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        _root.XamlRoot!.Changed += (_, _) => QueueFit();
    }

    internal void ApplyAppearance(ElementTheme theme, WallVisualStyle style, Color? contrastBackground,
        WallAppearance? wallAppearance)
    {
        if (_releasing) return;
        _highContrastBackground = contrastBackground;
        _wallAppearance = wallAppearance;
        ApplyTheme(theme);
        var rounded = style == WallVisualStyle.Win11;
        if (_rounded != rounded)
        {
            var panel = PanelBounds;
            _rounded = rounded;
            if (_backdrop is null) SystemBackdrop = rounded ? new DialogSurfaceBackdrop() : null;
            if (_dialog is { } dialog) ApplyDialogChrome(dialog);
            ApplyPanelBounds(panel, Scale);
        }
        else if (_rounded) ApplyFrameVisuals(PanelBounds);
        UpdateBackground();
        _confirmation?.Window?.ApplyAppearance(theme, style, contrastBackground, wallAppearance);
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_releasing) return;
        var active = args.WindowActivationState != WindowActivationState.Deactivated;
        if (!active) HoverTip.Dismiss(_root);
        if (_active == active) return;
        _active = active;
        // Keep the cover until the current focus revision commits live Acrylic.
        if (_wallAppearance?.Mode == WallBackgroundMode.Acrylic) _materialFallback = true;
        _backdrop?.SetFocusIntent(active);
        UpdateBackground();
        if (active && NeedsSimulatedMica) _refreshMicaWallpaper(true);
    }

    private void UpdateBackground()
    {
        if (_releasing) return;
        var dark = _root.RequestedTheme == ElementTheme.Dark;
        var tile = MemberBackgroundRules.GetColor(DefaultTileVisual, dark);
        var cardColor = _highContrastBackground ?? Color.FromArgb(tile.A, tile.R, tile.G, tile.B);
        var cardOpacity = _highContrastBackground is not null ? 1 : tile.Opacity;
        if (_previewCardBackground.Color != cardColor) _previewCardBackground.Color = cardColor;
        if (_previewCardBackground.Opacity != cardOpacity) _previewCardBackground.Opacity = cardOpacity;
        if (_backdrop is not { } backdrop || _wallAppearance is not { } wall)
        {
            ShowSolidBackground(_highContrastBackground ?? WallBackdrop.SolidBackgroundColor(dark));
            return;
        }

        var panel = PanelBounds;
        var snapshotAvailable = HasAcrylicSnapshot(wall, panel);
        UpdateBackgroundCover(wall, backdrop, dark, panel, snapshotAvailable);
        var configuration = (wall.Mode, wall.Transparency, dark, _active, snapshotAvailable);
        if (_backgroundConfiguration == configuration) return;
        _backgroundConfiguration = configuration;
        backdrop.Configure(wall.Mode, wall.Transparency, _active, dark, snapshotAvailable);
    }

    private void EnableBackdrop()
    {
        if (_backdrop is not null || _wallAppearance is null) return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _nativeSurface ??= new(hwnd);
        var background = _nativeBackground ??= new(hwnd);
        _backdrop = new(DispatcherQueue, OnMaterialChanged, nativeBackground: background)
        {
            HasOpaqueSnapshotCover = () => background.HasOpaqueSnapshotCover,
            WaitForFallbackCommit = WaitForCoverAsync,
            UseSnapshotOnAcrylicFailure = true,
            SimulatedMicaChanged = () =>
            {
                DispatcherQueue.TryEnqueue(UpdateBackground);
                _refreshMicaWallpaper(false);
            },
        };
        ApplyFrameVisuals(PanelBounds);
        UpdateBackground();
        SystemBackdrop = _backdrop;
    }

    private void OnMaterialChanged(bool fallback, bool reduced)
    {
        if (_releasing || _wallAppearance is not { } wall || _backdrop is not { } backdrop) return;
        _materialFallback = fallback;
        _materialReduced = reduced;
        var panel = PanelBounds;
        UpdateBackgroundCover(wall, backdrop, _root.RequestedTheme == ElementTheme.Dark, panel, HasAcrylicSnapshot(wall, panel));
    }

    private void UpdateBackgroundCover(WallAppearance wall, WallBackdrop backdrop, bool dark, RectInt32 panel, bool snapshotAvailable)
    {
        var background = _nativeBackground!;
        var outer = new RectInt32(panel.X - _shadowPixels, panel.Y - _shadowPixels,
            panel.Width + 2 * _shadowPixels, panel.Height + 2 * _shadowPixels);
        var reduced = wall.Reduced || _materialReduced || _highContrastBackground is not null;
        var custom = wall.Mode == WallBackgroundMode.Custom;
        var mica = wall.Mode == WallBackgroundMode.Mica;
        var solid = wall.Mode == WallBackgroundMode.SolidColor;
        var simulatedMica = mica && !reduced && backdrop.UseSimulatedMica;
        var wallpaperDisplay = simulatedMica ? ResolveWallpaperDisplay(panel) : null;
        if (!Nullable.Equals(_micaWallpaperDisplay, wallpaperDisplay))
        {
            _micaWallpaperDisplay = wallpaperDisplay;
            _refreshMicaWallpaper(false);
        }
        var snapshot = snapshotAvailable && !reduced && (!_active || _materialFallback) ? wall.AcrylicSnapshot : null;
        var color = _highContrastBackground ?? (solid ? wall.SolidColor : WallBackdrop.SolidBackgroundColor(dark));
        var opacity = reduced || snapshot is not null || !mica && !solid && _materialFallback && backdrop.NativeMaterialAttached
            ? 1f : (float)WallBackdrop.LinearBackgroundOpacity(wall.Transparency);
        try
        {
            var micaFrame = wallpaperDisplay is { } display && _root.RequestedTheme == _pendingTheme
                ? wall.ResolveMicaWallpaper(display) : null;
            var image = snapshot?.Image ?? (custom && !reduced ? wall.CustomImage : micaFrame?.Image);
            var revision = background.CoverRevision;
            background.SetScreenExtent(outer.Width, outer.Height);
            background.SetClientBounds(outer);
            background.SetCover(custom || solid || reduced || _materialFallback || snapshot is not null || simulatedMica
                ? new NativeWallBackground.Cover(color, opacity, image, snapshot?.Bounds ?? micaFrame?.Bounds,
                    SuppressMaterial: custom || mica || solid) : null);
            _coverFailed = false;
            _backgroundLayer.Background = Transparent;
            if (BackdropTrace.Enabled && revision != background.CoverRevision)
                BackdropTrace.Write($"DialogCover mode={wall.Mode} active={_active} fallback={_materialFallback} reduced={reduced} snapshot={snapshot is not null} mica={simulatedMica} image={image is not null}");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            _coverFailed = true;
            _coverCommit = null;
            ShowSolidBackground(color);
            AppLog.Warn("DialogBackdrop", $"Dialog background unavailable: 0x{ex.HResult:X8}");
        }
    }

    private static RectInt32? ResolveWallpaperDisplay(RectInt32 panel)
    {
        var center = new PointInt32(panel.X + panel.Width / 2, panel.Y + panel.Height / 2);
        var display = DisplayArea.GetFromPoint(center, DisplayAreaFallback.Nearest);
        return display is not null && Contains(display.OuterBounds, panel) ? display.OuterBounds : null;
    }

    private void ShowSolidBackground(Color color)
    {
        if (_solidBackground.Color != color) _solidBackground.Color = color;
        _backgroundLayer.Background = _solidBackground;
    }

    private bool HasAcrylicSnapshot(WallAppearance wall, RectInt32 panel) =>
        wall.Mode == WallBackgroundMode.Acrylic && !wall.Reduced && _highContrastBackground is null &&
        _root.RequestedTheme == _pendingTheme && wall.AcrylicSnapshot is { } frame &&
        frame.Scale == Scale && Contains(frame.Bounds, panel);

    private static bool Contains(RectInt32 bounds, RectInt32 panel) =>
        panel.X >= bounds.X && panel.Y >= bounds.Y && panel.Width > 0 && panel.Height > 0 &&
        (long)panel.X + panel.Width <= (long)bounds.X + bounds.Width &&
        (long)panel.Y + panel.Height <= (long)bounds.Y + bounds.Height;

    private Task<bool> WaitForCoverAsync()
    {
        if (_releasing || !_shown) return Task.FromResult(true);
        if (_coverFailed || _nativeBackground is not { } background) return Task.FromResult(false);
        if (_coverCommit is not null && _coverCommitRevision == background.CoverRevision) return _coverCommit;
        _coverCommitRevision = background.CoverRevision;
        return _coverCommit = CommitCoverAsync(background, _coverCommitLifetime.Token);
    }

    private static async Task<bool> CommitCoverAsync(NativeWallBackground background, CancellationToken token)
    {
        try { return await background.WaitForCoverCommitAsync(token); }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            AppLog.Warn("DialogBackdrop", $"Dialog background commit unavailable: {ex.GetType().Name}");
            return false;
        }
    }

    private void ApplyTheme(ElementTheme theme)
    {
        _pendingTheme = theme;
        if (_releasing || _root.RequestedTheme == theme || _themeQueued) return;
        // A system-theme notification may arrive while a ComboBox popup is open.
        // Change its root only after the popup closes and the selection route unwinds.
        _themeQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ApplyPendingTheme);
    }

    private void ApplyPendingTheme()
    {
        _themeQueued = false;
        if (_releasing) return;
        var open = FindOpenCombo(_root);
        if (open is not null)
        {
            if (ReferenceEquals(_themeWaitCombo, open)) return;
            DetachThemeWait();
            _themeWaitCombo = open;
            open.DropDownClosed += OnThemeDropDownClosed;
            return;
        }
        DetachThemeWait();
        if (_root.RequestedTheme == _pendingTheme) return;
        _root.RequestedTheme = _pendingTheme;
        UpdateBackground();
    }

    private void OnThemeDropDownClosed(object? sender, object args)
    {
        DetachThemeWait();
        ApplyTheme(_pendingTheme);
    }

    private void DetachThemeWait()
    {
        if (_themeWaitCombo is null) return;
        _themeWaitCombo.DropDownClosed -= OnThemeDropDownClosed;
        _themeWaitCombo = null;
    }

    private static ComboBox? FindOpenCombo(DependencyObject parent)
    {
        if (parent is ComboBox { IsDropDownOpen: true } combo) return combo;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindOpenCombo(VisualTreeHelper.GetChild(parent, i)) is { } open) return open;
        return null;
    }

    internal static Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        if (GetDialogRoot(dialog.XamlRoot) is not { } root)
            throw new InvalidOperationException("The dialog requires its owned modal root.");
        return root.Host.ShowDialogAsync(dialog);
    }

    internal static Task<ContentDialogResult> ShowConfirmationAsync(ContentDialog page, ContentDialog confirmation)
    {
        if (GetDialogRoot(page.XamlRoot) is not { } root)
            return Task.FromResult(ContentDialogResult.None);
        return root.Host.ShowConfirmationCoreAsync(page, confirmation);
    }

    internal static void CancelConfirmation(ContentDialog page)
    {
        if (GetDialogRoot(page.XamlRoot)?.Host is { } host && ReferenceEquals(host._dialog, page))
            host._confirmation?.Cancel();
    }

    internal static void RestorePageFocus(ContentDialog page, Control control)
    {
        if (GetDialogRoot(page.XamlRoot)?.Host is not { _releasing: false, _confirmation: null } host ||
            !ReferenceEquals(host._dialog, page) || !control.IsLoaded || !control.IsEnabled ||
            control.Visibility != Visibility.Visible || !ReferenceEquals(control.XamlRoot, page.XamlRoot)) return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(host);
        if (IsWindowEnabled(hwnd) && OwnsForeground(hwnd)) control.Focus(FocusState.Programmatic);
    }

    private async Task<ContentDialogResult> ShowConfirmationCoreAsync(ContentDialog page, ContentDialog confirmation)
    {
        if (_releasing || !_shown || !ReferenceEquals(_dialog, page) || _confirmation is not null)
            return ContentDialogResult.None;

        var focused = FocusManager.GetFocusedElement(_root.XamlRoot) as Control;
        var request = new ConfirmationRequest(confirmation);
        _confirmation = request;
        try
        {
            var window = new OwnedDialogWindow(this, request.Cancel, _refreshMicaWallpaper);
            request.Window = window;
            window.ApplyAppearance(_pendingTheme, _rounded ? WallVisualStyle.Win11 : WallVisualStyle.Win10,
                _highContrastBackground, _wallAppearance);
            var token = request.Cancellation.Token;
            await window.InitializeAsync(token);
            token.ThrowIfCancellationRequested();
            if (_releasing || !ReferenceEquals(_dialog, page)) return ContentDialogResult.None;
            confirmation.XamlRoot = window._root.XamlRoot;
            var result = await window.ShowDialogAsync(confirmation, token);
            return token.IsCancellationRequested ? ContentDialogResult.None : result;
        }
        catch (OperationCanceledException) when (request.Cancellation.IsCancellationRequested)
        {
            return ContentDialogResult.None;
        }
        finally
        {
            try { request.Window?.Release(); }
            finally
            {
                _confirmation = null;
                request.Cancellation.Dispose();
                request.Closed.TrySetResult();
            }
            if (focused is not null) RestorePageFocus(page, focused);
        }
    }

    internal bool FocusConfirmation()
    {
        if (_confirmation is not { } request) return false;
        if (!request.Cancellation.IsCancellationRequested && request.Window is { _shown: true, _releasing: false } window)
        {
            window.Activate();
            Win32Api.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
        }
        // While the child is being fitted, keep activation off the page.
        return true;
    }

    internal static void ReleaseTextFocus(ContentDialog dialog)
    {
        // WinUI's text service can remain active after its page is detached and
        // later query input services during framework shutdown (#11653). Move
        // focus while the text control still belongs to its live XamlRoot.
        if (dialog.XamlRoot is not { } root) return;
        var focused = FocusManager.GetFocusedElement(root);
        var previous = focused?.GetType().Name ?? "none";
        if (focused is TextBox input)
        {
            for (var parent = VisualTreeHelper.GetParent(input); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is not NumberBox number) continue;
                // NumberBox's inner InputBox keeps keyboard edits locally. Its
                // public Text setter runs the control's own parser/validation and
                // synchronously publishes ValueChanged; moving focus alone need
                // not finish that work before the caller's close/save decision.
                var raw = input.Text;
                var oldValue = number.Value;
                number.Text = raw;
                if (AppLog.IsTraceEnabled("OwnedDialogInput"))
                    AppLog.Trace("OwnedDialogInput", $"NumberCommit input={raw} old={oldValue} value={number.Value} text={number.Text}");
                break;
            }
        }
        dialog.IsTabStop = true;
        var moved = dialog.Focus(FocusState.Programmatic);
        if (AppLog.IsTraceEnabled("OwnedDialogInput"))
            AppLog.Trace("OwnedDialogInput", $"CloseFocus previous={previous} moved={moved} current={FocusManager.GetFocusedElement(root)?.GetType().Name ?? "none"}");
    }

    internal static Size ContentBudget(Window owner, bool previewPage = false)
    {
        var scale = WindowScale(owner);
        var work = owner is OwnedDialogWindow host ? host.WorkArea :
            ConstrainToOwnerTaskbar(owner, DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea);
        return previewPage
            ? new Size(Math.Max(1, work.Width / scale - 48), Math.Max(1, work.Height / scale - 60))
            : new Size(Math.Max(400, work.Width / scale - 72), Math.Max(240, work.Height / scale - 180));
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, CancellationToken token = default)
    {
        EnableBackdrop();
        ApplyDialogChrome(dialog);
        dialog.Background = Transparent;
        _dialog = dialog; _dialogCancellation = token;
        _resizable = ResizableDialogs.TryGetValue(dialog, out _); _userSized = false;
        _measureEnvironment = null;
        dialog.HorizontalAlignment = HorizontalAlignment.Left;
        dialog.VerticalAlignment = VerticalAlignment.Top;
        dialog.Opened += OnDialogOpened;
        dialog.Closing += OnDialogClosing;
        var contentChanged = dialog.RegisterPropertyChangedCallback(ContentControl.ContentProperty, (_, _) => UpdatePageChrome());
        _root.Children.Add(dialog);
        try
        {
            UpdatePageChrome();
            token.ThrowIfCancellationRequested();
            // InPlace keeps the stock card and ContentDialog behavior without a popup
            // canvas or dimming background surrounding the independently modal HWND.
            var pending = dialog.ShowAsync(ContentDialogPlacement.InPlace);
            try
            {
                if (token.IsCancellationRequested) dialog.Hide();
                else
                {
                    dialog.ApplyTemplate();
                    RefreshDialogParts(dialog);
                    _root.UpdateLayout();
                    FitToContent();
                }
                return await pending;
            }
            catch when (token.CanBeCanceled && pending.Status == AsyncStatus.Started)
            {
                dialog.Hide();
                await pending;
                throw;
            }
        }
        finally
        {
            if (_confirmation is { } confirmation)
            {
                confirmation.Cancel();
                await confirmation.Closed.Task;
            }
            ReleaseTextFocus(dialog);
            dialog.Opened -= OnDialogOpened;
            HoverTip.TrackWindow(_root, null);
            dialog.Closing -= OnDialogClosing;
            dialog.UnregisterPropertyChangedCallback(ContentControl.ContentProperty, contentChanged);
            if (_pageChrome) SetPageChrome(dialog, false);
            dialog.ClearValue(Control.BackgroundProperty);
            dialog.ClearValue(Control.BorderBrushProperty);
            dialog.ClearValue(ContentDialog.PrimaryButtonStyleProperty);
            _dialog = null; _dialogCancellation = default;
            _title = null; _contentPresenter = null; _card = null; _root.Children.Remove(dialog);
            _pageFrame = null; _layoutRoot = null;
        }
    }

    private void ApplyDialogChrome(ContentDialog dialog)
    {
        dialog.CornerRadius = new CornerRadius(_rounded ? FloatingPanelFrame.CornerRadiusDip : 0);
        if (_rounded)
        {
            dialog.BorderBrush = Transparent;
            dialog.PrimaryButtonStyle = (Style)Application.Current.Resources["TileWallWin11DialogPrimaryButtonStyle"];
        }
        else
        {
            dialog.ClearValue(Control.BorderBrushProperty);
            dialog.ClearValue(ContentDialog.PrimaryButtonStyleProperty);
        }
        ApplyDialogButtonCorners(dialog);
    }

    private Point? ReadHoverPointer()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (!OwnsForeground(hwnd) || !GetCursorPos(out var cursor) || Scale <= 0 ||
            GetAncestor(WindowFromPoint(cursor), 2) != hwnd ||
            GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0) return null;
        var origin = new NativePoint();
        return ClientToScreen(hwnd, ref origin)
            ? new Point((cursor.X - origin.X) / Scale, (cursor.Y - origin.Y) / Scale)
            : null;
    }

    private static void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (!args.Cancel) ReleaseTextFocus(sender);
    }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _opened = true;
        HoverTip.TrackWindow(_root, ReadHoverPointer);
        _root.UpdateLayout();
        RefreshDialogParts(sender);
        FitToContent();
        if (BackdropTrace.Enabled && _pageFrame is { } frame)
        {
            for (DependencyObject? node = frame; node is FrameworkElement element; node = VisualTreeHelper.GetParent(node))
            {
                var brush = element switch { Panel panel => panel.Background, Border border => border.Background,
                    Control control => control.Background, _ => null };
                BackdropTrace.Write($"DialogLayer {element.GetType().Name}/{element.Name} size={element.ActualWidth}x{element.ActualHeight} " +
                    $"fill={(brush is SolidColorBrush solid ? solid.Color.ToString() : brush?.GetType().Name)} shadow={element.Shadow is not null} z={element.Translation.Z:R}");
            }
            if (_wallAppearance is { } wall)
                BackdropTrace.Write($"DialogBackground mode={wall.Mode} transparency={wall.Transparency} fallback={_materialFallback} contrast={_highContrastBackground is not null}");
        }
    }

    private void RefreshDialogParts(ContentDialog sender)
    {
        _title = FindPart(sender, "Title");
        _contentPresenter = FindPart(sender, "Content");
        var card = FindPart(sender, "BackgroundElement");
        if (!ReferenceEquals(card, _card))
        {
            _card = card;
            _measureEnvironment = null;
        }
        _layoutRoot = FindPart(sender, "LayoutRoot") as Panel;
        var frame = _contentPresenter is not null ? VisualTreeHelper.GetParent(_contentPresenter) as Grid : null;
        if (!ReferenceEquals(frame, _pageFrame))
        {
            _pageFrame = frame;
            _stockFrameBorder = frame?.BorderThickness ?? default;
        }
        ApplyDialogButtonCorners(sender);
        ApplyPageTemplateParts();
    }

    private void ApplyDialogButtonCorners(ContentDialog dialog)
    {
        // WinUI's default-button state can assign AccentButtonStyle to any action.
        // Keep that state and the stock command behavior while using our corners.
        foreach (var part in new[] { "PrimaryButton", "SecondaryButton", "CloseButton" })
        {
            if (FindPart(dialog, part) is not Button button) continue;
            if (_rounded) button.CornerRadius = new CornerRadius(4);
            else button.ClearValue(Control.CornerRadiusProperty);
        }
    }

    private void UpdatePageChrome()
    {
        if (_dialog is not { } dialog) return;
        HoverTip.Dismiss(_root);
        var enabled = PrimaryPages.TryGetValue(dialog, out var page) && ReferenceEquals(dialog.Content, page.Content);
        if (_pageChrome != enabled) SetPageChrome(dialog, enabled);
    }

    private void SetPageChrome(ContentDialog dialog, bool enabled)
    {
        _pageChrome = enabled;
        if (enabled)
        {
            _stockName = AutomationProperties.GetName(dialog);
            dialog.Title = null;
            UpdatePageName(dialog);
        }
        else
        {
            if (string.IsNullOrEmpty(_stockName)) dialog.ClearValue(AutomationProperties.NameProperty);
            else AutomationProperties.SetName(dialog, _stockName);
        }
        ApplyPageTemplateParts();
        _measureEnvironment = null;
        if (!enabled) RestoreStockCard(dialog);
        _root.InvalidateMeasure();
        QueueFit();
    }

    private void UpdatePageName(ContentDialog dialog)
    {
        if (_pageChrome && ReferenceEquals(_dialog, dialog) && PrimaryPages.TryGetValue(dialog, out var page) &&
            page.Name is { } name)
            AutomationProperties.SetName(dialog, name);
    }

    private void ApplyPageTemplateParts()
    {
        // Pages and confirmation cards expose the same app-owned backdrop.
        if (_layoutRoot is { } layout) layout.Background = Transparent;
        if (_card is { } card) card.Shadow = null;
        if (_pageFrame is not { } frame) return;
        frame.Background = Transparent;
        frame.BorderThickness = _pageChrome ? new Thickness(0) : _stockFrameBorder;
    }

    private static void RemoveNativeFrame(IntPtr hwnd)
    {
        const long frameStyles = 0x00C00000L | 0x00040000L; // WS_CAPTION | WS_THICKFRAME
        var style = Win32Api.GetWindowLongPtrW(hwnd, -16).ToInt64();
        Win32Api.SetWindowLongPtrW(hwnd, -16, new IntPtr(style & ~frameStyles));
        // Keep the owned dialog out of the taskbar and Alt+Tab before its first Show.
        const long appWindowStyle = 0x00040000L, toolWindowStyle = 0x00000080L; // WS_EX_APPWINDOW, WS_EX_TOOLWINDOW
        var extendedStyle = Win32Api.GetWindowLongPtrW(hwnd, -20).ToInt64(); // GWL_EXSTYLE
        Win32Api.SetWindowLongPtrW(hwnd, -20, new IntPtr((extendedStyle & ~appWindowStyle) | toolWindowStyle));
        Win32Api.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0020 | 0x0001 | 0x0002 | 0x0004 | 0x0010);
        // Suppress DWM's independent frame; the app draws its own square dialog border.
        uint border = 0xFFFFFFFE, corner = 1;
        Win32Api.DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(uint));
        Win32Api.DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(uint));
    }

    private RectInt32 WorkArea => ConstrainToOwnerTaskbar(_owner, DisplayArea.GetFromWindowId(
        _shown ? AppWindow.Id : _owner.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea);

    private static RectInt32 ConstrainToOwnerTaskbar(Window owner, RectInt32 work) => owner switch
    {
        MainWindow wall => wall.ConstrainDialogWorkArea(work),
        SecondaryWallWindow wall => wall.ConstrainDialogWorkArea(work),
        OwnedDialogWindow parent => ConstrainToOwnerTaskbar(parent._owner, work),
        _ => work,
    };

    private RectInt32 CenteredOnOwner(RectInt32 work, int width, int height)
    {
        var position = _owner.AppWindow.Position;
        var size = _owner.AppWindow.Size;
        var anchor = _owner is OwnedDialogWindow parent ? parent.PanelBounds
            : new RectInt32(position.X, position.Y, size.Width, size.Height);
        var x = Math.Clamp(anchor.X + (anchor.Width - width) / 2, work.X, work.X + work.Width - width);
        var y = Math.Clamp(anchor.Y + (anchor.Height - height) / 2, work.Y, work.Y + work.Height - height);
        return new RectInt32(x, y, width, height);
    }

    internal void RefreshPlacementBounds()
    {
        QueueFit();
        _confirmation?.Window?.RefreshPlacementBounds();
    }

    private double Scale => _root.XamlRoot?.RasterizationScale ?? WindowScale(this);

    private static double WindowScale(Window window)
    {
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
        return (dpi == 0 ? 96 : dpi) / 96d;
    }

    private void QueueFit()
    {
        if (_releasing || _dialog is null || _fitQueued || _fitting) return;
        _fitQueued = true;
        DispatcherQueue.TryEnqueue(() => { _fitQueued = false; FitToContent(); });
    }

    private void FitToContent()
    {
        if (_releasing || _dialog is null || _fitting || _dialogCancellation.IsCancellationRequested) return;
        if (_resizePointer is not null) return;
        _fitting = true;
        try
        {
            var work = WorkArea;
            var scale = Scale;
            var viewport = new Size(work.Width / scale, work.Height / scale);
            var manual = IsManualPage ? new Size(Math.Min(_manualPageSize.Width, viewport.Width),
                Math.Min(_manualPageSize.Height, viewport.Height)) : (Size?)null;
            if (_measureEnvironment is not { } environment || !environment.WorkArea.Equals(work) || environment.Scale != scale)
            {
                _measureEnvironment = (work, scale);
                ApplyPageViewport(viewport, manual);
                _root.InvalidateMeasure();
                _root.UpdateLayout();
            }
            var desired = manual ?? _dialog.DesiredSize;
            if (desired.Width <= 0 || desired.Height <= 0) return;
            var width = Math.Clamp((int)Math.Ceiling(desired.Width * scale), 1, work.Width);
            var height = Math.Clamp((int)Math.Ceiling(desired.Height * scale), 1, work.Height);
            var position = PanelBounds;
            var bounds = _dragPointer is not null ? DraggedPanel(_dragPoint, width, height, scale)
                : _shown ? new RectInt32(Math.Clamp(position.X, work.X, work.X + work.Width - width),
                    Math.Clamp(position.Y, work.Y, work.Y + work.Height - height), width, height)
                : CenteredOnOwner(work, width, height);
            var resized = ApplyPanelBounds(bounds, scale);
            var opening = !_shown && _opened;
            if (opening || _rounded && resized)
            {
                _root.UpdateLayout();
                if (_rounded) ApplyFrameVisuals(PanelBounds);
            }
            if (opening && !_dialogCancellation.IsCancellationRequested)
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                var owner = WinRT.Interop.WindowNative.GetWindowHandle(_owner);
                var activate = _owner is not OwnedDialogWindow || OwnsForeground(owner);
                var cloak = 0;
                Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(hwnd, 13, ref cloak, sizeof(int)));
                _shown = true;
                if (NeedsSimulatedMica) _refreshMicaWallpaper(true);
                if (activate)
                {
                    Activate();
                    Win32Api.SetForegroundWindow(hwnd);
                }
                if (IsWindowEnabled(owner))
                {
                    _disabledOwner = true;
                    Win32Api.EnableWindow(owner, false);
                }
                // Initial Opened handlers ran while cloaked. Reapply their selected XAML
                // focus after native activation so text input reaches the intended control.
                if (activate && FocusManager.GetFocusedElement(_root.XamlRoot) is Control focused)
                    focused.Focus(FocusState.Programmatic);
            }
        }
        finally { _fitting = false; }
    }

    private bool IsManualPage => _userSized && _pageChrome;

    private void ApplyPageViewport(Size viewport, Size? manual)
    {
        if (!_pageChrome || _dialog is not { } dialog || !PrimaryPages.TryGetValue(dialog, out var page)) return;
        // The page sits inside the stock card's 24-DIP padding and empty title margin.
        var inset = manual.HasValue ? _resizeContentInset : new Size(50, 62);
        var size = manual ?? viewport;
        var width = Math.Max(1, size.Width - inset.Width);
        var height = Math.Max(1, size.Height - inset.Height);
        var content = page.Content;
        var minWidth = Math.Min(page.MinimumSize.Width, width);
        var minHeight = Math.Min(page.MinimumSize.Height, height);
        if (content.MinWidth != minWidth) content.MinWidth = minWidth;
        if (content.MinHeight != minHeight) content.MinHeight = minHeight;
        if (content.MaxWidth != width) content.MaxWidth = width;
        if (content.MaxHeight != height) content.MaxHeight = height;
        var contentWidth = manual.HasValue ? width : Math.Min(page.PreferredSize.Width, width);
        var contentHeight = manual.HasValue ? height : Math.Min(page.PreferredSize.Height, height);
        if (!content.Width.Equals(contentWidth)) content.Width = contentWidth;
        if (!content.Height.Equals(contentHeight)) content.Height = contentHeight;

        if (manual.HasValue)
        {
            if (dialog.Width != size.Width) dialog.Width = size.Width;
            if (dialog.Height != size.Height) dialog.Height = size.Height;
        }
        if (_card is not { } card) return;
        if (_pageCard is not { } stock || !ReferenceEquals(stock.Card, card))
        {
            stock = (card, new Size(card.MinWidth, card.MinHeight));
            _pageCard = stock;
        }
        card.MinWidth = Math.Min(stock.Minimum.Width, size.Width);
        card.MinHeight = Math.Min(stock.Minimum.Height, size.Height);
        card.MaxWidth = size.Width;
        card.MaxHeight = size.Height;
        if (manual.HasValue)
        {
            card.HorizontalAlignment = HorizontalAlignment.Left;
            card.VerticalAlignment = VerticalAlignment.Top;
            if (card.Width != size.Width) card.Width = size.Width;
            if (card.Height != size.Height) card.Height = size.Height;
        }
    }

    private void RestoreStockCard(ContentDialog dialog)
    {
        if (_userSized) dialog.Width = dialog.Height = double.NaN;
        if (_pageCard is not { } stock) return;
        _pageCard = null;
        var card = stock.Card;
        card.ClearValue(FrameworkElement.MinWidthProperty);
        card.ClearValue(FrameworkElement.MinHeightProperty);
        card.ClearValue(FrameworkElement.MaxWidthProperty);
        card.ClearValue(FrameworkElement.MaxHeightProperty);
        if (!_userSized) return;
        card.Width = card.Height = double.NaN;
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
    }

    private RectInt32 PanelBounds
    {
        get
        {
            var position = AppWindow.Position;
            var size = AppWindow.Size;
            return new(position.X + _shadowPixels, position.Y + _shadowPixels,
                Math.Max(1, size.Width - 2 * _shadowPixels), Math.Max(1, size.Height - 2 * _shadowPixels));
        }
    }

    private bool ApplyPanelBounds(RectInt32 panel, double scale)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _shadowPixels = _rounded ? FloatingPanelFrame.Pixels(FloatingPanelFrame.DialogShadowInset, scale) : 0;
        _host.Padding = new Thickness(_shadowPixels / scale);
        if (_rounded && _regionSize != default && SetWindowRgn(hwnd, IntPtr.Zero, true) != 0) _regionSize = default;
        var outer = new RectInt32(panel.X - _shadowPixels, panel.Y - _shadowPixels,
            panel.Width + 2 * _shadowPixels, panel.Height + 2 * _shadowPixels);
        var position = AppWindow.Position;
        var size = AppWindow.Size;
        var resized = size.Width != outer.Width || size.Height != outer.Height;
        if (position.X != outer.X || position.Y != outer.Y || resized)
            AppWindow.MoveAndResize(outer);
        if (!_rounded) ApplySquareRegion(hwnd, panel.Width, panel.Height);
        ApplyFrameVisuals(panel, scale);
        if (_backdrop is not null) UpdateBackground();
        return resized;
    }

    private void ApplyFrameVisuals(RectInt32 panel, double? rasterizationScale = null)
    {
        var scale = rasterizationScale ?? Scale;
        try
        {
            if (_rounded)
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                _nativeSurface ??= new(hwnd);
                _nativeBackground ??= new(hwnd);
                _nativeBackground.SetScreenExtent(panel.Width + 2 * _shadowPixels, panel.Height + 2 * _shadowPixels);
                var frame = FloatingPanelFrame.Create(_shadowPixels, _shadowPixels, panel.Width, panel.Height, scale);
                _nativeBackground.SetFloatingFrame(frame, drawShadow: _highContrastBackground is null, dialog: true);
                _outline.Apply(FloatingPanelFrame.Create(0, 0, panel.Width, panel.Height, scale), scale);
                _nativeSurface.SetHitFrame(frame);
                _hitFrame = frame;
            }
            else
            {
                _nativeBackground?.SetFloatingFrame(null, drawShadow: false, dialog: true);
                _outline.Apply(null, scale);
                _nativeSurface?.SetHitFrame(null);
                _hitFrame = null;
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        { AppLog.Warn("DialogBackdrop", $"Dialog frame unavailable: 0x{ex.HResult:X8}"); }
    }

    private void ApplySquareRegion(IntPtr hwnd, int width, int height)
    {
        if (_regionSize == (width, height)) return;
        var region = Win32Api.CreateRectRgn(0, 0, width, height);
        if (region == IntPtr.Zero) return;
        if (SetWindowRgn(hwnd, region, true) == 0)
            Win32Api.DeleteObject(region);
        else _regionSize = (width, height);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointer is not null || _resizePointer is not null)
        {
            if (_root.PointerCaptures is { Count: > 0 }) return;
            _dragPointer = _resizePointer = null;
            _root.SetResizeCursor(0);
        }
        var point = e.GetCurrentPoint(_root);
        if (_resizable && _pageChrome && point.Properties.IsLeftButtonPressed)
        {
            var edges = ResizeEdgesAt(point.Position);
            if (edges != 0 && TryGetScreenPoint(point.Position, out var pressedAt))
            {
                var origin = PanelBounds;
                if (!_root.CapturePointer(e.Pointer))
                {
                    TraceDrag("begin-capture-rejected", e.Pointer.PointerId, "resize", edges, pressedAt);
                    return;
                }
                _dragStart = pressedAt;
                _resizePointer = e.Pointer.PointerId; _resizeEdges = edges;
                _root.SetResizeCursor(edges);
                _resizeOrigin = origin;
                // Preserve the stock card's padding/border while giving star columns
                // a finite content width. Auto width collapses the editor's preview.
                if (!_userSized && _dialog?.Content is FrameworkElement content)
                    _resizeContentInset = new Size(
                        Math.Max(0, origin.Width / Scale - content.ActualWidth),
                        Math.Max(0, origin.Height / Scale - content.ActualHeight));
                TraceDrag("begin", e.Pointer.PointerId, "resize", edges, pressedAt);
                e.Handled = true; return;
            }
        }
        if (!point.Properties.IsLeftButtonPressed ||
            !(_pageChrome ? IsBlankPageHit(e) : IsTitleBand(point.Position)) ||
            !TryGetScreenPoint(point.Position, out var pressedAtForMove)) return;
        var dragOrigin = PanelBounds;
        if (!_root.CapturePointer(e.Pointer))
        {
            TraceDrag("begin-capture-rejected", e.Pointer.PointerId, "move", 0, pressedAtForMove);
            return;
        }
        _dragStart = pressedAtForMove;
        _dragPointer = e.Pointer.PointerId;
        _dragPoint = pressedAtForMove;
        _dragOffset = new Point((pressedAtForMove.X - dragOrigin.X) / Scale, (pressedAtForMove.Y - dragOrigin.Y) / Scale);
        TraceDrag("begin", e.Pointer.PointerId, "move", 0, pressedAtForMove);
        e.Handled = true;
    }

    private bool IsTitleBand(Point point)
    {
        if (_title is null) return false;
        var titleTop = _title.TransformToVisual(_root).TransformPoint(new Point());
        var titleBottom = titleTop.Y + _title.ActualHeight + _title.Margin.Bottom;
        if (_contentPresenter is not null)
            titleBottom = Math.Min(titleBottom, _contentPresenter.TransformToVisual(_root).TransformPoint(new Point()).Y);
        return point.Y >= 0 && point.Y < titleBottom;
    }

    private bool IsBlankPageHit(PointerRoutedEventArgs e)
    {
        if (_dialog is not { } dialog || e.OriginalSource is not DependencyObject source) return false;
        var mouse = e.Pointer.PointerDeviceType == PointerDeviceType.Mouse;
        for (DependencyObject? element = source; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (ReferenceEquals(element, dialog) || ReferenceEquals(element, _root))
            {
                // WinUI can route a press on a disabled control to its container.
                // Check the arranged controls too, bounded by their parent viewports.
                return !HasControlAt(dialog, e.GetCurrentPoint(_root).Position, mouse);
            }
            if (element is Control control && IsDragControl(control, mouse) ||
                element is TextBlock { IsTextSelectionEnabled: true } or ClockMemberView) return false;
            if (element is MemberEditorPreview editor && editor.OwnsPointer(e.GetCurrentPoint(editor).Position)) return false;
        }
        return false;
    }

    private bool HasControlAt(DependencyObject parent, Point point, bool mouse)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            if (VisualTreeHelper.GetChild(parent, index) is not FrameworkElement element ||
                element.Visibility != Visibility.Visible || !element.IsHitTestVisible) continue;
            var local = _root.TransformToVisual(element).TransformPoint(point);
            if (local.X < 0 || local.Y < 0 || local.X >= element.ActualWidth || local.Y >= element.ActualHeight) continue;
            if (element is Control control && IsDragControl(control, mouse) || HasControlAt(element, point, mouse)) return true;
        }
        return false;
    }

    // Scrollbars and their buttons are controls in their own right. A mouse
    // press in the scroller's empty area can move the window; touch can still pan.
    private static bool IsDragControl(Control control, bool mouse) => control.GetType() != typeof(ContentControl) &&
        !(mouse && control is ScrollViewer);

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_resizePointer == e.Pointer.PointerId || _dragPointer == e.Pointer.PointerId)
        {
            var point = e.GetCurrentPoint(_root);
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)
            {
                EndDrag(e, "button-up");
                return;
            }
            // Mouse events may have been queued before the last HWND move. Their
            // local coordinates must never be added to the new window origin.
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
            {
                if (GetCursorPos(out var cursor)) ApplyDragPoint(cursor);
            }
            else if (TryGetScreenPoint(point.Position, out var cursor)) ApplyDragPoint(cursor);
            e.Handled = true;
            return;
        }
        if (_resizable && _pageChrome)
            _root.SetResizeCursor(ResizeEdgesAt(e.GetCurrentPoint(_root).Position));
    }

    private int ResizeEdgesAt(Point point)
    {
        // HWND geometry changes before XAML finishes its next layout. Never offer
        // a resize cursor outside the current client area (over the disabled wall).
        if (!Win32Api.GetClientRect(WinRT.Interop.WindowNative.GetWindowHandle(this), out var client)) return 0;
        var scale = Scale;
        if (!double.IsFinite(scale) || scale <= 0) return 0;
        var width = (client.Right - client.Left - 2 * _shadowPixels) / scale;
        var height = (client.Bottom - client.Top - 2 * _shadowPixels) / scale;
        if (point.X < 0 || point.Y < 0 || point.X >= width || point.Y >= height) return 0;
        if (_rounded && _hitFrame is { } frame)
        {
            var px = (int)Math.Floor(_shadowPixels + point.X * scale);
            var py = (int)Math.Floor(_shadowPixels + point.Y * scale);
            if (!frame.Contains(px, py)) return 0;
        }
        const double edge = 7;
        return (point.X < edge ? 1 : point.X >= width - edge ? 2 : 0) |
            (point.Y < edge ? 4 : point.Y >= height - edge ? 8 : 0);
    }

    private void ApplyDragPoint(NativePoint cursor)
    {
        if (_resizePointer is not null)
        {
            var dx = cursor.X - _dragStart.X; var dy = cursor.Y - _dragStart.Y;
            var workArea = WorkArea; var r = _resizeOrigin;
            var left = r.X + ((_resizeEdges & 1) != 0 ? dx : 0); var top = r.Y + ((_resizeEdges & 4) != 0 ? dy : 0);
            var right = r.X + r.Width + ((_resizeEdges & 2) != 0 ? dx : 0); var bottom = r.Y + r.Height + ((_resizeEdges & 8) != 0 ? dy : 0);
            var contentMinimum = _dialog?.Content is FrameworkElement page ? page.MinWidth + _resizeContentInset.Width : 0;
            var minWidth = (int)Math.Ceiling(Math.Max(480, contentMinimum) * Scale); var minHeight = (int)(320 * Scale);
            if (right - left < minWidth) { if ((_resizeEdges & 1) != 0) left = right - minWidth; else right = left + minWidth; }
            if (bottom - top < minHeight) { if ((_resizeEdges & 4) != 0) top = bottom - minHeight; else bottom = top + minHeight; }
            left = Math.Max(workArea.X, left); top = Math.Max(workArea.Y, top);
            right = Math.Min(workArea.X + workArea.Width, right); bottom = Math.Min(workArea.Y + workArea.Height, bottom);
            var resizedWidth = right - left;
            var resizedHeight = bottom - top;
            if (resizedWidth <= 0 || resizedHeight <= 0) return;
            _userSized = true;
            _manualPageSize = new Size(resizedWidth / Scale, resizedHeight / Scale);
            _fitting = true;
            try
            {
                ApplyPageViewport(new Size(workArea.Width / Scale, workArea.Height / Scale), _manualPageSize);
                ApplyPanelBounds(new(left, top, resizedWidth, resizedHeight), Scale);
                _root.InvalidateMeasure();
            }
            finally { _fitting = false; }
            return;
        }
        if (_dragPointer is null) return;
        _dragPoint = cursor;
        var size = PanelBounds;
        var bounds = DraggedPanel(cursor, size.Width, size.Height, Scale);
        if (bounds.X != size.X || bounds.Y != size.Y)
            AppWindow.Move(new PointInt32(bounds.X - _shadowPixels, bounds.Y - _shadowPixels));
    }

    private RectInt32 DraggedPanel(NativePoint cursor, int width, int height, double scale) => new(
        cursor.X - (int)Math.Round(_dragOffset.X * scale), cursor.Y - (int)Math.Round(_dragOffset.Y * scale), width, height);

    private void EndDrag(PointerRoutedEventArgs e, string reason, bool consumeFinal = false, bool releaseCapture = true)
    {
        if (_resizePointer != e.Pointer.PointerId && _dragPointer != e.Pointer.PointerId) return;
        var kind = _resizePointer is not null ? "resize" : "move";
        var edges = _resizePointer is not null ? _resizeEdges : 0;
        NativePoint? finalPoint = null;
        try
        {
            // Freeze the release event before applying its rectangle or relinquishing
            // capture. Cancel/loss never substitutes the current cursor for that event.
            var haveReleasePoint = e.Pointer.PointerDeviceType == PointerDeviceType.Mouse
                ? GetCursorPos(out var releasedAt)
                : TryGetScreenPoint(e.GetCurrentPoint(_root).Position, out releasedAt);
            if (consumeFinal && haveReleasePoint)
            {
                finalPoint = releasedAt;
                ApplyDragPoint(releasedAt);
            }
        }
        finally
        {
            _resizePointer = null;
            _dragPointer = null;
            if (releaseCapture) _root.ReleasePointerCapture(e.Pointer);
            // PointerExited can occur during capture, with no second exit after
            // release. End the cursor lifetime with the gesture, not the next move.
            _root.SetResizeCursor(0);
            TraceDrag(reason, e.Pointer.PointerId, kind, edges, finalPoint);
            QueueFit();
        }
        e.Handled = true;
    }

    private bool TryGetScreenPoint(Point rootPoint, out NativePoint screenPoint)
    {
        screenPoint = default;
        var scale = Scale;
        if (!double.IsFinite(scale) || scale <= 0 || !double.IsFinite(rootPoint.X) || !double.IsFinite(rootPoint.Y)) return false;
        // The page's DIP origin follows the panel inset inside this HWND.
        var origin = new NativePoint();
        if (!ClientToScreen(WinRT.Interop.WindowNative.GetWindowHandle(this), ref origin)) return false;
        screenPoint = new NativePoint
        {
            X = origin.X + _shadowPixels + (int)Math.Round(rootPoint.X * scale),
            Y = origin.Y + _shadowPixels + (int)Math.Round(rootPoint.Y * scale),
        };
        return true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", ExactSpelling = true)] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern short GetAsyncKeyState(int key);

    private static IntPtr ForegroundRoot()
    {
        var foreground = GetForegroundWindow();
        return foreground == IntPtr.Zero ? foreground : GetAncestor(foreground, 2); // GA_ROOT
    }

    private static bool OwnsForeground(IntPtr hwnd) => hwnd != IntPtr.Zero && ForegroundRoot() == hwnd;

    private void TraceDrag(string phase, uint pointer, string kind, int edges, NativePoint? point)
    {
        if (!_traceInput && !AppLog.IsTraceEnabled("OwnedDialogInput")) return;
        try
        {
            var position = AppWindow.Position;
            var size = AppWindow.Size;
            AppLog.Trace("OwnedDialogInput", $"{phase} pointer={pointer} kind={kind} edges={edges} " +
                $"point={(point is { } p ? $"{p.X},{p.Y}" : "none")} start={_dragStart.X},{_dragStart.Y} " +
                $"rect={position.X},{position.Y},{size.Width},{size.Height} root={_root.ActualWidth},{_root.ActualHeight} scale={Scale}");
        }
        catch (Exception) { /* Optional diagnostics cannot interrupt capture cleanup. */ }
    }

    private static FrameworkElement? FindPart(DependencyObject parent, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement element && element.Name == name) return element;
            if (FindPart(child, name) is { } found) return found;
        }
        return null;
    }

    internal void Release()
    {
        if (_releasing) return;
        _releasing = true;
        if (_backdrop?.UseSimulatedMica == true) _refreshMicaWallpaper(false);
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var owner = WinRT.Interop.WindowNative.GetWindowHandle(_owner);
        var nested = _owner is OwnedDialogWindow;
        var foreground = ForegroundRoot();
        var restoreOwner = _disabledOwner && (!nested || foreground == hwnd || foreground == owner);
        try
        {
            Activated -= OnActivated;
            _coverCommitLifetime.Cancel();
            _root.SetResizeCursor(0);
            DetachThemeWait();
            _outline.Dispose();
            if (_backdrop is { } backdrop)
            {
                SystemBackdrop = null;
                backdrop.ReleaseDetachedMaterials();
            }
            _nativeBackground?.Dispose();
            _nativeSurface?.Dispose();
        }
        finally
        {
            _coverCommitLifetime.Dispose();
            if (_disabledOwner)
            {
                _disabledOwner = false;
                Win32Api.EnableWindow(owner, true);
            }
            Close();
            foreground = ForegroundRoot();
            if (restoreOwner && (!nested || foreground == IntPtr.Zero || foreground == hwnd || foreground == owner) &&
                _owner.AppWindow.IsVisible && IsWindowEnabled(owner)) _owner.Activate();
        }
    }

    /// <summary>Measure at the screen budget so a small host cannot lock out larger pages.</summary>
    private sealed class DialogRoot(OwnedDialogWindow host) : Panel
    {
        internal OwnedDialogWindow Host => host;
        private int _cursorEdges;
        internal void SetResizeCursor(int edges)
        {
            if (_cursorEdges == edges) return;
            _cursorEdges = edges;
            var previous = ProtectedCursor;
            ProtectedCursor = edges switch
            {
                1 or 2 => InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast),
                4 or 8 => InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth),
                5 or 10 => InputSystemCursor.Create(InputSystemCursorShape.SizeNorthwestSoutheast),
                6 or 9 => InputSystemCursor.Create(InputSystemCursorShape.SizeNortheastSouthwest),
                _ => null,
            };
            previous?.Dispose();
            // A disabled owner does not refresh the cursor when capture ends
            // outside this HWND. Reset that stale resize cursor explicitly.
            if (edges == 0) SetCursor(LoadCursorW(IntPtr.Zero, new IntPtr(32512)));
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var work = host.WorkArea;
            var budget = new Size(work.Width / host.Scale, work.Height / host.Scale);
            var desired = new Size();
            foreach (var child in Children)
            {
                if (ReferenceEquals(child, host._backgroundLayer) ||
                    ReferenceEquals(child, host._outline.Stroke)) continue;
                child.Measure(host.IsManualPage ? availableSize : budget);
                desired = child.DesiredSize;
            }
            host._backgroundLayer.Measure(availableSize);
            host._outline.Stroke?.Measure(availableSize);
            return new Size(Math.Min(availableSize.Width, desired.Width), Math.Min(availableSize.Height, desired.Height));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (var child in Children)
                child.Arrange(new Rect(new Point(), host.IsManualPage || ReferenceEquals(child, host._backgroundLayer) ||
                    ReferenceEquals(child, host._outline.Stroke)
                    ? finalSize : child.DesiredSize));
            return finalSize;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr name);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
