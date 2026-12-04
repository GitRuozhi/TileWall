using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Markup;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Shell.Interop;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace TileWall.Views;

/// <summary>A content-sized modal window; the wall remains in its anchored viewport.</summary>
internal sealed class OwnedDialogWindow : Window
{
    internal sealed record WallAppearance(WallBackgroundMode Mode, int Transparency, bool Reduced,
        DecodedImageFrame? CustomImage, (DecodedImageFrame Image, RectInt32 Bounds)? AcrylicSnapshot);

    private sealed class ResizeOption { }
    // A backdrop keeps WinUI's default opaque window fill out of the gutter.
    // The dialog itself supplies the frosted panel and native shadow.
    private sealed class DialogSurfaceBackdrop : SystemBackdrop { }
    private sealed class PrimaryPage(FrameworkElement content, bool inlineToolTips)
    {
        internal FrameworkElement Content { get; } = content;
        internal bool InlineToolTips { get; } = inlineToolTips;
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

    internal static void EnablePageChrome(ContentDialog dialog, FrameworkElement page, bool inlineToolTips = false)
    {
        PrimaryPages.Add(dialog, new PrimaryPage(page, inlineToolTips));
        if (page is Panel panel) panel.Background ??= Transparent;
    }

    internal static OwnedDialogWindow? InlineToolTipsFor(XamlRoot? root)
    {
        if (GetDialogRoot(root) is { } element && element.Host._dialog is { } dialog &&
            PrimaryPages.TryGetValue(dialog, out var page) && page.InlineToolTips &&
            ReferenceEquals(dialog.Content, page.Content)) return element.Host;
        return null;
    }

    internal void ShowControlTip(FrameworkElement owner, string text)
    {
        const double inset = 8, gap = 6;
        if (_root.ActualWidth <= 2 * inset || _root.ActualHeight <= 2 * inset) return;
        if (_controlTipLayer is null)
        {
            _controlTip = (Border)XamlReader.Load("""
                <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    Padding="8,5" Background="{ThemeResource TileWallNoticeBackgroundBrush}">
                    <TextBlock Foreground="{ThemeResource TileWallNoticeTextBrush}" TextWrapping="Wrap" />
                </Border>
                """);
            _controlTipLayer = new Canvas { IsHitTestVisible = false };
            _controlTipLayer.Children.Add(_controlTip);
            _root.Children.Add(_controlTipLayer);
        }

        var tip = _controlTip!;
        ((TextBlock)tip.Child).Text = text;
        tip.MaxWidth = Math.Min(380, _root.ActualWidth - 2 * inset);
        tip.Visibility = Visibility.Visible;
        tip.Measure(new Size(tip.MaxWidth, _root.ActualHeight - 2 * inset));
        var anchor = owner.TransformToVisual(_root).TransformPoint(default);
        var size = tip.DesiredSize;
        var above = anchor.Y - size.Height - gap;
        Canvas.SetLeft(tip, Math.Clamp(anchor.X, inset, Math.Max(inset, _root.ActualWidth - size.Width - inset)));
        Canvas.SetTop(tip, Math.Clamp(above >= inset ? above : anchor.Y + owner.ActualHeight + gap,
            inset, Math.Max(inset, _root.ActualHeight - size.Height - inset)));
    }

    internal void HideControlTip()
    {
        if (_controlTip is { } tip) tip.Visibility = Visibility.Collapsed;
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
    private Canvas? _controlTipLayer;
    private Border? _controlTip;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _controlTipWatch;
    private readonly DialogRoot _root;
    private readonly Border _host = new();
    private readonly FloatingPanelOutline _outline;
    private NativeBackdropSurface? _nativeSurface;
    private NativeWallBackground? _nativeBackground;
    private int _shadowPixels;
    private bool _rounded;
    private readonly Grid _backgroundLayer = new() { IsHitTestVisible = false };
    private readonly Brush _darkFrost = CreateFrostFallback(43, 30);
    private readonly Brush _lightFrost = CreateFrostFallback(246, 226);
    private readonly Image _snapshotImage = new() { Stretch = Stretch.Fill, Opacity = 1 };
    private readonly Canvas _snapshotViewport = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly RectangleGeometry _snapshotClip = new();
    private RectInt32? _snapshotBounds;
    private double _appearanceScale;
    private readonly SolidColorBrush _contrastBackground = new();
    private readonly SolidColorBrush _previewCardBackground = new();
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
    private WallBackdrop? _confirmationBackdrop;
    private (WallBackgroundMode Mode, int Transparency, bool Dark)? _confirmationConfiguration;
    private bool _confirmationFallback = true, _confirmationReduced;
    private Size _resizeContentInset;
    private Size _manualPageSize;
    private Size? _stockCardLimit;
    private bool _releasing, _fitQueued, _fitting, _shown, _opened, _disabledOwner;
    private uint? _dragPointer;
    private NativePoint _dragStart;
    private PointInt32 _dragOrigin;
    private (int Width, int Height) _regionSize;
    private ElementTheme _pendingTheme;
    private ComboBox? _themeWaitCombo;
    private bool _themeQueued;
    private readonly bool _traceInput = Environment.GetEnvironmentVariable("TILEWALL_TRACE_INPUT") == "1";
    internal OwnedDialogWindow(Window owner, Action dismiss)
    {
        _owner = owner;
        _root = new DialogRoot(this) { Background = Transparent };
        _host.Child = _root;
        _outline = new(_root);
        _rounded = VisualStyles.Rounded;
        _snapshotViewport.Children.Add(_snapshotImage);
        _snapshotViewport.Clip = _snapshotClip;
        _backgroundLayer.Children.Add(_snapshotViewport);
        _root.Children.Add(_backgroundLayer);
        _root.RequestedTheme = owner is OwnedDialogWindow parent ? parent._root.RequestedTheme
            : (owner.Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default;
        _pendingTheme = _root.RequestedTheme;
        UpdateBackground();
        Title = "TileWall";
        Content = _host;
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
        _root.PointerExited += (_, e) =>
        {
            if (_resizable && _resizePointer is null)
                _root.SetResizeCursor(ResizeEdgesAt(e.GetCurrentPoint(_root).Position));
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
            if (e.DidPositionChange && !_fitting) QueueFit();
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
        var scale = (_owner.Content as FrameworkElement)?.XamlRoot?.RasterizationScale ?? 1;
        // Constructors use XamlRoot.Size as their initial page budget. Keep that budget
        // independent of the final card size.
        var width = Math.Min(work.Width, (int)Math.Ceiling(800 * scale));
        var height = Math.Min(work.Height, (int)Math.Ceiling(780 * scale));
        ApplyPanelBounds(CenteredOnOwner(work, width, height), scale);
        // Bootstrap XAML without activating an invisible window or disabling the current
        // foreground owner. Transfer activation only once the fitted card is visible.
        AppWindow.Show(false);
        await _loaded.Task.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        _appearanceScale = Scale;
        _root.XamlRoot!.Changed += (_, _) =>
        {
            if (_releasing) return;
            if (_appearanceScale != Scale)
            {
                var panel = PanelBounds;
                _appearanceScale = Scale;
                ApplyPanelBounds(panel, Scale);
                UpdateBackground();
            }
            _root.InvalidateMeasure(); QueueFit();
        };
    }

    internal void ApplyAppearance(ElementTheme theme, WallVisualStyle style, Color? contrastBackground,
        ImageSource? snapshot, RectInt32? snapshotBounds, WallAppearance? wallAppearance)
    {
        if (_releasing) return;
        _highContrastBackground = contrastBackground;
        if (!ReferenceEquals(_snapshotImage.Source, snapshot)) _snapshotImage.Source = snapshot;
        _snapshotBounds = snapshotBounds;
        _wallAppearance = wallAppearance;
        ApplyTheme(theme);
        var rounded = style == WallVisualStyle.Win11;
        if (_rounded != rounded)
        {
            var panel = PanelBounds;
            _rounded = rounded;
            if (_confirmationBackdrop is null) SystemBackdrop = rounded ? new DialogSurfaceBackdrop() : null;
            if (_dialog is { } dialog) ApplyDialogChrome(dialog);
            ApplyPanelBounds(panel, Scale);
        }
        else if (_rounded) ApplyFrameVisuals(PanelBounds);
        UpdateBackground();
        _confirmation?.Window?.ApplyAppearance(theme, style, contrastBackground, snapshot, snapshotBounds, wallAppearance);
    }

    private static Brush CreateFrostFallback(byte start, byte end) => new LinearGradientBrush
    {
        StartPoint = new Point(0, 0), EndPoint = new Point(1, 1),
        GradientStops =
        {
            new GradientStop { Color = Color.FromArgb(255, start, start, start), Offset = 0 },
            new GradientStop { Color = Color.FromArgb(255, end, end, end), Offset = 1 },
        }
    };

    private void UpdateBackground()
    {
        if (_releasing) return;
        var dark = _root.RequestedTheme == ElementTheme.Dark;
        var tile = MemberBackgroundRules.GetColor(DefaultTileVisual, dark);
        var cardColor = _highContrastBackground ?? Color.FromArgb(tile.A, tile.R, tile.G, tile.B);
        var cardOpacity = _highContrastBackground is not null ? 1 : tile.Opacity;
        if (_previewCardBackground.Color != cardColor) _previewCardBackground.Color = cardColor;
        if (_previewCardBackground.Opacity != cardOpacity) _previewCardBackground.Opacity = cardOpacity;
        if (_confirmationBackdrop is { } backdrop && _wallAppearance is { } wall)
        {
            UpdateConfirmationCover(wall, backdrop, dark);
            var configuration = (wall.Mode, wall.Transparency, dark);
            if (_confirmationConfiguration != configuration)
            {
                _confirmationConfiguration = configuration;
                backdrop.Configure(wall.Mode, wall.Transparency, active: true, dark: dark);
            }
            return;
        }
        if (_highContrastBackground is { } contrast)
        {
            if (_contrastBackground.Color != contrast) _contrastBackground.Color = contrast;
            _backgroundLayer.Background = _contrastBackground;
            _snapshotViewport.Visibility = Visibility.Collapsed;
            return;
        }
        _backgroundLayer.Background = dark ? _darkFrost : _lightFrost;
        var showSnapshot = HasValidSnapshot;
        if (showSnapshot) UpdateSnapshotViewport();
        _snapshotViewport.Visibility = showSnapshot ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EnableConfirmationBackdrop()
    {
        if (_confirmationBackdrop is not null || _wallAppearance is null) return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _nativeSurface ??= new(hwnd);
        _nativeBackground ??= new(hwnd);
        _confirmationBackdrop = new(DispatcherQueue, OnConfirmationMaterialChanged, nativeBackground: _nativeBackground);
        ApplyFrameVisuals(PanelBounds);
        UpdateBackground();
        SystemBackdrop = _confirmationBackdrop;
    }

    private void OnConfirmationMaterialChanged(bool fallback, bool reduced)
    {
        if (_releasing || _wallAppearance is not { } wall || _confirmationBackdrop is not { } backdrop) return;
        _confirmationFallback = fallback;
        _confirmationReduced = reduced;
        UpdateConfirmationCover(wall, backdrop, _root.RequestedTheme == ElementTheme.Dark);
    }

    private void UpdateConfirmationCover(WallAppearance wall, WallBackdrop backdrop, bool dark)
    {
        var background = _nativeBackground!;
        var panel = PanelBounds;
        var outer = new RectInt32(panel.X - _shadowPixels, panel.Y - _shadowPixels,
            panel.Width + 2 * _shadowPixels, panel.Height + 2 * _shadowPixels);
        var reduced = wall.Reduced || _confirmationReduced || _highContrastBackground is not null;
        var custom = wall.Mode == WallBackgroundMode.Custom;
        (DecodedImageFrame Image, RectInt32 Bounds)? snapshot = !reduced && _confirmationFallback && wall.Mode == WallBackgroundMode.Acrylic &&
            _root.RequestedTheme == _pendingTheme && wall.AcrylicSnapshot is { } frame && Contains(frame.Bounds, panel)
            ? frame : null;
        var color = _highContrastBackground ?? WallBackdrop.SolidBackgroundColor(dark);
        var image = snapshot?.Image ?? (custom && !reduced ? wall.CustomImage : null);
        var opacity = reduced || snapshot is not null || _confirmationFallback && backdrop.NativeMaterialAttached
            ? 1f : (float)WallBackdrop.LinearBackgroundOpacity(wall.Transparency);
        _snapshotViewport.Visibility = Visibility.Collapsed;
        try
        {
            background.SetScreenExtent(outer.Width, outer.Height);
            background.SetClientBounds(outer);
            background.SetCover(custom || reduced || _confirmationFallback
                ? new NativeWallBackground.Cover(color, opacity, image, snapshot?.Bounds, SuppressMaterial: custom) : null);
            _backgroundLayer.Background = Transparent;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            if (_contrastBackground.Color != color) _contrastBackground.Color = color;
            _backgroundLayer.Background = _contrastBackground;
            AppLog.Warn("DialogBackdrop", $"Confirmation background unavailable: 0x{ex.HResult:X8}");
        }
    }

    private bool HasValidSnapshot
    {
        get
        {
            if (_root.RequestedTheme != _pendingTheme || _snapshotImage.Source is null ||
                _snapshotBounds is not { Width: > 0, Height: > 0 } bounds || Scale <= 0) return false;
            var panel = PanelBounds;
            return Contains(bounds, panel);
        }
    }

    private static bool Contains(RectInt32 bounds, RectInt32 panel) =>
        panel.X >= bounds.X && panel.Y >= bounds.Y && panel.Width > 0 && panel.Height > 0 &&
        (long)panel.X + panel.Width <= (long)bounds.X + bounds.Width &&
        (long)panel.Y + panel.Height <= (long)bounds.Y + bounds.Height;

    private void UpdateSnapshotViewport()
    {
        if (_snapshotBounds is not { } bounds || Scale <= 0) return;
        var panel = PanelBounds; var scale = Scale;
        // Use the panel's screen rectangle to crop the frozen physical backdrop.
        var width = bounds.Width / scale; var height = bounds.Height / scale;
        if (_snapshotImage.Width != width) _snapshotImage.Width = width;
        if (_snapshotImage.Height != height) _snapshotImage.Height = height;
        Canvas.SetLeft(_snapshotImage, (bounds.X - panel.X) / scale);
        Canvas.SetTop(_snapshotImage, (bounds.Y - panel.Y) / scale);
        var clip = new Rect(0, 0, panel.Width / scale, panel.Height / scale);
        if (_snapshotClip.Rect != clip) _snapshotClip.Rect = clip;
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

    internal static Task<ContentDialogResult> ShowAsync(ContentDialog dialog, bool followWallBackground = false)
    {
        if (GetDialogRoot(dialog.XamlRoot) is not { } root)
            throw new InvalidOperationException("The dialog requires its owned modal root.");
        return root.Host.ShowDialogAsync(dialog, followWallBackground: followWallBackground);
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
            var window = new OwnedDialogWindow(this, request.Cancel);
            request.Window = window;
            window.ApplyAppearance(_pendingTheme, _rounded ? WallVisualStyle.Win11 : WallVisualStyle.Win10,
                _highContrastBackground, _snapshotImage.Source, _snapshotBounds, _wallAppearance);
            var token = request.Cancellation.Token;
            await window.InitializeAsync(token);
            token.ThrowIfCancellationRequested();
            if (_releasing || !ReferenceEquals(_dialog, page)) return ContentDialogResult.None;
            confirmation.XamlRoot = window._root.XamlRoot;
            var result = await window.ShowDialogAsync(confirmation, token, followWallBackground: true);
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
                if (Environment.GetEnvironmentVariable("TILEWALL_TRACE_INPUT") == "1")
                    AppLog.Warn("OwnedDialogInput", $"NumberCommit input={raw} old={oldValue} value={number.Value} text={number.Text}");
                break;
            }
        }
        dialog.IsTabStop = true;
        var moved = dialog.Focus(FocusState.Programmatic);
        if (Environment.GetEnvironmentVariable("TILEWALL_TRACE_INPUT") == "1")
            AppLog.Warn("OwnedDialogInput", $"CloseFocus previous={previous} moved={moved} current={FocusManager.GetFocusedElement(root)?.GetType().Name ?? "none"}");
    }

    internal static Size ContentBudget(Window owner, bool previewPage = false)
    {
        var scale = (owner.Content as FrameworkElement)?.XamlRoot?.RasterizationScale ?? 1;
        var work = owner is OwnedDialogWindow host ? host.WorkArea :
            DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        if (owner is MainWindow wall) work = wall.ConstrainDialogWorkArea(work);
        return previewPage
            ? new Size(Math.Max(1, work.Width / scale - 48), Math.Max(1, work.Height / scale - 60))
            : new Size(Math.Max(400, work.Width / scale - 72), Math.Max(240, work.Height / scale - 180));
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, CancellationToken token = default,
        bool followWallBackground = false)
    {
        if (followWallBackground) EnableConfirmationBackdrop();
        ApplyDialogChrome(dialog);
        dialog.Background = Transparent;
        _dialog = dialog; _dialogCancellation = token;
        _resizable = ResizableDialogs.TryGetValue(dialog, out _); _userSized = false;
        _stockCardLimit = null;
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
            _controlTipWatch?.Stop();
            ActionIcon.DismissTips(_root);
            if (_controlTipLayer is { } layer) _root.Children.Remove(layer);
            _controlTipLayer = null;
            _controlTip = null;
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

    private void StartControlTipWatch()
    {
        if (InlineToolTipsFor(_root.XamlRoot) is null) return;
        if (_controlTipWatch is null)
        {
            _controlTipWatch = DispatcherQueue.CreateTimer();
            _controlTipWatch.Interval = TimeSpan.FromMilliseconds(100);
            _controlTipWatch.IsRepeating = true;
            _controlTipWatch.Tick += (_, _) => ObserveControlTipPointer();
        }
        _controlTipWatch.Start();
    }

    private void ObserveControlTipPointer()
    {
        if (InlineToolTipsFor(_root.XamlRoot) is null) return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        // Start from the page lifetime and check actual foreground ownership. WinUI
        // can omit routed hover or activation notifications on reopened owned windows.
        if (GetForegroundWindow() != hwnd)
        {
            ActionIcon.DismissTips(_root);
            return;
        }
        if (!GetCursorPos(out var cursor) || GetAncestor(WindowFromPoint(cursor), 2) != hwnd)
        {
            ActionIcon.ObservePointer(_root, null);
            return;
        }
        if (GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0) return;
        var origin = new NativePoint();
        if (!ClientToScreen(hwnd, ref origin)) return;
        ActionIcon.ObservePointer(_root, new Point((cursor.X - origin.X - _shadowPixels) / Scale,
            (cursor.Y - origin.Y - _shadowPixels) / Scale));
    }

    private static void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (!args.Cancel) ReleaseTextFocus(sender);
    }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _opened = true;
        StartControlTipWatch();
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
            if (_confirmationBackdrop is not null && _wallAppearance is { } wall)
                BackdropTrace.Write($"DialogBackground confirmation mode={wall.Mode} transparency={wall.Transparency} fallback={_confirmationFallback} contrast={_highContrastBackground is not null}");
            else
                BackdropTrace.Write($"DialogBackground fixed-frost snapshot={_snapshotViewport.Visibility} contrast={_highContrastBackground is not null}");
        }
    }

    private void RefreshDialogParts(ContentDialog sender)
    {
        _title = FindPart(sender, "Title");
        _contentPresenter = FindPart(sender, "Content");
        _card = FindPart(sender, "BackgroundElement");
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
        HideControlTip();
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
        ApplyManualPageSize();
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

    private RectInt32 WorkArea => ConstrainToOwnerTaskbar(DisplayArea.GetFromWindowId(
        _shown ? AppWindow.Id : _owner.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea);

    private RectInt32 ConstrainToOwnerTaskbar(RectInt32 work) => _owner switch
    {
        MainWindow wall => wall.ConstrainDialogWorkArea(work),
        OwnedDialogWindow parent => parent.ConstrainToOwnerTaskbar(work),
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

    private double Scale => _root.XamlRoot?.RasterizationScale ?? 1;

    private void QueueFit()
    {
        if (_releasing || _dialog is null || _fitQueued || _fitting) return;
        _fitQueued = true;
        DispatcherQueue.TryEnqueue(() => { _fitQueued = false; FitToContent(); });
    }

    private void FitToContent()
    {
        if (_releasing || _dialog is null || _fitting || _dialogCancellation.IsCancellationRequested) return;
        if (_dragPointer is not null || _resizePointer is not null) return;
        var desired = IsManualPage ? _manualPageSize : _dialog.DesiredSize;
        if (desired.Width <= 0 || desired.Height <= 0) return;
        _fitting = true;
        try
        {
            var work = WorkArea;
            var width = Math.Clamp((int)Math.Ceiling(desired.Width * Scale), 1, work.Width);
            var height = Math.Clamp((int)Math.Ceiling(desired.Height * Scale), 1, work.Height);
            var position = PanelBounds;
            var bounds = _shown
                ? new RectInt32(Math.Clamp(position.X, work.X, work.X + work.Width - width),
                    Math.Clamp(position.Y, work.Y, work.Y + work.Height - height), width, height)
                : CenteredOnOwner(work, width, height);
            if (IsManualPage) ApplyManualPageSize(new Size(width / Scale, height / Scale));
            var resized = ApplyPanelBounds(bounds, Scale);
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

    private void ApplyManualPageSize(Size? available = null)
    {
        if (!_userSized || _dialog is not { } dialog) return;
        if (!IsManualPage)
        {
            dialog.Width = dialog.Height = double.NaN;
            if (_card is { } stockCard)
            {
                stockCard.Width = stockCard.Height = double.NaN;
                if (_stockCardLimit is { } limit)
                {
                    stockCard.MaxWidth = limit.Width;
                    stockCard.MaxHeight = limit.Height;
                }
                stockCard.HorizontalAlignment = HorizontalAlignment.Center;
                stockCard.VerticalAlignment = VerticalAlignment.Center;
            }
            return;
        }

        var size = available ?? _manualPageSize;
        if (dialog.Width != size.Width) dialog.Width = size.Width;
        if (dialog.Height != size.Height) dialog.Height = size.Height;
        if (dialog.Content is FrameworkElement content)
        {
            var width = Math.Max(0, size.Width - _resizeContentInset.Width);
            var height = Math.Max(0, size.Height - _resizeContentInset.Height);
            // The page's natural fit limit must not cap the user-selected viewport.
            if (content.MaxHeight < height) content.MaxHeight = height;
            if (content.Width != width) content.Width = width;
            if (content.Height != height) content.Height = height;
        }
        if (_card is { } card)
        {
            var limit = _stockCardLimit ??= new Size(card.MaxWidth, card.MaxHeight);
            card.MaxWidth = Math.Max(limit.Width, size.Width);
            card.MaxHeight = Math.Max(limit.Height, size.Height);
            card.HorizontalAlignment = HorizontalAlignment.Left;
            card.VerticalAlignment = VerticalAlignment.Top;
            if (card.Width != size.Width) card.Width = size.Width;
            if (card.Height != size.Height) card.Height = size.Height;
        }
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
        ApplyFrameVisuals(panel);
        if (_confirmationBackdrop is not null) UpdateBackground();
        return resized;
    }

    private void ApplyFrameVisuals(RectInt32 panel)
    {
        var scale = Scale;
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
            }
            else
            {
                _nativeBackground?.SetFloatingFrame(null, drawShadow: false, dialog: true);
                _outline.Apply(null, scale);
                _nativeSurface?.SetHitFrame(null);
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
        _dragOrigin = new(dragOrigin.X, dragOrigin.Y);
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
        var width = (client.Right - client.Left - 2 * _shadowPixels) / Scale;
        var height = (client.Bottom - client.Top - 2 * _shadowPixels) / Scale;
        if (point.X < 0 || point.Y < 0 || point.X >= width || point.Y >= height) return 0;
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
                ApplyManualPageSize();
                ApplyPanelBounds(new(left, top, resizedWidth, resizedHeight), Scale);
                _root.InvalidateMeasure();
            }
            finally { _fitting = false; }
            return;
        }
        if (_dragPointer is null) return;
        var originalWork = DisplayArea.GetFromPoint(new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Nearest).WorkArea;
        var work = ConstrainToOwnerTaskbar(originalWork);
        var size = PanelBounds;
        var width = work.Equals(originalWork) ? size.Width : Math.Min(size.Width, work.Width);
        var height = work.Equals(originalWork) ? size.Height : Math.Min(size.Height, work.Height);
        var x = Math.Clamp(_dragOrigin.X + cursor.X - _dragStart.X, work.X, work.X + Math.Max(0, work.Width - width));
        var y = Math.Clamp(_dragOrigin.Y + cursor.Y - _dragStart.Y, work.Y, work.Y + Math.Max(0, work.Height - height));
        if (width == size.Width && height == size.Height)
            AppWindow.Move(new PointInt32(x - _shadowPixels, y - _shadowPixels));
        else ApplyPanelBounds(new(x, y, width, height), Scale);
    }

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

    internal static bool IsPointerWithin(FrameworkElement element)
    {
        if (!element.IsLoaded || GetDialogRoot(element.XamlRoot) is not { } root || !GetCursorPos(out var cursor)) return false;
        var transform = element.TransformToVisual(root);
        return root.Host.TryGetScreenPoint(transform.TransformPoint(default), out var topLeft) &&
            root.Host.TryGetScreenPoint(transform.TransformPoint(new(element.ActualWidth, element.ActualHeight)), out var bottomRight) &&
            cursor.X >= topLeft.X && cursor.X < bottomRight.X && cursor.Y >= topLeft.Y && cursor.Y < bottomRight.Y;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr GetForegroundWindow();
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
        if (!_traceInput) return;
        try
        {
            var position = AppWindow.Position;
            var size = AppWindow.Size;
            AppLog.Warn("OwnedDialogInput", $"{phase} pointer={pointer} kind={kind} edges={edges} " +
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
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var owner = WinRT.Interop.WindowNative.GetWindowHandle(_owner);
        var nested = _owner is OwnedDialogWindow;
        var foreground = ForegroundRoot();
        var restoreOwner = _disabledOwner && (!nested || foreground == hwnd || foreground == owner);
        try
        {
            _snapshotImage.Source = null;
            _snapshotBounds = null;
            _root.SetResizeCursor(0);
            DetachThemeWait();
            _outline.Dispose();
            if (_confirmationBackdrop is { } backdrop)
            {
                SystemBackdrop = null;
                backdrop.ReleaseDetachedMaterials();
            }
            _nativeBackground?.Dispose();
            _nativeSurface?.Dispose();
        }
        finally
        {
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
                if (ReferenceEquals(child, host._backgroundLayer) || ReferenceEquals(child, host._controlTipLayer) ||
                    ReferenceEquals(child, host._outline.Stroke)) continue;
                child.Measure(host.IsManualPage ? availableSize : budget);
                desired = child.DesiredSize;
            }
            host._backgroundLayer.Measure(availableSize);
            host._controlTipLayer?.Measure(availableSize);
            host._outline.Stroke?.Measure(availableSize);
            return new Size(Math.Min(availableSize.Width, desired.Width), Math.Min(availableSize.Height, desired.Height));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (var child in Children)
                child.Arrange(new Rect(new Point(), host.IsManualPage || ReferenceEquals(child, host._backgroundLayer) ||
                    ReferenceEquals(child, host._controlTipLayer) || ReferenceEquals(child, host._outline.Stroke)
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
