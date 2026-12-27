using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TileWall.ApplicationModel;
using TileWall.Core.Application;
using TileWall.Core.Components;
using TileWall.Core.Entries;
using TileWall.Core.Grid;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Core.Carousel;
using TileWall.Resources;
using TileWall.Shell;
using TileWall.Shell.Interop;
using TileWall.Views;
using Windows.Foundation;
using Windows.Graphics;

namespace TileWall;

public sealed partial class MainWindow : Window
{
    private const uint SpiGetWorkArea = 0x0030;
    private readonly WallSession _session;
    private readonly RuntimeScope _runtimeScope;
    internal ExplorerContextMenuController ExplorerContextMenu { get; }
    internal event Action? TrustedWallOpened;
    private readonly EntryLauncher _launcher = new();
    private readonly WallImageService _images;
    private readonly PuzzlePresentationCoordinator _puzzles;
    private readonly GestureSession _gesture = new();
    private readonly WallMetrics _metrics = new();
    private readonly bool _traceInput;
    private WorkAreaRect _workArea;
    private bool _opened;
    private bool _modal;
    private bool _viewBlocked;
    private bool _carouselCommit;
    private bool _hasDocument;
    private bool _initialOpenBlocked;
    private string? _openFailureMessage;
    private bool _resizing;
    private readonly IClock _clock = SystemClock.Instance;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _clockTimer;
    private readonly StatusOverlay _statusOverlay;
    private readonly StatusOverlay _calendarFeedback = new(followWallStyle: true);
    private readonly FeedbackHost _feedbackHost;
    private string? _suppressClickMember;
    private Point _gestureScrollOffset;
    private ulong _gesturePressTimestamp;
    private uint _tracedMovePointerId;
    private GesturePhase _tracedMovePhase;
    private readonly WallBackdrop _wallBackdrop;
    private readonly NativeWallBackground _nativeBackground;
    private readonly NativeBackdropSurface _nativeBackdropSurface;
    private bool _backdropActive = true;
    private bool _backdropUpdateQueued;
    private bool _windowClosing;

    internal MainWindow(RuntimeScope scope)
    {
        _runtimeScope = scope;
        _traceInput = scope.IsTest || Environment.GetEnvironmentVariable("TILEWALL_TRACE_INPUT") == "1";
        _session = new WallSession(scope.DataRoot);
        ExplorerContextMenu = ExplorerContextMenuController.Create(scope.DataRoot);
        _images = new WallImageService(_session.LinkFiles);
        InitializeComponent();
        _statusOverlay = new StatusOverlay(followWallStyle: true);
        _statusOverlay.TransientExpired += RestoreStatusAfterTransient;
        _feedbackHost = new FeedbackHost(_statusOverlay, _calendarFeedback);
        StatusViewport.Children.Add(_feedbackHost);
        Surface.CalendarFeedbackChanged += message => _calendarFeedback.Show(message, kind: FeedbackKind.Failure);
        ActionIcon.Set(RetryViewButton, ProductStrings.Get("Wall.Retry"), ActionIcon.Refresh);
        ActionIcon.Set(RetryOpenButton, ProductStrings.Get("Wall.RetryOpen"), ActionIcon.Refresh);
        ActionIcon.Set(OpenDataFolderButton, ProductStrings.Get("Wall.OpenDataFolder"), ActionIcon.OpenFolderHorizontal);
        CreateWindowsSidebar();
        _clockTimer = DispatcherQueue.CreateTimer();
        _clockTimer.Interval = TimeSpan.FromSeconds(1);
        _clockTimer.IsRepeating = true;
        _clockTimer.Tick += (_, _) =>
        {
            if (_windowClosing || ShutdownStarted) return;
            if (_traceInput) AppLog.Info("ClockTimer", $"Tick visible={AppWindow.IsVisible} utc={_clock.UtcNow:O}");
            RefreshWallClocks();
        };
        _puzzles = new PuzzlePresentationCoordinator(_images, DispatcherQueue, () => Scale,
            PersistPuzzleCarousel, Status, _traceInput);
        _puzzles.ResolveEntryPath = _session.ManagedEntryPath;
        _puzzles.PersistAutomaticSeries = PersistAutomaticIconSeries;
        _puzzles.FrameChanged += (id, _, progress) =>
        {
            Surface.UpdatePuzzleFrame(id, _puzzles.WallFrameFor(id, Scale), progress);
            foreach (var wall in _secondaryWalls.Values)
                if (wall.IsVisible) wall.Surface.UpdatePuzzleFrame(id, _puzzles.WallFrameFor(id, wall.RasterizationScale), progress);
        };
        WallScroll.ViewChanged += (_, _) => UpdateVisibleWallFrames();
        HorizontalRail.Connect(WallScroll, _metrics, () =>
        {
            _pendingExpansionLane = null;
            _pendingCommittedScrollAnchor = null;
        });
        HorizontalRail.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => PositionFeedbackHost());
        InitializeMenuStart();
        _session.SetViewRefresh(RenderCommitted);
        InitializePersistence();
        _session.RecentUsageChanged += RefreshAcceptedRecentUsage;
        Surface.ReadRecentItems = () => _recentItems;
        Surface.ReadRecentlyAddedItems = () => _recentlyAddedItems;
        InitializeFolderGroups();
        Surface.ReadFolderGroupItems = id => _folderGroups?.GetSnapshot(id)?.Items ?? [];
        Surface.ResolveFolderGroupSnapshot = id => _folderGroups?.GetSnapshot(id);
        ConnectRecentWallFrames();
        Surface.ResolveEntryPath = _session.ManagedEntryPath;
        Surface.ResolveTargetCommand = _session.TargetCommand;
        Surface.ReadCommittedMenuSettings = () => Settings;
        Surface.ResolveLocationTarget = member => EntryLauncher.ResolveLocalTarget(_session.ManagedEntryPath(member), _session.LinkFiles);
        Surface.ResolvePuzzleFrame = id => _puzzles.WallFrameFor(id, Scale);
        Surface.ResolveMenuFrame = _puzzles.FrameFor;
        Surface.ResolvePreparedIconSeries = _puzzles.PreparedSeriesFor;
        Surface.ResolvePuzzleProgress = _puzzles.ProgressFor;
        Surface.ResolvePuzzleTransition = id => _puzzles.TransitionFor(id, Scale);
        ConnectAnimatedWallFrames();
        Surface.CanAdvanceMemberImage = _puzzles.CanAdvance;
        Title = $"TileWall {ProductVersion.Display}";
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            // RemoveNativeFrame owns the borderless chrome. Toggling the SDK title bar
            // also tears down its UIA providers and corrupts the heap on Windows 10.
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
        RemoveNativeFrame();
        _nativeBackdropSurface = new NativeBackdropSurface(WinRT.Interop.WindowNative.GetWindowHandle(this),
            _performance.NativeErase, _performance.NativeMessage);
        InitializeNativeSizingPrototype();
        _nativeBackground = new(WinRT.Interop.WindowNative.GetWindowHandle(this));
        _wallBackdrop = new WallBackdrop(DispatcherQueue, OnMaterialFallbackChanged, scope.IsTest, _nativeBackground);
        InitializeAppearance();
        SystemBackdrop = _wallBackdrop;

        ConnectWallCommands(Surface);
        Surface.ContextMenuVisibilityChanged += OnContextMenuVisibilityChanged;
        AppWindow.Changed += (_, args) =>
        {
            if (_windowClosing || ShutdownStarted) return;
            var started = _performance.NativeStageStart();
            if (args.DidPositionChange || args.DidSizeChange) InvalidateSnapshotIfGeometryChanged();
            try { if (args.DidVisibilityChange || args.DidPresenterChange || args.DidSizeChange) UpdatePuzzleGate(); }
            finally { _performance.WindowChanged(started); }
        };
        Surface.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        Surface.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
        Surface.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), true);
        Surface.PointerCaptureLost += (_, e) =>
        {
            TraceInput($"CaptureLost source={e.OriginalSource?.GetType().Name} phase={_gesture.Phase} pointer={e.Pointer.PointerId}");
            // Capturing on the surface transfers capture away from the child Button.
            // Its routed loss is expected; only loss of the surface's own capture cancels the gesture.
            if (!ReferenceEquals(e.OriginalSource, Surface)) return;
            if (_gesture.Phase != GesturePhase.Idle) TerminateGesture();
            else CancelDeferredGesturePress(e.Pointer.PointerId);
        };
        Surface.PointerCanceled += (_, e) =>
        {
            TraceInput($"Canceled source={e.OriginalSource?.GetType().Name} phase={_gesture.Phase} pointer={e.Pointer.PointerId}");
            CancelDeferredGesturePress(e.Pointer.PointerId);
            TerminateGesture();
        };
        WallRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!_calendarFeedback.Owns(e.OriginalSource as DependencyObject))
                Surface.ResetCalendarBrowsing(e.OriginalSource as DependencyObject);
        }), true);
        WallRoot.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnDropHoverPointerChanged), true);
        WallRoot.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(OnDropHoverPointerChanged), true);
        WallRoot.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnKeyDown), true);
        WallRoot.Loaded += (_, _) =>
        {
            if (WallRoot.XamlRoot is { } root) root.Changed += (_, _) => QueueEnvironmentRefresh();
            QueueEnvironmentRefresh();
        };
        Activated += (_, e) =>
        {
            if (_windowClosing || ShutdownStarted) return;
            var active = e.WindowActivationState != WindowActivationState.Deactivated;
            // The new native commit must include the activation Z-order changes.
            // Keep the prior opaque cover while the window is raised.
            if (active)
            {
                var foregroundInSession = IsForegroundWallSession();
                if (foregroundInSession) _searchHandoffFailedOutsideWall = false;
                UpdateWindowZOrder(foregroundInSession, raise: true);
            }
            SetBackdropActive(active);
            TraceInput($"Activated state={e.WindowActivationState} phase={_gesture.Phase}");
            if (e.WindowActivationState == WindowActivationState.Deactivated)
            {
                TerminateGesture();
                CancelResize();
                QueueAutomaticHideCheck("Deactivated");
            }
        };
        Closed += (_, _) =>
        {
            _windowClosing = true;
            _statusOverlay.TransientExpired -= RestoreStatusAfterTransient;
            _statusOverlay.Clear();
            _closePersistenceTask = StopPersistenceAfterCloseAsync();
            DisposeNativeSizingPrototype();
            DisposeInteractionScheduling();
            _viewportTransition = null;
            CancelResize();
            _dragInputPending = _resizeInputPending = false;
            StopFrameSubscriptionIfIdle();
            _focusCheckRetry?.Stop();
            DisposeAppearance();
            _nativeBackdropSurface.Dispose();
            TerminateGesture();
            _puzzles.Dispose();
            _clockTimer.Stop();
            Surface.ClearTransientInteraction();
        };
    }

    private void SetBackdropActive(bool active)
    {
        var wasActive = _backdropActive;
        if (BackdropTrace.Enabled)
            BackdropTrace.Write($"FocusIntent begin active={wasActive}->{active} foreground={GetForegroundWindow()} generation={_snapshotGeneration}");
        _backdropActive = active;
        if (wasActive != active && Settings.BackgroundMode == WallBackgroundMode.Acrylic &&
            !_accessibilitySettings.HighContrast && _appearanceSettings.AdvancedEffectsEnabled &&
            AppWindow.IsVisible && (active || Settings.StayVisibleOnFocusLoss))
        {
            // Only hand off the already prepared background. Focus changes must
            // not capture the visible wall or alter its capture policy/styles.
            _backdropTransitionCover = true;
            UpdateBackgroundLayer();
        }
        _wallBackdrop.SetFocusIntent(active);
        if (active && !wasActive) QueueMicaWallpaperRefresh(recheck: true);
        if (BackdropTrace.Enabled)
            BackdropTrace.Write($"FocusIntent applied active={active} generation={_snapshotGeneration}");
        if (_backdropUpdateQueued || _windowClosing) return;
        _backdropUpdateQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _backdropUpdateQueued = false;
            if (_windowClosing) return;
            RefreshAppearance();
        });
    }

    private WallDocument Document => _session.Current;
    private double Scale => WallRoot.XamlRoot?.RasterizationScale ?? Math.Max(96u, GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this))) / 96d;
    private double WorkWidthDip => CurrentViewportBudget.MaxWidthDip;
    private double WorkHeightDip => CurrentViewportBudget.MaxHeightDip;

    private WallDocument? _openingDocument;
    private bool _showUpgradeProgress;
    private bool _userDataUpgradeInProgress, _upgradeOwnsStatus;

    private Task OpenWallAsync(bool showUpgradeProgress)
    {
        if (_opened) return _pendingInitialOpen ?? Task.CompletedTask;
        _opened = true;
        _showUpgradeProgress = showUpgradeProgress;
        _openingWall = true;
        var operation = OpenWallCoreAsync();
        _pendingInitialOpen = operation.IsCompleted ? null : operation;
        return operation;
    }

    private async Task OpenWallCoreAsync()
    {
        try
        {
            if (!SystemParametersInfoW(SpiGetWorkArea, 0, out _workArea, 0))
            { BlockView(ProductStrings.Get("Wall.ReadWorkAreaFailed")); return; }
            RefreshNativeFrame();
            ReadPrimaryScreen();
            var (columns, rows) = ChooseInitialGrid(WorkWidthDip, WorkHeightDip);
            var result = await _session.OpenInitialAsync(columns, rows, ShowUpgradeStartingAsync);
            if (_windowClosing || ShutdownStarted) return;
            AcceptOpenedWall(result);
        }
        catch (Exception ex)
        {
            if (!_windowClosing && !ShutdownStarted)
                BlockView(string.Format(ProductStrings.Get("Common.SaveFailed"), ex.Message), initialOpen: true);
        }
        finally
        {
            _openingDocument = null;
            _openingWall = false;
            _pendingInitialOpen = null;
            EndUserDataUpgradeStatus();
            if (!_windowClosing && !ShutdownStarted)
            { UpdateWallHitTesting(); UpdateResizeZones(); }
        }
    }

    private Task ShowUpgradeStartingAsync(WallDocument trusted)
    {
        if (_windowClosing || ShutdownStarted) return Task.CompletedTask;
        _openingDocument = trusted;
        ProductStrings.ApplyLanguage(trusted.Settings.LanguageMode);
        _userDataUpgradeInProgress = true;
        _upgradeOwnsStatus = true;
        RefreshAppearance();
        DisplayStatus(ProductStrings.Get("Wall.UpgradingUserData"), transient: false, FeedbackKind.Waiting);
        _upgradeOwnsStatus = true;
        if (_showUpgradeProgress && !AppWindow.IsVisible)
        {
            ApplyViewport(trusted, WallLayoutEngine.Measure(trusted, _metrics), animateMode: false);
            Surface.Visibility = Visibility.Collapsed;
            CaptureBackdropBeforeShow();
            AppWindow.Show(false);
            UpdateWindowZOrder(foregroundInSession: false);
        }
        return Task.CompletedTask;
    }

    private void EndUserDataUpgradeStatus()
    {
        _userDataUpgradeInProgress = false;
        if (!_upgradeOwnsStatus) return;
        _upgradeOwnsStatus = false;
        ClearStatus();
        RefreshEnvironmentStatus();
    }

    private void AcceptOpenedWall(WallOpenResult result)
    {
        if (result.Document is null)
        {
            var reason = ProductStrings.Get("Wall.OpenReason." + result.BlockReason);
            _openFailureMessage = reason + "\n" + _session.DataRoot + "\n" + string.Join("；", result.Diagnostics);
            BlockView(_openFailureMessage, initialOpen: true);
            return;
        }
        _hasDocument = true;
        BeginFreshWelcomeInitialization(result);
        if (!_session.RefreshViewFromCurrent())
            BlockView(ProductStrings.Get("Wall.ViewFailed"), retry: true);
        else QueueEnvironmentAdaptation();
        if (!SettingsPersistenceBlocked) TrustedWallOpened?.Invoke();
    }

    private (int Columns, int Rows) ChooseInitialGrid(double workWidth, double workHeight)
    {
        var targetArea = workWidth * workHeight * 0.49;
        var best = (Columns: 1, Rows: 1);
        var bestError = double.PositiveInfinity;
        for (var columns = 1; columns <= 64 && _metrics.WallWidth(columns) <= workWidth; columns++)
        {
            var wallWidth = _metrics.WallWidth(columns);
            if (columns > 1 && wallWidth > workWidth * 0.80) break;
            for (var rows = 1; rows <= 256 && _metrics.WallHeight(rows) <= workHeight * 0.82; rows++)
            {
                var area = wallWidth * _metrics.WallHeight(rows);
                var error = Math.Abs(area - targetArea);
                if (error >= bestError) continue;
                best = (columns, rows);
                bestError = error;
            }
        }
        return best;
    }

    private void RenderCommitted(WallDocument document)
    {
        var keepDropPresentation = KeepDropPresentation(document);
        if (keepDropPresentation) TraceInput($"DropQueue keep newer preview at commit={document.Generation}");
        ObserveEnvironmentDocument(document);
        var scrollAnchor = keepDropPresentation ? null : CaptureCommittedScrollAnchor(document);
        RefreshAppearance();
        RefreshRecentItemSnapshot(document);
        _puzzles.Sync(document);
        if (!keepDropPresentation)
        {
            if (_carouselCommit)
            {
                Surface.RefreshPuzzlePresentation(document);
                Surface.RefreshRecentlyUsedItems();
            }
            else Surface.Render(document);
        }
        if (!_carouselCommit) RenderMenuStart(document);
        Surface.Visibility = Visibility.Visible;
        Surface.IsHitTestVisible = !PersistenceInteractionBlocked;
        _viewBlocked = false;
        SynchronizeWeather(document);
        SynchronizeLiveTiles(document);
        SynchronizeToastNotifications(document);
        // A carousel or automatic-icon commit can arrive while an operation notice is still visible.
        if (!_statusOverlay.HasTransient) ClearStatus();
        RetryViewButton.Visibility = Visibility.Collapsed;
        RetryOpenButton.Visibility = OpenDataFolderButton.Visibility = Visibility.Collapsed;
        _initialOpenBlocked = false;
        _openFailureMessage = null;
        if (!keepDropPresentation && !_carouselCommit &&
            (_environmentWallShown || _userDataUpgradeInProgress && AppWindow.IsVisible)) PlaceWall();
        RefreshEnvironmentStatus();
        if (!keepDropPresentation) RestoreCommittedScrollAnchor(document, scrollAnchor);
        RefreshSearch(document);
        OnSecondaryCommit(document);
        UpdatePuzzleGate();
        RefreshWallClocks();
        QueueEnvironmentAdaptation();
    }

    private void BlockView(string message, bool retry = false, bool initialOpen = false)
    {
        _initialOpenBlocked = initialOpen && !_hasDocument;
        if (_session.ResultUnknown)
        {
            message = WithDiagnostic(ProductStrings.Get("Wall.ResultUnknown"), message);
            retry = false;
        }
        else if (_session.RequiresReopen)
        {
            message = WithDiagnostic(ProductStrings.Get("Wall.RequiresReopen"), message);
            retry = false;
        }
        else if (_session.RecoveryBlocked && !_initialOpenBlocked)
        {
            message = WithDiagnostic(ProductStrings.Get("Wall.RecoveryBlocked"), message);
            retry = false;
        }
        _userDataUpgradeInProgress = _upgradeOwnsStatus = false;
        _viewBlocked = true;
        UpdateNativeSizingRegion();
        UpdatePuzzleGate();
        Surface.IsHitTestVisible = false;
        Surface.Visibility = Visibility.Collapsed;
        RetryViewButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        RetryOpenButton.Visibility = _initialOpenBlocked && !_session.ResultUnknown && !_session.RequiresReopen
            ? Visibility.Visible : Visibility.Collapsed;
        OpenDataFolderButton.Visibility = _initialOpenBlocked ? Visibility.Visible : Visibility.Collapsed;
        DisplayStatus(message, transient: false, FeedbackKind.Error);
        AppWindow.MoveAndResize(new RectInt32(_workArea.Left, _workArea.Top,
            Math.Min(_workArea.Right - _workArea.Left, (int)(640 * Scale)),
            Math.Min(_workArea.Bottom - _workArea.Top, (int)(360 * Scale))));
    }

    private async void OnRetryOpenClicked(object sender, RoutedEventArgs e)
    {
        if (!_initialOpenBlocked || _hasDocument || PersistenceInteractionBlocked || ShutdownStarted || _windowClosing ||
            _session.ResultUnknown || _session.RequiresReopen) return;
        _showUpgradeProgress = true;
        _openingWall = true;
        RetryOpenButton.IsEnabled = OpenDataFolderButton.IsEnabled = false;
        var operation = RetryOpenWallCoreAsync();
        _pendingInitialOpen = operation.IsCompleted ? null : operation;
        await operation;
    }

    private async Task RetryOpenWallCoreAsync()
    {
        try
        {
            var (columns, rows) = ChooseInitialGrid(WorkWidthDip, WorkHeightDip);
            var result = await _session.RetryInitialOpenAsync(columns, rows, ShowUpgradeStartingAsync);
            if (_windowClosing || ShutdownStarted) return;
            AcceptOpenedWall(result);
            // Fresh initialization uses the same welcome path as the first Open.
            _openingWall = false;
            if (_welcomeInitializationPending)
            {
                var error = await InitializeWelcomeWallAsync(fresh: true);
                if (error is not null && !_viewBlocked) Status(error);
            }
        }
        catch (Exception ex)
        {
            if (!_windowClosing && !ShutdownStarted)
                BlockView(WithDiagnostic(_openFailureMessage ?? ProductStrings.Get("Wall.OpenReason.StorageAccess"), ex.Message), initialOpen: true);
        }
        finally
        {
            _openingWall = false;
            _pendingInitialOpen = null;
            _openingDocument = null;
            EndUserDataUpgradeStatus();
            if (!_windowClosing && !ShutdownStarted)
            {
                RetryOpenButton.IsEnabled = OpenDataFolderButton.IsEnabled = true;
                Surface.IsHitTestVisible = !_viewBlocked && !PersistenceInteractionBlocked;
                UpdateWallHitTesting();
                UpdateResizeZones();
                ImportReadinessChanged?.Invoke();
            }
        }
    }

    private void OnOpenDataFolderClicked(object sender, RoutedEventArgs e)
    {
        if (!_initialOpenBlocked || PersistenceInteractionBlocked || ShutdownStarted || _windowClosing) return;
        try
        {
            // This path comes only from the session's fixed application root;
            // recheck every existing component immediately before Shell dispatch.
            OpenUserDataDirectory();
        }
        catch (Exception ex)
        {
            DisplayStatus(WithDiagnostic(_openFailureMessage ?? string.Empty,
                string.Format(ProductStrings.Get("Wall.OpenDataFolderFailed"), ex.Message)), transient: false);
        }
    }

    private void OpenUserDataDirectory() => OpenRuntimeDirectory(_session.ValidatedDataRoot());

    private void OpenLogDirectory() => OpenRuntimeDirectory(_runtimeScope.LogRoot);

    private void OpenRuntimeDirectory(string path)
    {
        var files = new TileWall.Core.Configuration.LocalFileStore();
        var paths = new WallStoragePaths(files, _runtimeScope.DataRoot);
        paths.Guard(path);
        var directory = files.GetPathInfo(path);
        if (!directory.Exists || !directory.IsDirectory) throw new DirectoryNotFoundException(path);
        paths.Guard(path);
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
            { UseShellExecute = true });
    }

    private static string WithDiagnostic(string summary, string detail) =>
        string.IsNullOrWhiteSpace(detail) || string.Equals(detail, summary, StringComparison.Ordinal)
            ? summary : summary + "\n" + detail;

    private void OnRetryViewClicked(object sender, RoutedEventArgs e)
    {
        if (_session.RequiresReopen || _session.RecoveryBlocked || _session.ResultUnknown)
        {
            BlockView(ProductStrings.Get("Wall.RequiresReopen"));
            return;
        }
        Surface.ClearTransientInteraction();
        Surface.ResetProjection();
        if (_session.RefreshViewFromCurrent())
        {
            RetryViewButton.Visibility = Visibility.Collapsed;
        }
        else DisplayStatus(ProductStrings.Get("Wall.RebuildFailed"), transient: false, FeedbackKind.Error);
    }

    private void Status(string message) => TransientStatus(message, FeedbackKind.Failure);

    private void PersistentStatus(string message, FeedbackKind kind = FeedbackKind.Information)
    {
        if (_viewBlocked) return;
        DisplayStatus(message, transient: false, kind);
    }

    private void TransientStatus(string message, FeedbackKind kind = FeedbackKind.Information)
    {
        if (_viewBlocked) return;
        DisplayStatus(message, transient: true, kind);
    }

    private void DisplayStatus(string message, bool transient, FeedbackKind kind = FeedbackKind.Information)
    {
        if (_windowClosing || ShutdownStarted || transient && _upgradeOwnsStatus) return;
        _upgradeOwnsStatus = false;
        PositionStatusViewport();
        _statusOverlay.Show(message, transient, renew: true, kind);
    }

    private void PositionStatusViewport()
    {
        var useTileViewport = HasStatusTileViewport;
        StatusViewport.HorizontalAlignment = useTileViewport ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        StatusViewport.VerticalAlignment = useTileViewport ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        StatusViewport.Width = useTileViewport ? _scrollRegion.Width : double.NaN;
        StatusViewport.Height = useTileViewport ? _scrollRegion.Height : double.NaN;
        StatusViewport.Margin = useTileViewport ? new Thickness(_scrollRegion.X, _scrollRegion.Y, 0, 0) : new Thickness(0);
        PositionFeedbackHost();
    }

    private bool HasStatusTileViewport => !_viewBlocked && _scrollRegion.Width > 0 && _scrollRegion.Height > 0;

    private void PositionFeedbackHost()
    {
        var bottomInset = HasStatusTileViewport && HorizontalRail.Visibility == Visibility.Visible
            ? Math.Max(0, _scrollRegion.Bottom - HorizontalRail.Margin.Top)
            : 0;
        if (_feedbackHost.Margin.Bottom != bottomInset)
            _feedbackHost.Margin = new Thickness(0, 0, 0, bottomInset);
    }

    private void ClearStatus()
    {
        if (_userDataUpgradeInProgress && _upgradeOwnsStatus) return;
        _upgradeOwnsStatus = false;
        _statusOverlay.Clear();
    }

    private void ClearTransientStatus()
    {
        if (!_statusOverlay.HasTransient) return;
        ClearStatus();
        RestoreStatusAfterTransient();
    }

    private void RestoreStatusAfterTransient() => RefreshEnvironmentStatus();

    private void PlaceWall()
    {
        ApplyViewport();
    }

    private string? CommitProposal(WallProposal proposal, IReadOnlyList<EntryChange>? changes = null,
        IReadOnlyList<PreparedMediaAsset>? preparedMedia = null,
        IReadOnlyDictionary<string, string>? expectedEntrySha256 = null, string? recordFixedMemberId = null)
    {
        if (PersistenceMutationBlocked) return ProductStrings.Get("Wall.SettingsSaving");
        if (_viewBlocked) return ProductStrings.Get("Wall.ViewBlocked");
        // Only a presentation preference can retain an already oversized grid.
        // The complete document comparison prevents this from admitting any
        // layout, member, recycle, or unrelated settings change.
        if (!IsTaskbarPresentationOnly(proposal.Document))
        {
            var fit = WallViewportPolicy.Validate(proposal, RecoverableViewportBudget(proposal.Document.Settings), _metrics);
            if (fit.Proposal is null) return ViewportFailure(fit);
        }
        if (WallLayoutEngine.ValidateLockedChange(Document, proposal.Document, _metrics) is not null)
            return ProductStrings.Get("Wall.LayoutLocked");
        try
        {
            SettleReclamationBeforeSynchronousWrite();
            var commitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var scale = Scale;
            var media = Task.Run(() => PrepareFormalMediaAsync(proposal, changes, scale)).GetAwaiter().GetResult();
            var result = _session.Commit(media.Proposal, changes,
                AcceptedMediaAssets(media.Proposal.Document, media.Assets, preparedMedia), expectedEntrySha256,
                recordFixedMemberId: recordFixedMemberId);
            _performance.Commit(System.Diagnostics.Stopwatch.GetTimestamp() - commitStarted);
            return DescribeCommit(result);
        }
        catch (Exception ex)
        {
            var error = _session.ResultUnknown
                ? ProductStrings.Get("Wall.ResultUnknown")
                : string.Format(ProductStrings.Get("Common.SaveFailed"), ex.Message);
            if (_session.ViewBlocked) BlockView(error);
            return error;
        }
    }

    private bool IsTaskbarPresentationOnly(WallDocument next) =>
        next.Generation == checked(Document.Generation + 1) &&
        next.Settings.ActivateTaskbar != Settings.ActivateTaskbar &&
        (next.Settings with { ActivateTaskbar = Settings.ActivateTaskbar }) == Settings &&
        (next with { Generation = Document.Generation, Settings = Settings }) == Document;

    private string? DescribeCommit(WallSessionResult result)
    {
        if (!result.Committed)
        {
            var error = _session.ResultUnknown ? ProductStrings.Get("Wall.ResultUnknown")
                : _session.RequiresReopen ? ProductStrings.Get("Wall.RequiresReopen")
                : string.Format(ProductStrings.Get("Common.SaveFailed"), string.Join("；", result.Diagnostics));
            if (_session.ViewBlocked) BlockView(error);
            return error;
        }
        if (result.ViewFailed)
            BlockView(string.Format(ProductStrings.Get("Wall.CommitViewFailed"), string.Join("；", result.Diagnostics)), retry: true);
        if (result.NeedsCleanup) TransientStatus(ProductStrings.Get("Wall.CleanupPending"));
        return null;
    }

    private string? Apply(WallAction action, IReadOnlyList<EntryChange>? changes = null,
        IReadOnlyList<PreparedMediaAsset>? preparedMedia = null,
        IReadOnlyDictionary<string, string>? expectedEntrySha256 = null, string? recordFixedMemberId = null)
    {
        var result = _session.Propose(action, WorkWidthDip, WorkHeightDip, _metrics);
        if (result.Proposal is null)
        {
            AppLog.Warn("WallApply", $"action={action.GetType().Name} rejection={result.Rejection} detail={result.Detail}");
            if (result.Detail == "LAYOUT_LOCKED") return ProductStrings.Get("Wall.LayoutLocked");
            if (result.Detail is "CONTENT_TOO_LARGE" || result.Detail?.StartsWith("GROUP_TOO_TALL:", StringComparison.Ordinal) == true) return ViewportFailure(result);
            return string.Format(ProductStrings.Get("Wall.LocationUnavailable"),
                ProductStrings.WallRejectionReason(result.Rejection), string.Empty).TrimEnd();
        }
        var error = CommitProposal(result.Proposal, changes, preparedMedia, expectedEntrySha256, recordFixedMemberId);
        if (error is null && result.Detail is "LAYOUT_MOVED_GROUP_END" or "LAYOUT_MOVED_WALL_END" or "LAYOUT_MOVED_NEARBY")
            TransientStatus(ProductStrings.Get(result.Detail == "LAYOUT_MOVED_NEARBY" ? "Wall.LayoutMovedNearby" : result.Detail == "LAYOUT_MOVED_GROUP_END" ? "Wall.LayoutMovedGroupEnd" : "Wall.LayoutMovedWallEnd"));
        return error;
    }

    private async Task<string?> PersistPuzzleCarousel(string id, ImageCarouselState carousel, Func<bool> stillCurrent)
    {
        // A prepared capture may wait behind another member's accepted save. Build
        // its proposal only after that generation has been adopted on the UI.
        await DrainPersistenceAsync();
        if (!stillCurrent()) return null;
        if (_persistenceAdmissionClosed || _windowClosing)
            return ProductStrings.Get("Wall.SettingsSaving");
        if (FindMember(id) is not { } member || member is not (TileMember or PuzzleMember))
            return ProductStrings.Get("Wall.PuzzleMissing");
        var result = _session.Propose(new ReplaceMemberAction(Document.Generation, id,
            member with { Carousel = carousel }), WorkWidthDip, WorkHeightDip, _metrics);
        if (result.Proposal is null)
        {
            AppLog.Warn("WallCarousel", $"member={id} rejection={result.Rejection} detail={result.Detail}");
            if (result.Detail is "CONTENT_TOO_LARGE" || result.Detail?.StartsWith("GROUP_TOO_TALL:", StringComparison.Ordinal) == true) return ViewportFailure(result);
            return string.Format(ProductStrings.Get("Wall.LocationUnavailable"),
                ProductStrings.WallRejectionReason(result.Rejection), string.Empty).TrimEnd();
        }
        return await CommitProposalAsync(result.Proposal, carousel: true, background: true);
    }

    private void UpdatePuzzleGate()
    {
        var primaryHidden = !AppWindow.IsVisible || AppWindow.Presenter is OverlappedPresenter
            { State: OverlappedPresenterState.Minimized };
        var hidden = primaryHidden && !HasVisibleSecondaryWalls;
        var imagesWereActive = Surface.ImagesActive;
        Surface.ImagesActive = !primaryHidden && !_viewBlocked;
        _weather?.SetVisible(!hidden && _hasDocument && !_viewBlocked && !_windowClosing && !ShutdownStarted);
        _folderGroups?.SetWallVisible(!hidden && _hasDocument && !_viewBlocked && !_windowClosing && !ShutdownStarted);
        if (!Surface.ImagesActive) Surface.ClearTransientInteraction();
        else if (!imagesWereActive && _hasDocument)
        {
            RefreshRecentItemSnapshot(Document);
            Surface.Render(DropBasis);
            Surface.RefreshWeather();
            _needsVisualRefresh = false;
        }
        UpdateVisibleWallFrames();
        SetMenuImagesActive(!primaryHidden && !_viewBlocked);
        foreach (var wall in _secondaryWalls.Values)
            wall.SetInteractionEnabled(!_viewBlocked && !_modal && !PersistenceInteractionBlocked);
        _puzzles.SetGate(hidden || _viewBlocked ? MemberCarouselGate.Hidden
            : _modal ? MemberCarouselGate.Modal
            : _resizing || WallPointerGestureActive ? MemberCarouselGate.Gesture : MemberCarouselGate.Ready);
        if (hidden || _viewBlocked || !(Surface.HasDateTimeComponents || _secondaryWalls.Values.Any(wall => wall.IsVisible && wall.Surface.HasDateTimeComponents)))
        {
            if (_traceInput && _clockTimer.IsRunning) AppLog.Info("ClockTimer", $"Stop visible={!hidden} utc={_clock.UtcNow:O}");
            _clockTimer.Stop();
        }
        else
        {
            if (_traceInput && !_clockTimer.IsRunning) AppLog.Info("ClockTimer", $"Start immediate-refresh utc={_clock.UtcNow:O}");
            RefreshWallClocks(); _clockTimer.Start();
        }
        QueueSecondaryPresentation();
        ImportReadinessChanged?.Invoke();
        QueueRecentUsageSave();
        QueueDeferredReclamation();
    }

    private async Task CreateMemberAsync(string? groupId, int lane, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked || !_hasDocument) return;
        string? notice = null, duplicateId = null;
        try
        {
            if (!await BeginModalAsync(origin)) return;
            var settings = Document.Settings;
            var tile = MemberPresentationRules.ApplyInitialTileBackground(new TileMember
            {
                Id = $"member-{Guid.NewGuid():N}", LocalBounds = MemberSizeRules.TileBounds(settings.DefaultTileSize),
                RotationInterval = MemberPresentationRules.NewRotationInterval,
            }, settings);
            var destinationLane = Math.Clamp(WallViewportPolicy.MapCreationLane(Document, lane), 0, 63);
            var dialog = new SharedMemberEditorDialog(DialogOwner, tile, _images, null, _session.LinkFiles, MaxMemberRows(),
                (member, changes, assets, _) =>
                {
                    if (string.IsNullOrWhiteSpace(member.TargetInput) && member.Images.Kind is MemberImageSourceKind.Automatic or MemberImageSourceKind.None)
                    { notice = ProductStrings.Get("Editor.EmptyNotKept"); return null; }
                    var group = groupId is null ? null : Document.Lanes.SelectMany(l => l.Groups).FirstOrDefault(g => g.Id == groupId);
                    var identity = DesiredEditorIdentity(tile, member, changes, ImportIdentities);
                    var duplicate = identity is null || group is null ? null : group.Members.FirstOrDefault(other =>
                        StartMenuImportPreparation.TryIdentity(other, _session.DataRoot, ImportIdentities)?.Key == identity.Key);
                    if (duplicate is not null) { duplicateId = duplicate.Id; return null; }
                    var action = new AddMemberAction(Document.Generation, member, groupId, destinationLane,
                        destinationLane >= Document.Lanes.Count ? 0 : Document.Lanes[destinationLane].Groups.Count,
                        groupId is null ? $"group-{Guid.NewGuid():N}" : null);
                    return Apply(action, changes, assets, recordFixedMemberId: member.Id);
                }, settings.VisualStyle, isNew: true, defaultIconFitPercent: 100,
                showUnavailableControls: settings.ShowUnavailableControls, wallRasterizationScale: () => origin?.RasterizationScale ?? Scale, creationSettings: settings,
                supportsNotifications: (t, target, shortcut, ct) => _toastNotifications?.SupportsNotificationsAsync(t, target, shortcut, ct) ?? Task.FromResult(false),
                systemNotificationsEnabled: settings.SystemNotificationsEnabled);
            ActiveDialog = dialog;
            AttachGalleryEditor(dialog);
            await dialog.ShowAsync();
            if (dialog.IsEmptyCreation) notice = ProductStrings.Get("Editor.EmptyNotKept");
        }
        catch (Exception ex) { notice = string.Format(ProductStrings.Get("Wall.EditFailed"), ex.Message); }
        finally
        {
            EndModal();
            if (duplicateId is not null) { (origin?.Surface ?? Surface).FocusMember(duplicateId); notice = ProductStrings.Get("SharedEditor.DuplicateLocated"); }
            if (notice is not null) ReportWallStatus(notice, origin);
        }
    }

    private string? AddDefaultMember(WallMember member, string? groupId, int lane)
    {
        lane = WallViewportPolicy.MapCreationLane(Document, lane);
        lane = Math.Clamp(lane, 0, Settings.FullScreen || Settings.ExpandColumns ? 63 : Document.Columns);
        return Apply(new AddMemberAction(Document.Generation, member, groupId, lane,
            lane >= Document.Columns ? 0 : Document.Lanes[lane].Groups.Count,
            groupId is null ? $"group-{Guid.NewGuid():N}" : null));
    }

    private async Task EditMemberAsync(string id, bool isNewPlaceholder = false, SecondaryWallWindow? origin = null)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked || FindMember(id) is not { } member ||
            member is not (TileMember or PuzzleMember)) return;
        string? duplicateToFocus = null;
        try
        {
            if (!await BeginModalAsync(origin)) return;
            if (FindMember(id) is not { } latest) return;
            member = latest;
            (LinkFields? Link, string? Url, string Sha256)? managedEntry = null;
            try { managedEntry = _session.ObserveManagedEntry(id); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                System.Runtime.InteropServices.COMException) { }
            var dialog = new SharedMemberEditorDialog(DialogOwner, member, _images,
                _session.ManagedEntryPath(member), _session.LinkFiles, MaxMemberRows(),
                (replacement, changes, assets, expectedHash) => SaveSharedMember(replacement, changes, isNewPlaceholder,
                    existing => duplicateToFocus = existing, assets, expectedHash), Settings.VisualStyle, initialFrame: _puzzles.FrameFor(id),
                initialAutomaticSeries: _puzzles.PreparedSeriesFor(id), managedEntry: managedEntry,
                showUnavailableControls: Settings.ShowUnavailableControls,
                supportsNotifications: (t, target, shortcut, ct) => _toastNotifications?.SupportsNotificationsAsync(t, target, shortcut, ct) ?? Task.FromResult(false),
                systemNotificationsEnabled: Settings.SystemNotificationsEnabled);
            ActiveDialog = dialog;
            AttachGalleryEditor(dialog);
            await dialog.ShowAsync();
        }
        catch (Exception ex) { ReportWallStatus(string.Format(ProductStrings.Get("Wall.EditFailed"), ex.Message), origin); }
        finally
        {
            EndModal();
            if (duplicateToFocus is not null)
            {
                (origin?.Surface ?? Surface).FocusMember(duplicateToFocus);
                ReportWallStatus(ProductStrings.Get("SharedEditor.DuplicateLocated"), origin, FeedbackKind.Discovery);
            }
        }
    }

    private string? SaveSharedMember(WallMember replacement, IReadOnlyList<EntryChange> changes,
        bool isNewPlaceholder, Action<string> locateDuplicate, IReadOnlyList<PreparedMediaAsset>? preparedMedia = null,
        string? expectedEntryHash = null)
    {
        if (FindMember(replacement.Id) is not { } current) return ProductStrings.Get("Wall.PuzzleMissing");
        try
        {
            // Title/colour/size saves cannot change launch identity. Scanning every
            // member's shortcut (COM + file IO) was the dominant cost of those saves.
            var identityMayChange = replacement.TargetInput != current.TargetInput ||
                replacement.Entry != current.Entry ||
                changes.Any(c => c is EntryChange.CopyShortcut or EntryChange.CreateLink or
                    EntryChange.CreateUrl or EntryChange.ChangeTarget);
            if (identityMayChange)
            {
                var identities = ImportIdentities;
                var desired = DesiredEditorIdentity(current, replacement, changes, identities, expectedEntryHash);
                if (desired is not null)
                {
                    var duplicate = Document.Lanes.SelectMany(l => l.Groups).Where(g => g.Members.Any(m => m.Id == current.Id)).SelectMany(g => g.Members)
                        .FirstOrDefault(other => other.Id != replacement.Id &&
                            StartMenuImportPreparation.TryIdentity(other, _session.DataRoot, identities)?.Key == desired.Key);
                    if (duplicate is not null)
                    {
                        if (!isNewPlaceholder) return ProductStrings.Get("SharedEditor.Duplicate");
                        IReadOnlyList<EntryChange> removals = current.Entry is null ? [] : [new EntryChange.Remove(current.Id)];
                        var error = Apply(new RemoveMemberAction(Document.Generation, current.Id), removals);
                        if (error is not null) return error;
                        locateDuplicate(duplicate.Id);
                        return null;
                    }
                }
            }
            if (changes.Count == 0 && AutomaticIconSeriesRules.SameSeries(current.Images.IconSeries, replacement.Images.IconSeries) &&
                !MemberPresentationRules.HasUserPropertyChanges(current, replacement)) return null;
            var expectedEntries = expectedEntryHash is null ? null
                : new Dictionary<string, string>(StringComparer.Ordinal) { [current.Id] = expectedEntryHash };
            return Apply(new ReplaceMemberAction(Document.Generation, replacement.Id, replacement), changes, preparedMedia, expectedEntries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            System.Runtime.InteropServices.COMException)
        { return string.Format(ProductStrings.Get("Common.SaveFailed"), ex.Message); }
    }

    private LaunchIdentity? DesiredEditorIdentity(WallMember current, WallMember replacement,
        IReadOnlyList<EntryChange> changes, LaunchIdentityService identities, string? expectedEntryHash = null)
    {
        if (changes.OfType<EntryChange.Remove>().Any()) return null;
        if (changes.OfType<EntryChange.CopyShortcut>().FirstOrDefault() is { } copy)
        {
            using var stream = File.Open(copy.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bytes = ReadExternalEntryBytes(stream);
            if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) != copy.ExpectedSourceSha256)
                throw new IOException(ProductStrings.Get("Import.SourceChanged"));
            var kind = EntryNames.KindOfRelativePath(copy.SourcePath);
            var fields = kind == EntryKind.Lnk ? _session.LinkFiles.Read(copy.SourcePath) : null;
            if (copy.Arguments is { } arguments && fields is not null) fields = fields with { Arguments = arguments };
            return identities.ResolveObservedInput(kind, copy.SourcePath, bytes, fields);
        }
        if (changes.OfType<EntryChange.CreateLink>().FirstOrDefault() is { } createLink)
            return LaunchIdentityService.ForPath(createLink.TargetPath, createLink.Arguments ?? string.Empty);
        if (changes.OfType<EntryChange.CreateUrl>().FirstOrDefault() is { } createUrl)
            return identities.ResolveInput(createUrl.Url);
        if (changes.OfType<EntryChange.ChangeTarget>().FirstOrDefault() is { } target)
        {
            if (current.Entry?.Kind == ManagedEntryKind.Lnk)
            {
                var managed = _session.ObserveManagedEntry(current.Id);
                if (managed?.Link is not { } fields || managed.Value.Sha256 != expectedEntryHash)
                    throw new IOException(ProductStrings.Get("Import.SourceChanged"));
                return LaunchIdentityService.ForPath(target.TargetPathOrUrl, target.Arguments ?? fields.Arguments, fields.WorkingDirectory);
            }
            return identities.ResolveInput(target.TargetPathOrUrl);
        }
        return identities.ResolveMember(current, _session.ManagedEntryPath(current)) ??
            identities.ResolveInput(replacement.TargetInput ?? string.Empty);
    }

    private int MaxMemberRows() => Math.Max(0,
        Math.Min(WallViewportPolicy.MaximumMemberRows, CurrentViewportBudget.MaxRows - 1));

    private void ResizeMemberPreset(string id, GridSize size, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked || _windowClosing || ShutdownStarted) return;
        _ = QueueUserMutationAsync(() =>
        {
            if (PersistenceMutationBlocked || _modal || _viewBlocked) return Task.CompletedTask;
            var current = FindMember(id);
            if (current is not (TileMember or SearchMember or ClockMember or CalendarMember or WeatherMember))
                return Task.CompletedTask;
            if (current is ClockMember && !ClockComponentRules.IsCurrentSize(size) ||
                current is CalendarMember && !CalendarComponentRules.IsSize(size) ||
                current is WeatherMember && !WeatherComponentRules.IsSize(size))
                return Task.CompletedTask;
            var replacement = current with { LocalBounds = current.LocalBounds with { Width = size.Columns, Height = size.Rows } };
            var error = current is SearchMember or ClockMember or CalendarMember or WeatherMember
                ? Apply(new ReplaceMemberAction(Document.Generation, id, replacement))
                : SaveSharedMember(replacement, [], isNewPlaceholder: false, static _ => { });
            if (error is not null) ReportWallStatus(error, origin);
            return Task.CompletedTask;
        });
    }

    private void ChangeSecondaryCalendar(string id, string identifier, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked || _windowClosing || ShutdownStarted) return;
        _ = QueueUserMutationAsync(() =>
        {
            if (PersistenceMutationBlocked || _modal || _viewBlocked || FindMember(id) is not CalendarMember calendar ||
                !CalendarComponentRules.IsDualCalendar(CalendarComponentRules.GetSize(calendar.LocalBounds.Size)) ||
                !CalendarSecondaryDates.Available.Any(option => option.Identifier == identifier) ||
                CalendarSecondaryDates.GetEffectiveIdentifier(calendar.SecondaryCalendar) == identifier)
                return Task.CompletedTask;

            var replacement = calendar with { SecondaryCalendar = identifier };
            var error = Apply(new ReplaceMemberAction(Document.Generation, id, replacement));
            if (error is not null) ReportWallStatus(error, origin);
            return Task.CompletedTask;
        });
    }

    private string? RenameGroup(string id, string? title, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked) return ProductStrings.Get("Wall.SettingsSaving");
        if (_modal || _viewBlocked) return ProductStrings.Get("Wall.ViewBlocked");
        if (_persistencePending || _userMutationReservations != 0)
        {
            _ = QueueUserMutationAsync(() =>
            {
                var failure = Apply(new RenameGroupAction(Document.Generation, id, title));
                if (failure is not null) ReportWallStatus(failure, origin);
                return Task.CompletedTask;
            });
            return null;
        }
        var error = Apply(new RenameGroupAction(Document.Generation, id, title));
        if (error is not null) ReportWallStatus(error, origin);
        return error;
    }

    private WallMember? FindMember(string id) => Document.Lanes.SelectMany(l => l.Groups)
        .SelectMany(g => g.Members).FirstOrDefault(m => m.Id == id);

    private void LaunchMember(string id) => LaunchMember(id, elevated: false);

    private void LaunchMember(string id, bool elevated, Action<string>? reportFailure = null, SecondaryWallWindow? origin = null)
    {
        TraceInput($"LaunchRequested member={id} elevated={elevated} phase={_gesture.Phase} modal={_modal} blocked={_viewBlocked} suppressed={_suppressClickMember == id}");
        if (PersistenceInteractionBlocked || _modal || _viewBlocked || _suppressClickMember == id ||
            _gesture.Phase != GesturePhase.Idle && _gesture.MemberId == id)
        {
            TraceInput("LaunchBlocked by modal/view/suppression/active press");
            return;
        }
        if (!elevated && _recentlyAddedEntries.TryGetValue(id, out var recent))
        {
            _ = LaunchRecentlyAddedAsync(id, recent, reportFailure ?? Status);
            return;
        }
        if (elevated && _recentlyAddedEntries.TryGetValue(id, out var elevatedRecent))
        {
            if (!ResolveRecentlyAddedMenuTarget(elevatedRecent, isPinned: false).Capabilities.CanRunAsAdmin)
            {
                (reportFailure ?? Status)(ProductStrings.Get("Wall.AdminNotExecutable"));
                return;
            }
            LaunchRecentlyAddedElevated(id, elevatedRecent, reportFailure ?? Status);
            return;
        }
        if (_folderGroups?.TryResolveItem(id, out var folderItem) == true)
        {
            LaunchFolderGroupItem(folderItem, elevated, reportFailure ?? Status);
            return;
        }
        var member = FindMember(id) ?? _session.FindRecentSeedSource(id);
        if (member is null) { TraceInput("LaunchBlocked missing member"); return; }
        if (member is WeatherMember)
        {
            if (!elevated) _ = OpenWeatherAsync(id, origin: origin);
            return;
        }
        var entryPath = _session.ManagedEntryPath(member);
        if (entryPath is null) { TraceInput("LaunchBlocked no managed entry"); return; } // decoration has no activation
        if (elevated)
        {
            if (!File.Exists(entryPath))
            {
                (reportFailure ?? Status)(ProductStrings.Get("Wall.EntryMissing"));
                return;
            }
            var localTarget = EntryLauncher.ResolveLocalTarget(entryPath, _session.LinkFiles);
            if (localTarget is null || Directory.Exists(localTarget) || !MemberContextMenuRules.IsExecutablePath(localTarget))
            {
                (reportFailure ?? Status)(ProductStrings.Get("Wall.AdminNotExecutable"));
                return;
            }
        }
        var result = elevated ? _launcher.LaunchElevated(entryPath)
            : _launcher.Launch(entryPath);
        TraceInput($"LaunchResult outcome={result.Outcome} reason={result.FailureReason}");
        if (result.Outcome != LaunchOutcome.Launched)
        {
            AppLog.Warn("EntryLaunch", $"outcome={result.Outcome} reason={result.FailureReason}");
            (reportFailure ?? Status)(result.Outcome switch
            {
                LaunchOutcome.EntryMissing => ProductStrings.Get("Wall.EntryMissing"),
                LaunchOutcome.ElevatedDeclined => ProductStrings.Get("Wall.ElevationDeclined"),
                _ => ProductStrings.Get("Wall.LaunchFailed"),
            });
        }
        else
        {
            _session.QueueSuccessfulLaunch(id);
            AutomaticHideRequested?.Invoke(0);
            QueueRecentUsageSave();
        }
    }

    private void ShowMemberLocation(string id, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked) return;
        if (_recentlyAddedEntries.TryGetValue(id, out var recent))
        {
            RevealRecentlyAddedLocation(recent, origin);
            return;
        }
        if (_folderGroups?.TryResolveItem(id, out var folderItem) == true)
        {
            RevealFolderGroupItemLocation(folderItem, origin);
            return;
        }
        if ((FindMember(id) ?? _session.FindRecentSeedSource(id)) is not { } member) return;
        var entryPath = _session.ManagedEntryPath(member);
        if (entryPath is null) return;
        var result = _launcher.RevealInExplorer(entryPath, _session.LinkFiles);
        if (result.Outcome != LaunchOutcome.Launched)
        {
            AppLog.Warn("EntryLocation", $"outcome={result.Outcome} reason={result.FailureReason}");
            ReportWallStatus(result.Outcome == LaunchOutcome.EntryMissing
                ? ProductStrings.Get("Wall.EntryMissing")
                : ProductStrings.Get("Wall.LocationFailed"), origin);
        }
    }

    private readonly record struct ResolvedMemberMenuTarget(
        MemberContextMenuCapabilities Capabilities,
        string? LocalTargetPath,
        string? PackageFamilyName,
        bool HasEntry,
        bool EntryExists,
        string? PackageFullName = null,
        string? DisplayName = null)
    {
        internal static readonly ResolvedMemberMenuTarget Empty = new(
            MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
                MemberContextMenuScope.PinnedWall, HasEntry: false, EntryExists: false, IsPinned: false)),
            null, null, false, false);
    }

    private MemberContextMenuCapabilities ResolveMemberMenuCapabilities(WallMember member, MemberContextMenuScope scope) =>
        ResolveMemberMenuTarget(member, scope).Capabilities;

    private ResolvedMemberMenuTarget ResolveMemberMenuTarget(WallMember member, MemberContextMenuScope scope)
    {
        if (member.Entry is null && _recentlyAddedEntries.TryGetValue(member.Id, out var recentEntry))
            return ResolveRecentlyAddedMenuTarget(recentEntry, isPinned: CanPinWallMember(member) == false);
        if (member.Entry is null && _folderGroups?.TryResolveItem(member.Id, out var folderItem) == true)
            return ResolveFolderGroupMenuTarget(member, folderItem);
        return ResolveManagedMemberMenuTarget(member, scope);
    }

    private ResolvedMemberMenuTarget ResolveMemberMenuTarget(string id)
    {
        if (_recentlyAddedEntries.TryGetValue(id, out var recentEntry))
            return ResolveRecentlyAddedMenuTarget(recentEntry, isPinned: false);
        if (_folderGroups?.TryResolveItem(id, out var folderItem) == true)
            return ResolveFolderGroupMenuTarget(null, folderItem);
        if (FindMember(id) is { } member)
            return ResolveManagedMemberMenuTarget(member, MemberContextMenuScope.PinnedWall);
        if (_session.FindRecentSeedSource(id) is { } seed)
            return ResolveManagedMemberMenuTarget(seed, MemberContextMenuScope.RecentlyUsed);
        return ResolvedMemberMenuTarget.Empty;
    }

    private ResolvedMemberMenuTarget ResolveFolderGroupMenuTarget(WallMember? member, FolderItemResolution item)
    {
        var safe = _folderGroups?.IsSafeChildPath(item.GroupId, item.FullPath) == true;
        var exists = safe && (item.IsDirectory ? Directory.Exists(item.FullPath) : File.Exists(item.FullPath));
        string? localTarget = null;
        var localTargetIsDirectory = false;
        if (exists)
        {
            if (!item.IsDirectory && Path.GetExtension(item.FullPath).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                localTarget = ResolveExistingLocalTarget(item.FullPath) ?? item.FullPath;
                localTargetIsDirectory = Directory.Exists(localTarget);
            }
            else
            {
                localTarget = item.FullPath;
                localTargetIsDirectory = item.IsDirectory;
            }
        }
        var isPinned = member is not null && CanPinWallMember(member) == false;
        var capabilities = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.FolderGroup,
            HasEntry: true,
            EntryExists: exists,
            IsPinned: isPinned,
            HasImageGallery: false,
            LocalTargetPath: localTarget,
            LocalTargetIsDirectory: localTargetIsDirectory,
            IsUrl: !item.IsDirectory && Path.GetExtension(item.FullPath).Equals(".url", StringComparison.OrdinalIgnoreCase)));
        return new(capabilities, exists ? item.FullPath : null, null, HasEntry: true, EntryExists: exists);
    }

    private void LaunchFolderGroupItem(FolderItemResolution item, bool elevated, Action<string> reportFailure)
    {
        if (_folderGroups?.IsSafeChildPath(item.GroupId, item.FullPath) != true ||
            !(item.IsDirectory ? Directory.Exists(item.FullPath) : File.Exists(item.FullPath)))
        {
            reportFailure(ProductStrings.Get("Wall.EntryMissing"));
            return;
        }
        if (elevated)
        {
            var resolved = !item.IsDirectory && Path.GetExtension(item.FullPath).Equals(".lnk", StringComparison.OrdinalIgnoreCase)
                ? ResolveExistingLocalTarget(item.FullPath)
                : item.FullPath;
            if (resolved is null || Directory.Exists(resolved) || !MemberContextMenuRules.IsExecutablePath(resolved))
            {
                reportFailure(ProductStrings.Get("Wall.AdminNotExecutable"));
                return;
            }
        }
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(item.FullPath)
            {
                UseShellExecute = true,
            };
            if (elevated) startInfo.Verb = "runas";
            using var process = System.Diagnostics.Process.Start(startInfo);
            AutomaticHideRequested?.Invoke(0);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            reportFailure(ProductStrings.Get("Wall.ElevationDeclined"));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppLog.Warn("FolderGroupLaunch", ex.Message);
            reportFailure(ProductStrings.Get("Wall.LaunchFailed"));
        }
    }

    private void RevealFolderGroupItemLocation(FolderItemResolution item, SecondaryWallWindow? origin)
    {
        if (_folderGroups?.IsSafeChildPath(item.GroupId, item.FullPath) != true ||
            !(item.IsDirectory ? Directory.Exists(item.FullPath) : File.Exists(item.FullPath)))
        {
            ReportWallStatus(ProductStrings.Get("Wall.EntryMissing"), origin);
            return;
        }
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            {
                UseShellExecute = true,
                Arguments = $"/select,\"{item.FullPath}\"",
            });
            AutomaticHideRequested?.Invoke(0);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppLog.Warn("FolderGroupLocation", ex.Message);
            ReportWallStatus(ProductStrings.Get("Wall.LocationFailed"), origin);
        }
    }

    private ResolvedMemberMenuTarget ResolveManagedMemberMenuTarget(WallMember member, MemberContextMenuScope scope)
    {
        var isPinned = scope == MemberContextMenuScope.PinnedWall || CanPinWallMember(member) == false;
        var hasEntry = member.Entry is not null;
        var entryPath = _session.ManagedEntryPath(member);
        var entryExists = hasEntry && entryPath is not null && File.Exists(entryPath);
        var isUrl = member.Entry?.Kind == ManagedEntryKind.Url;
        string? localTarget = null;
        var localTargetIsDirectory = false;
        string? packageFamilyName = null;
        var isRecycleBin = false;
        var isThisPc = false;

        if (entryExists && !isUrl && entryPath is not null)
        {
            localTarget = EntryLauncher.ResolveLocalTarget(entryPath, _session.LinkFiles);
            if (localTarget is not null)
                localTargetIsDirectory = Directory.Exists(localTarget);
            else if (member.Entry?.Kind == ManagedEntryKind.Lnk)
            {
                var shellName = ResolveShellParsingName(member, entryPath);
                isRecycleBin = MemberContextMenuRules.IsRecycleBinTarget(member.TargetInput) ||
                    MemberContextMenuRules.IsRecycleBinTarget(shellName);
                isThisPc = !isRecycleBin && (MemberContextMenuRules.IsThisPcTarget(member.TargetInput) ||
                    MemberContextMenuRules.IsThisPcTarget(shellName));
                if (!isRecycleBin && !isThisPc)
                    packageFamilyName = ResolvePackagedFamilyName(member, entryPath);
            }
        }

        var isRecycleBinFull = isRecycleBin && SystemRecycleBin.IsFull() == true;
        var packageFullName = TryFindRemovablePackageFullName(packageFamilyName);
        var isInstalledDesktopApp = !isUrl && packageFamilyName is null && !localTargetIsDirectory &&
            IsInstalledDesktopAppPath(localTarget);
        var capabilities = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: scope,
            HasEntry: hasEntry,
            EntryExists: entryExists,
            IsPinned: isPinned,
            HasImageGallery: member.Images.Kind == MemberImageSourceKind.Folder,
            LocalTargetPath: localTarget,
            LocalTargetIsDirectory: localTargetIsDirectory,
            IsUrl: isUrl,
            PackageFamilyName: packageFamilyName,
            CanUninstallPackagedApp: packageFullName is not null,
            IsInstalledDesktopApp: isInstalledDesktopApp,
            IsRecycleBin: isRecycleBin,
            IsRecycleBinFull: isRecycleBinFull,
            IsThisPc: isThisPc));

        return new(capabilities, localTarget, packageFamilyName, hasEntry, entryExists, packageFullName,
            MemberPresentationRules.ResolveTitle(member));
    }

    private string? ResolveShellParsingName(WallMember member, string entryPath)
    {
        try
        {
            var fields = _session.LinkFiles.Read(entryPath);
            return !string.IsNullOrWhiteSpace(fields.ShellParsingName)
                ? fields.ShellParsingName
                : ShellItemCatalog.LinkTargetParsingName(entryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or
            ArgumentException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    private ResolvedMemberMenuTarget ResolveRecentlyAddedMenuTarget(NativeImportEntry entry, bool isPinned)
    {
        var isUrl = entry.Kind == NativeImportTarget.Uri || entry.Identity?.IsUrl == true;
        var packageFamilyName = isUrl ? null :
            MemberContextMenuRules.TryExtractPackageFamilyNameFromFullName(entry.PackageFullName) ??
            MemberContextMenuRules.TryExtractPackageFamilyName(entry.Identity?.AppsFolderApplicationId) ??
            MemberContextMenuRules.TryExtractPackageFamilyName(entry.AppSource?.ParsingName) ??
            MemberContextMenuRules.TryExtractPackageFamilyName(entry.Target);

        string? localTarget = null;
        var localTargetIsDirectory = false;
        if (!isUrl && packageFamilyName is null)
        {
            var candidate = entry.Kind switch
            {
                NativeImportTarget.Shortcut => ResolveExistingLocalTarget(entry.Target) ?? ResolveExistingLocalTarget(entry.SourcePath),
                NativeImportTarget.Path => ResolveExistingLocalTarget(entry.Target),
                _ => null,
            };
            if (candidate is not null)
            {
                localTarget = candidate;
                localTargetIsDirectory = Directory.Exists(candidate);
            }
        }

        var packageFullName = TryFindRemovablePackageFullName(packageFamilyName);
        var isInstalledDesktopApp = !isUrl && packageFamilyName is null && !localTargetIsDirectory &&
            (IsInstalledDesktopAppPath(localTarget) || !entry.Directory && !entry.TargetIsDirectory);
        var capabilities = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.RecentlyAdded,
            HasEntry: true,
            EntryExists: true,
            IsPinned: isPinned,
            HasImageGallery: false,
            LocalTargetPath: localTarget,
            LocalTargetIsDirectory: localTargetIsDirectory,
            IsUrl: isUrl,
            PackageFamilyName: packageFamilyName,
            CanUninstallPackagedApp: packageFullName is not null,
            IsInstalledDesktopApp: isInstalledDesktopApp));

        return new(capabilities, localTarget, packageFamilyName, HasEntry: true, EntryExists: true, packageFullName, entry.Name);
    }

    private string? ResolvePackagedFamilyName(WallMember member, string entryPath)
    {
        try
        {
            var fields = _session.LinkFiles.ReadWithIdList(entryPath, out var idList);
            if (!string.IsNullOrWhiteSpace(fields.TargetPath) || !fields.HasIdList) return null;
            if (!idList.IsEmpty &&
                NativeShellTargetSnapshot.ReadAppsFolderApplicationId(idList.Span) is { } pidlAppId &&
                MemberContextMenuRules.TryExtractPackageFamilyName(pidlAppId) is { } pidlFamily)
                return pidlFamily;
            if (MemberContextMenuRules.TryExtractPackageFamilyName(fields.ShellParsingName) is { } parsingFamily)
                return parsingFamily;
            if (MemberContextMenuRules.TryExtractPackageFamilyNameFromAppsFolderLaunchKey(_session.AppsFolderLaunchKey(member.Id)) is { } sessionFamily)
                return sessionFamily;
            return MemberContextMenuRules.TryExtractPackageFamilyName(ShellItemCatalog.LinkTargetParsingName(entryPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or
            ArgumentException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    private string? ResolveExistingLocalTarget(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        try
        {
            var path = Environment.ExpandEnvironmentVariables(rawPath.Trim());
            if (!Path.IsPathFullyQualified(path)) return null;
            path = LaunchIdentityService.NormalizePath(path);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var depth = 0; depth < 16; depth++)
            {
                if (!seen.Add(path)) return null;
                if (Directory.Exists(path)) return path;
                if (Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase)) return null;
                if (!Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                    return File.Exists(path) ? path : null;
                if (!File.Exists(path)) return null;
                var target = _session.LinkFiles.Read(path).TargetPath;
                if (string.IsNullOrWhiteSpace(target)) return null;
                target = Environment.ExpandEnvironmentVariables(target);
                if (!Path.IsPathFullyQualified(target)) return null;
                path = LaunchIdentityService.NormalizePath(target);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            COMException or NotSupportedException or InvalidDataException) { }
        return null;
    }

    private async Task OpenMemberAppSettingsAsync(string id, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked) return;
        var resolved = ResolveMemberMenuTarget(id);
        if (resolved.HasEntry && !resolved.EntryExists)
        {
            ReportWallStatus(ProductStrings.Get("Wall.EntryMissing"), origin);
            return;
        }
        if (!resolved.Capabilities.CanOpenAppSettings ||
            MemberContextMenuRules.BuildAppSettingsUri(resolved.PackageFamilyName) is not { } appUriText ||
            MemberContextMenuRules.BuildAppSettingsActivationArguments(resolved.PackageFamilyName) is not { } activationArgs)
        {
            ReportWallStatus(ProductStrings.Get("Wall.AppSettingsUnavailable"), origin);
            return;
        }
        try
        {
            var launched = false;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                var appUri = new Uri(appUriText);
                var support = await Windows.System.Launcher.QueryUriSupportAsync(appUri, Windows.System.LaunchQuerySupportType.Uri);
                if (support == Windows.System.LaunchQuerySupportStatus.Available)
                    launched = await Windows.System.Launcher.LaunchUriAsync(appUri);
                if (!launched)
                    launched = TryActivateAppSettingsPage(activationArgs);
            }
            else
            {
                // On Windows 10, ms-settings:appsfeatures-app?<PFN> falls back to the general Apps & features list.
                // Start menu opens the specific app's Advanced options page by activating Settings directly via COM.
                launched = TryActivateAppSettingsPage(activationArgs);
            }
            if (!launched)
            {
                AppLog.Warn("AppSettings", $"Direct activation failed for '{resolved.PackageFamilyName}', falling back to installed apps list.");
                launched = await Windows.System.Launcher.LaunchUriAsync(new Uri(MemberContextMenuRules.InstalledAppsSettingsUri));
            }
            if (_windowClosing || ShutdownStarted) return;
            if (launched) AutomaticHideRequested?.Invoke(0);
            else ReportWallStatus(ProductStrings.Get("Wall.AppSettingsUnavailable"), origin);
        }
        catch (Exception ex) when (ex is COMException or System.ComponentModel.Win32Exception or
            UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            AppLog.Warn("AppSettings", ex.GetType().Name);
            if (!_windowClosing && !ShutdownStarted)
                ReportWallStatus(ProductStrings.Get("Wall.AppSettingsUnavailable"), origin);
        }
    }

    private static bool TryActivateAppSettingsPage(string arguments)
    {
        IApplicationActivationManager? manager = null;
        try
        {
            manager = (IApplicationActivationManager)new ApplicationActivationManagerClass();
            var hr = manager.ActivateApplication(MemberContextMenuRules.SettingsAppUserModelId, arguments, 0, out _);
            if (hr >= 0) return true;
            AppLog.Warn("AppSettings", $"ActivateApplication returned 0x{hr:X8}");
            return false;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
        {
            AppLog.Warn("AppSettings", $"ActivateApplication failed: {ex.GetType().Name}");
            return false;
        }
        finally
        {
            if (manager is not null) Marshal.ReleaseComObject(manager);
        }
    }

    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication(
            [In, MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [In, MarshalAs(UnmanagedType.LPWStr)] string arguments,
            [In] uint options,
            [Out] out uint processId);
    }

    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManagerClass { }

    private (DateTimeOffset ObservedUtc, HashSet<string> Executables, HashSet<string> Directories)? _installedDesktopCache;

    private static string? TryFindRemovablePackageFullName(string? familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName)) return null;
        try
        {
            var manager = new Windows.Management.Deployment.PackageManager();
            foreach (var package in manager.FindPackagesForUserWithPackageTypes(string.Empty, familyName,
                Windows.Management.Deployment.PackageTypes.Main))
            {
                if (package.IsFramework || package.IsResourcePackage ||
                    OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && package.IsStub) continue;
                if (package.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System) continue;
                if (!string.IsNullOrWhiteSpace(package.Id?.FullName)) return package.Id.FullName;
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { }
        return null;
    }

    private bool IsInstalledDesktopAppPath(string? localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !MemberContextMenuRules.IsExecutablePath(localPath)) return false;
        var now = DateTimeOffset.UtcNow;
        if (_installedDesktopCache is not { } cache || now - cache.ObservedUtc > TimeSpan.FromSeconds(15))
            _installedDesktopCache = cache = ReadInstalledDesktopAppPaths(now);
        string normalized;
        try { normalized = Path.GetFullPath(localPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        if (cache.Executables.Contains(normalized)) return true;
        for (var dir = Path.GetDirectoryName(normalized); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            if (cache.Directories.Contains(Path.TrimEndingDirectorySeparator(dir))) return true;
        return false;
    }

    private static (DateTimeOffset ObservedUtc, HashSet<string> Executables, HashSet<string> Directories) ReadInstalledDesktopAppPaths(DateTimeOffset now)
    {
        var executables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (Microsoft.Win32.RegistryHive Hive, Microsoft.Win32.RegistryView View)[] roots = Environment.Is64BitOperatingSystem
            ? [(Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Default),
               (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64),
               (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry32)]
            : [(Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Default),
               (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Default)];
        foreach (var (hive, view) in roots)
        {
            try
            {
                using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var subkeyName in uninstall.GetSubKeyNames())
                {
                    using var entry = uninstall.OpenSubKey(subkeyName);
                    if (entry is null || entry.GetValue("DisplayName") is not string dn || string.IsNullOrWhiteSpace(dn)) continue;
                    if (entry.GetValue("DisplayIcon") is string icon && !string.IsNullOrWhiteSpace(icon))
                    {
                        var trimmed = icon.Trim();
                        var comma = trimmed.LastIndexOf(',');
                        if (comma >= 0 && int.TryParse(trimmed.AsSpan(comma + 1), out _)) trimmed = trimmed[..comma];
                        trimmed = Environment.ExpandEnvironmentVariables(trimmed.Trim().Trim('"'));
                        if (Path.IsPathFullyQualified(trimmed) && Path.GetExtension(trimmed).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                            try { executables.Add(Path.GetFullPath(trimmed)); } catch (ArgumentException) { }
                    }
                    if (entry.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                    {
                        var expanded = Environment.ExpandEnvironmentVariables(loc.Trim().Trim('"'));
                        if (Path.IsPathFullyQualified(expanded))
                        {
                            try
                            {
                                var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
                                if (Path.GetDirectoryName(dir) is not null && !string.Equals(Path.GetDirectoryName(dir), Path.GetPathRoot(dir), StringComparison.OrdinalIgnoreCase))
                                    directories.Add(dir);
                            }
                            catch (ArgumentException) { }
                        }
                    }
                    if (RecentDesktopAppRules.ExtractUninstallDirectory(
                        entry.GetValue("UninstallString") as string,
                        entry.GetValue("QuietUninstallString") as string) is { } uninstallDir)
                        directories.Add(Path.TrimEndingDirectorySeparator(uninstallDir));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return (now, executables, directories);
    }

    private async Task UninstallMemberAppAsync(string id, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked) return;
        var resolved = ResolveMemberMenuTarget(id);
        if (resolved.HasEntry && !resolved.EntryExists)
        {
            ReportWallStatus(ProductStrings.Get("Wall.EntryMissing"), origin);
            return;
        }
        if (!resolved.Capabilities.CanUninstallApp)
        {
            ReportWallStatus(ProductStrings.Get("Wall.AppSettingsUnavailable"), origin);
            return;
        }
        if (resolved.Capabilities.IsPackagedAppUninstall && !string.IsNullOrWhiteSpace(resolved.PackageFullName))
        {
            var appTitle = string.IsNullOrWhiteSpace(resolved.DisplayName) ? resolved.PackageFamilyName! : resolved.DisplayName;
            var confirmed = false;
            try
            {
                if (!await BeginModalAsync(origin)) return;
                var title = string.Format(ProductStrings.Get("Wall.UninstallConfirmTitle"), appTitle);
                var body = ProductStrings.Get("Wall.UninstallConfirmBody");
                var dialog = new RecycleBinConfirmationDialog(DialogOwner, title, body);
                ActiveDialog = dialog;
                confirmed = await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                AppLog.Warn("UninstallApp", ex.Message);
            }
            finally { EndModal(); }
            if (!confirmed || _windowClosing || ShutdownStarted) return;

            try
            {
                var manager = new Windows.Management.Deployment.PackageManager();
                var result = await manager.RemovePackageAsync(resolved.PackageFullName);
                if (_windowClosing || ShutdownStarted) return;
                if (result.IsRegistered || result.ExtendedErrorCode is not null && result.ExtendedErrorCode.HResult != 0)
                {
                    var detail = !string.IsNullOrWhiteSpace(result.ErrorText) ? result.ErrorText : result.ExtendedErrorCode?.Message ?? string.Empty;
                    AppLog.Warn("UninstallApp", $"MSIX removal failed: {detail}");
                    ReportWallStatus(string.Format(ProductStrings.Get("Wall.UninstallFailed"), appTitle), origin);
                }
                else
                {
                    var removeError = await RemoveUninstalledAppTilesAsync(id, resolved.PackageFamilyName);
                    if (_windowClosing || ShutdownStarted) return;
                    if (removeError is not null)
                        ReportWallStatus(removeError, origin);
                    else
                        ReportWallStatus(string.Format(ProductStrings.Get("Wall.UninstallSucceeded"), appTitle), origin, FeedbackKind.Information);
                }
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                AppLog.Warn("UninstallApp", ex.Message);
                if (!_windowClosing && !ShutdownStarted)
                    ReportWallStatus(string.Format(ProductStrings.Get("Wall.UninstallFailed"), appTitle), origin);
            }
            return;
        }

        // Standard Win32 desktop app: mirror Windows Start Menu (Control Panel on Win10, Installed Apps on Win11).
        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                var launched = await Windows.System.Launcher.LaunchUriAsync(new Uri(MemberContextMenuRules.InstalledAppsSettingsUri));
                if (_windowClosing || ShutdownStarted) return;
                if (launched) AutomaticHideRequested?.Invoke(0);
                else ReportWallStatus(ProductStrings.Get("Wall.AppSettingsUnavailable"), origin);
            }
            else
            {
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("control.exe", "appwiz.cpl")
                {
                    UseShellExecute = true,
                });
                AutomaticHideRequested?.Invoke(0);
            }
        }
        catch (Exception ex) when (ex is COMException or System.ComponentModel.Win32Exception or IOException or
            UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            AppLog.Warn("UninstallApp", ex.GetType().Name);
            if (!_windowClosing && !ShutdownStarted)
                ReportWallStatus(ProductStrings.Get("Wall.AppSettingsUnavailable"), origin);
        }
    }

    private async Task<string?> RemoveUninstalledAppTilesAsync(string invokedId, string? packageFamilyName)
    {
        if (_windowClosing || ShutdownStarted || !_hasDocument || _viewBlocked) return null;
        string? firstError = null;
        await QueueUserMutationAsync(() =>
        {
            if (_windowClosing || ShutdownStarted || !_hasDocument || _viewBlocked || PersistenceMutationBlocked)
                return Task.CompletedTask;
            var targets = CollectUninstalledWallMembers(invokedId, packageFamilyName);
            foreach (var member in targets)
            {
                if (FindMember(member.Id) is not { } current) continue;
                IReadOnlyList<EntryChange> removals = current.Entry is null ? [] : [new EntryChange.Remove(current.Id)];
                var error = Apply(new RemoveMemberAction(Document.Generation, current.Id), removals);
                if (error is not null)
                {
                    AppLog.Warn("UninstallApp", $"Failed to remove tile {current.Id}: {error}");
                    firstError ??= error;
                    break;
                }
            }
            RefreshRecentItemSnapshot(Document);
            return Task.CompletedTask;
        });
        QueueRecentAppsPreparation(programs: true, applications: true);
        return firstError;
    }

    private List<WallMember> CollectUninstalledWallMembers(string invokedId, string? packageFamilyName)
    {
        var matches = new List<WallMember>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (FindMember(invokedId) is { } direct && seen.Add(direct.Id))
            matches.Add(direct);
        if (string.IsNullOrWhiteSpace(packageFamilyName)) return matches;
        foreach (var member in Document.EnumerateAllMembers())
        {
            if (!seen.Add(member.Id) || member.Entry?.Kind != ManagedEntryKind.Lnk) continue;
            var entryPath = _session.ManagedEntryPath(member);
            if (entryPath is null || !File.Exists(entryPath)) continue;
            var family = ResolvePackagedFamilyName(member, entryPath);
            if (string.Equals(family, packageFamilyName, StringComparison.OrdinalIgnoreCase))
                matches.Add(member);
        }
        return matches;
    }

    private async Task OpenSystemPropertiesAsync(string id, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked) return;
        var resolved = ResolveMemberMenuTarget(id);
        if (!resolved.Capabilities.CanOpenSystemProperties) return;
        try
        {
            var launched = await Windows.System.Launcher.LaunchUriAsync(new Uri(MemberContextMenuRules.SystemAboutSettingsUri));
            if (_windowClosing || ShutdownStarted) return;
            if (launched) AutomaticHideRequested?.Invoke(0);
            else ReportWallStatus(ProductStrings.Get("Wall.LaunchFailed"), origin);
        }
        catch (Exception ex) when (ex is COMException or System.ComponentModel.Win32Exception or
            UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            AppLog.Warn("SystemProperties", ex.GetType().Name);
            if (!_windowClosing && !ShutdownStarted)
                ReportWallStatus(ProductStrings.Get("Wall.LaunchFailed"), origin);
        }
    }

    private async Task EmptySystemRecycleBinAsync(string id, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked) return;
        var resolved = ResolveMemberMenuTarget(id);
        if (!resolved.Capabilities.CanEmptyRecycleBin) return;
        var hr = -1;
        try
        {
            if (!await BeginModalAsync(origin, createDialogHost: false)) return;
            var hostWindow = (Window?)origin ?? this;
            var ownerHwnd = WinRT.Interop.WindowNative.GetWindowHandle(hostWindow);
            hr = await Task.Run(() => SystemRecycleBin.Empty(ownerHwnd));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            AppLog.Warn("EmptyRecycleBin", ex.Message);
        }
        finally { EndModal(); }

        if (!_windowClosing && !ShutdownStarted)
        {
            _recycleIconPending = true;
            ScheduleFollowedIconWork();
        }
    }

    private void OpenComputerManagement(string id, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked) return;
        var resolved = ResolveMemberMenuTarget(id);
        if (!resolved.Capabilities.CanOpenComputerManagement) return;
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("compmgmt.msc")
            {
                UseShellExecute = true,
            });
            AutomaticHideRequested?.Invoke(0);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or
            UnauthorizedAccessException or InvalidOperationException)
        {
            AppLog.Warn("ComputerManagement", ex.Message);
            ReportWallStatus(ProductStrings.Get("Wall.LaunchFailed"), origin);
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled) return;
        if (PersistenceInteractionBlocked) { e.Handled = true; return; }
        if (e.Key == Windows.System.VirtualKey.Escape && CancelDeferredGesturePress()) { e.Handled = true; return; }
        if (e.Key == Windows.System.VirtualKey.Escape && !_modal && _gesture.Phase == GesturePhase.Idle)
        {
            if (_resizing) CancelResize();
            else if (!WithinTextBox(e.OriginalSource as DependencyObject)) HandleSearchEscape();
            e.Handled = true;
            return;
        }
        if (e.Key == Windows.System.VirtualKey.Escape && _gesture.Phase != GesturePhase.Idle)
        {
            TerminateGesture();
            e.Handled = true;
        }
    }

    private static bool WithinTextBox(DependencyObject? source)
    {
        for (var node = source; node is not null;
             node = VisualTreeHelper.GetParent(node))
            if (node is TextBox) return true;
        return false;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_secondaryDrag is not null) return;
        var originalSource = e.OriginalSource as DependencyObject;
        if (SearchMemberView.ContainsInput(originalSource) || CalendarMemberView.ContainsInput(originalSource)) return;
        _tracedMovePointerId = 0;
        _tracedMovePhase = GesturePhase.Idle;
        TraceInput($"Press source={e.OriginalSource?.GetType().Name} pointer={e.Pointer.PointerId} phase={_gesture.Phase} left={e.GetCurrentPoint(Surface).Properties.IsLeftButtonPressed}");
        var continuing = CanContinueDrops;
        if (!continuing && _drops.Count == 0 && TryDeferGesturePress(e)) return;
        if ((!continuing && LayoutMutationBlocked) || _modal || _viewBlocked ||
            !e.GetCurrentPoint(Surface).Properties.IsLeftButtonPressed) return;
        try
        {
            if (_viewportTransition is { AutomaticHeight: true } or { ResizeSettlement: true }) StopViewportTransition();
            var point = e.GetCurrentPoint(Surface).Position;
            Point? screenStart = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
                TryGetResizeScreenPoint(e.GetCurrentPoint(WallRoot).Position, Scale, out var screenPoint)
                    ? screenPoint : null;
            var origin = AppWindow.Position;
            var pointerScrollStart = new Point(WallScroll.HorizontalOffset, WallScroll.VerticalOffset);
            var marginStart = new Point(WallScroll.Margin.Left, WallScroll.Margin.Top);
            var hit = Surface.Hit(point);
            TraceInput($"PressHit member={hit.MemberId} group={hit.GroupId} handle={hit.GroupHandle} x={point.X:F1} y={point.Y:F1}");
            if (hit.MemberId is null && !hit.GroupHandle || Settings.LayoutLocked && hit.GroupHandle) return;
            YieldDeferredReclamation();
            // Capture a complete settled frame in the ghost, including a flip interrupted by this press.
            _puzzles.SetGate(MemberCarouselGate.Gesture);
            StopViewportTransition();
            var geometry = Surface.Geometry ?? WallLayoutEngine.Measure(DropBasis, _metrics);
            var bounds = hit.MemberId is { } memberId
                ? geometry.Groups.SelectMany(g => g.Members).First(m => m.MemberId == memberId).Bounds
                : geometry.Groups.First(g => g.GroupId == hit.GroupId).Bounds;
            var offset = new Point(point.X - bounds.X, point.Y - bounds.Y);
            var ghost = Surface.CreateDragVisual(hit.MemberId, hit.GroupHandle ? hit.GroupId : null);
            _gestureScrollOffset = new(WallScroll.HorizontalOffset, WallScroll.VerticalOffset);
            var began = _gesture.Begin(e.Pointer.PointerId, point, offset, new Point(origin.X, origin.Y), ghost,
                hit.MemberId, hit.GroupHandle ? hit.GroupId : null);
            TraceInput($"Begin result={began} phase={_gesture.Phase}");
            if (_traceInput) TraceInput($"DragOrigin grab={offset.X:F1},{offset.Y:F1} window={origin.X},{origin.Y} bounds={bounds.X:F1},{bounds.Y:F1},{bounds.Width:F1},{bounds.Height:F1}");
            if (began)
            {
                _gesturePressTimestamp = e.GetCurrentPoint(Surface).Timestamp;
                _gestureThresholdDip = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse ? 3 : 7;
                _gestureScreenStart = screenStart;
                _gesturePointerScrollStart = pointerScrollStart;
                _gestureMarginStart = marginStart;
                BeginGestureFrames(geometry);
                UpdatePuzzleGate();
                for (var source = e.OriginalSource as DependencyObject;
                     source is not null && !ReferenceEquals(source, Surface);
                     source = VisualTreeHelper.GetParent(source))
                {
                    if (source is not Button button) continue;
                    button.ReleasePointerCapture(e.Pointer);
                    TraceInput("Released child Button capture for surface gesture");
                    break;
                }
                var captured = Surface.CapturePointer(e.Pointer);
                TraceInput($"Capture result={captured} phase={_gesture.Phase}");
                if (!captured)
                {
                    TerminateGesture();
                    Status(ProductStrings.Get("Wall.CaptureFailed"));
                }
            }
            else UpdatePuzzleGate();
        }
        catch (Exception ex) { RecoverGestureError(ex); }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            if (UpdateDeferredGesturePress(e)) return;
            if (_traceInput && e.GetCurrentPoint(Surface).Properties.IsLeftButtonPressed &&
                (_tracedMovePointerId != e.Pointer.PointerId || _tracedMovePhase != _gesture.Phase))
            {
                TraceInput($"Move source={e.OriginalSource?.GetType().Name} pointer={e.Pointer.PointerId} phase={_gesture.Phase}");
                _tracedMovePointerId = e.Pointer.PointerId;
                _tracedMovePhase = _gesture.Phase;
            }
            if (_gesture.Phase == GesturePhase.Idle || _gesture.PointerId != e.Pointer.PointerId) return;
            LatchGesturePointerHistory(e);
            _latestDragPoint = CommittedPointerPoint(e);
            _gesture.Advance(_latestDragPoint, _gestureThresholdDip);
            _dragInputPending = true;
            _performance.Input();
            EnsureFrameSubscription();
            QueueDragFrameWake();
        }
        catch (Exception ex) { RecoverGestureError(ex); }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            if (ReleaseDeferredGesturePress(e)) return;
            TraceInput($"Release source={e.OriginalSource?.GetType().Name} pointer={e.Pointer.PointerId} phase={_gesture.Phase}");
            if (_gesture.Phase == GesturePhase.Idle || _gesture.PointerId != e.Pointer.PointerId) return;
            if (!GestureSnapshotIsCurrent()) { TerminateGesture(); return; }
            _dragInputPending = false;
            LatchGesturePointerHistory(e);
            CompletePointerGesture(CommittedPointerPoint(e), e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse);
        }
        catch (Exception ex) { RecoverGestureError(ex); }
    }

    private void CompletePointerGesture(Point point, bool mouse)
    {
        _performance.Input();
        // Draw the release sample through the usual preview path and commit that proposal.
        ConsumeDragSample(point);
        var dragged = _gesture.Phase == GesturePhase.Dragging;
        var drop = dragged ? _gesture.Preview : null;
        var id = _gesture.MemberId;
        var before = _gestureDocument ?? Document;
        var action = _dropAction;
        TraceInput($"ReleaseDecision dragged={dragged} member={id} proposal={drop?.Proposal is not null}");
        TerminateGesture(restoreScroll: false, restoreView: drop?.Proposal is null);
        if (!dragged && id is not null) LaunchMember(id);
        SuppressMemberClick(id);
        if (!dragged) return;
        if (mouse) RestoreDropHover();
        if (drop is not { Proposal: not null })
        {
            AppLog.Warn("WallDrop", $"rejection={drop?.Rejection} detail={drop?.Detail}");
            Status(DescribeDropFailure(drop));
            return;
        }
        var pending = new WallDropPlan(before, drop, action.Action, action.Prepend);
        _performance.End("release", Surface.VisualCreationCount, Surface.GridCreationCount);
        if (pending.HasChange) EnqueueDrop(pending);
    }

    private void SuppressMemberClick(string? id)
    {
        _suppressClickMember = id;
        DispatcherQueue.TryEnqueue(() => _suppressClickMember = null);
    }

    private void LatchGesturePointerHistory(PointerRoutedEventArgs e)
    {
        if (_gesture.Phase != GesturePhase.Pressed || _gesture.PointerId != e.Pointer.PointerId) return;
        // Before the first drag preview the wall has not moved. These event-time
        // positions preserve an excursion even when the live cursor has returned.
        foreach (var sample in e.GetIntermediatePoints(Surface))
        {
            if (sample.Timestamp < _gesturePressTimestamp) continue;
            if (_gesture.Advance(sample.Position, _gestureThresholdDip)) break;
        }
        // Placement continues to use the real screen cursor below; historical
        // local points must never be combined with a window moved by a preview.
    }

    private Point CommittedPointerPoint(PointerRoutedEventArgs e)
    {
        // Resizing a bottom/right anchored preview can queue PointerMoved with coordinates
        // from before the native window move. Do not combine that old local point with
        // the new window origin: it fabricates movement while the mouse is stationary.
        if (_gestureScreenStart is { } start && GetCursorPos(out var cursor))
            return new Point(_gesture.Start.X + (cursor.X - start.X) / _gestureScale +
                WallScroll.HorizontalOffset - _gesturePointerScrollStart.X - WallScroll.Margin.Left + _gestureMarginStart.X,
                _gesture.Start.Y + (cursor.Y - start.Y) / _gestureScale +
                WallScroll.VerticalOffset - _gesturePointerScrollStart.Y - WallScroll.Margin.Top + _gestureMarginStart.Y);
        var local = e.GetCurrentPoint(Surface).Position;
        var origin = AppWindow.Position;
        return _gesture.ToCommittedPoint(local, new Point(origin.X, origin.Y), Scale);
    }

    private WallLayoutResult? CalculateDrop(Point point)
    {
        if (_gesture.MemberId is not null) return CalculateMemberDrop(point);
        var basis = _gestureDocument!;
        var geometry = _gestureGeometry!;
        var derivedLanes = Settings.FullScreen || Settings.ExpandColumns;
        var rightAnchor = !derivedLanes && Settings.AnchorCorner is AnchorCorner.TopRight or AnchorCorner.BottomRight;
        if (point.X < 0 || point.Y < 0 || point.X >= (derivedLanes ? Math.Max(geometry.WallWidth, WallScroll.ViewportWidth) : geometry.WallWidth) || point.Y >= (derivedLanes ? WallScroll.ViewportHeight : geometry.WallHeight))
            return InvalidDrop("Wall.OutsideWall");
        if (rightAnchor && point.X < _metrics.Margin)
        {
            if (basis.Columns >= 64)
                return InvalidDrop("Wall.OutsideLane");
            // Extending inward from a right anchor prepends a lane. The proposal still commits once
            // against the original generation, preserving every existing group/member identity.
            return _gesture.GroupId is { } movedGroup
                ? CachedDrop(new MoveGroupAction(basis.Generation, movedGroup, 0, 0), prepend: true) : null;
        }
        var lane = !derivedLanes && !rightAnchor && point.X >= geometry.WallWidth - _metrics.Margin ? basis.Columns :
            (int)Math.Floor((point.X - _metrics.Margin) / (_metrics.LaneWidth + _metrics.ColumnGap));
        lane = WallViewportPolicy.MapCreationLane(basis, lane);
        if (lane < 0 || lane >= 64 || !derivedLanes && lane > basis.Columns)
            return InvalidDrop("Wall.OutsideLane");
        if (_gesture.GroupId is { } groupId)
        {
            var before = geometry.Groups.Count(g => g.LaneIndex == lane && g.GroupId != groupId &&
                g.TitleBounds.Y + g.TitleBounds.Height / 2 < point.Y);
            return CachedDrop(new MoveGroupAction(basis.Generation, groupId, lane, before));
        }
        return null;
    }

    private WallLayoutResult? CalculateMemberDrop(Point point)
    {
        if (_gesture.MemberId is not { } memberId || _gestureMembers.GetValueOrDefault(memberId) is not { } member ||
            _memberDropSession is null) return null;
        var dragged = WallMemberDropResolver.DragBounds(new DipPoint(point.X, point.Y),
            new DipPoint(_gesture.GrabOffset.X, _gesture.GrabOffset.Y), member.LocalBounds.Size, _metrics);
        var slot = _memberDropSession.Snap(dragged);
        if (_memberDropSlot == slot) return _memberDropResult;
        _memberDropSlot = slot;
        return _memberDropResult = ResolveMemberDrop(slot, member);
    }

    private WallLayoutResult ResolveMemberDrop(WallMemberDropSlot slot, WallMember member)
    {
        var original = _gestureGeometry!;
        var basis = _gestureDocument!;
        var derivedLanes = Settings.FullScreen || Settings.ExpandColumns;
        var rightAnchor = !derivedLanes && Settings.AnchorCorner is AnchorCorner.TopRight or AnchorCorner.BottomRight;
        if (slot.Bounds.Row < 0)
            return InvalidDrop("Wall.OutsideWall");
        if (slot.LaneIndex == -1 && rightAnchor)
        {
            if (basis.Columns >= 64) return InvalidDrop("Wall.OutsideLane");
            if (slot.Bounds.Row == 0) return InvalidDrop("Wall.OutsideGroup");
            var prepend = new MoveMemberAction(basis.Generation, member.Id,
                slot.Bounds with { Row = slot.Bounds.Row - 1 }, null, 0, 0, _gesture.NewGroupId);
            return CachedDrop(prepend, prepend: true);
        }
        var availableLanes = derivedLanes
            ? Math.Max(basis.Columns, (int)Math.Floor((Math.Max(original.WallWidth, WallScroll.ViewportWidth) -
                2 * _metrics.Margin + _metrics.ColumnGap) / (_metrics.LaneWidth + _metrics.ColumnGap)))
            : basis.Columns + (rightAnchor ? 0 : 1);
        if (slot.LaneIndex < 0 || slot.LaneIndex >= 64 || slot.LaneIndex >= availableLanes)
            return InvalidDrop("Wall.OutsideLane");
        var lane = WallViewportPolicy.MapCreationLane(basis, slot.LaneIndex);
        var action = _memberDropSession!.Resolve(slot with { LaneIndex = lane });
        if (_traceInput)
        {
            TraceInput($"MemberDrop grid={slot.LaneIndex}:{slot.Bounds.Column},{slot.Bounds.Row},{slot.Bounds.Width},{slot.Bounds.Height} target={action.TargetGroupId ?? action.NewGroupId} new={action.TargetGroupId is null} local={action.TargetBounds.Column},{action.TargetBounds.Row}");
        }
        if (action.TargetGroupId is { } targetId && _gestureGroups.TryGetValue(targetId, out var destination) &&
            !destination.Members.Any(other => other.Id == member.Id))
        {
            if (destination.IsAutomatic) return InvalidDrop("Wall.OutsideGroup");
            var desired = GestureLaunchIdentity(member);
            if (desired is not null && destination.Members.Any(other => other.Id != member.Id && GestureLaunchIdentity(other) == desired))
                return InvalidDrop("Wall.DropDuplicate");
        }
        if (action.TargetBounds.Column < 0 || action.TargetBounds.Right > 8 || action.TargetBounds.Row < 0)
            return InvalidDrop("Wall.OutsideGroup");
        return CachedDrop(action);
    }

    private readonly Dictionary<string, WallLayoutResult> _invalidDrops = new(StringComparer.Ordinal);
    private WallLayoutResult InvalidDrop(string reasonKey)
    {
        if (!_invalidDrops.TryGetValue(reasonKey, out var result))
            _invalidDrops.Add(reasonKey, result = new(null, WallRejection.InvalidAction, reasonKey));
        return result;
    }

    private string DescribeDropFailure(WallLayoutResult? result)
    {
        if (result?.Detail is { } detail)
        {
            if (detail == "LAYOUT_LOCKED") return ProductStrings.Get("Wall.LayoutLocked");
            if (detail == "CONTENT_TOO_LARGE" || detail.StartsWith("GROUP_TOO_TALL:", StringComparison.Ordinal) ||
                detail.StartsWith("MEMBER_TOO_TALL:", StringComparison.Ordinal)) return ViewportFailure(result);
            if (_invalidDrops.TryGetValue(detail, out var local) && ReferenceEquals(local, result))
                return string.Format(ProductStrings.Get("Wall.DropFailed"), ProductStrings.Get(detail));
        }
        return string.Format(ProductStrings.Get("Wall.DropFailed"),
            ProductStrings.WallRejectionReason(result?.Rejection ?? WallRejection.None));
    }

    private void ClearMemberDropNotice()
    {
        if (_memberDropNotice is not { } message) return;
        _memberDropNotice = null;
        if (_statusOverlay.Text == message) ClearTransientStatus();
    }

    private void DrawGhost(Point point)
    {
        var visual = _gesture.GhostVisual;
        if (visual is null) return;
        var ghost = _gesture.GhostHost;
        if (ghost is null)
        {
            ghost = CreateDragGhost(visual);
            _gesture.SetGhostHost(ghost);
        }
        point = ContentToViewport(point);
        PositionGhost(ghost, point.X - _gesture.GrabOffset.X,
            point.Y - (_gesture.GroupId is null ? _gesture.GrabOffset.Y : 12));
    }

    private Border CreateDragGhost(FrameworkElement visual)
    {
        var ghost = new Border
        {
            Width = visual.Width,
            Height = visual.Height,
            CornerRadius = WallCornerStyle.Corners(Document.Settings.VisualStyle),
            Child = visual,
            RenderTransform = new TranslateTransform(),
        };
        DragOverlay.Children.Add(ghost);
        return ghost;
    }

    private void TerminateGesture(bool restoreScroll = true, bool restoreView = true)
    {
        CancelDeferredGesturePress();
        if (_gesture.Phase == GesturePhase.Idle) return;
        TraceInput($"End phase={_gesture.Phase} member={_gesture.MemberId} group={_gesture.GroupId}");
        _dragInputPending = false;
        _gestureScreenStart = null;
        ClearGhostComposition();
        var wasDragging = _gesture.End();
        ClearMemberDropNotice();
        _dropCache.Clear(); _gestureDocument = null; _gestureGeometry = null; _drawnDrop = null;
        _memberDropSession = null; _memberDropSlot = null; _memberDropResult = null;
        StopFrameSubscriptionIfIdle();
        if (restoreView) _performance.End("cancel-or-click", Surface.VisualCreationCount, Surface.GridCreationCount);
        UpdatePuzzleGate();
        try { Surface.ReleasePointerCaptures(); }
        catch (Exception) { /* End already made capture loss idempotent. */ }
        DragOverlay.Children.Clear();
        if (restoreScroll) RestoreScrollPosition(_gestureScrollOffset);
        try
        {
            if (wasDragging && restoreView && !_viewBlocked)
            {
                var basis = DropBasis;
                var geometry = WallLayoutEngine.Measure(basis, _metrics);
                if (!basis.Settings.FullScreen && Surface.Geometry?.WallHeight != geometry.WallHeight)
                    Surface.BeginAutomaticHeightPresentation();
                Surface.Render(basis, geometry);
                Surface.RefreshClocks(_clock.UtcNow);
                ApplyViewport(basis, geometry, animateMode: false, animateHeight: true);
            }
            Surface.ShowDragCue(null, false);
            ResumeEnvironmentAdaptation();
        }
        catch (Exception ex)
        {
            BlockView(string.Format(ProductStrings.Get("Wall.GestureViewFailed"), ex.Message), retry: true);
        }
    }

    private void RecoverGestureError(Exception error)
    {
        TraceInput($"GestureError {error.GetType().Name}: {error.Message}");
        TerminateGesture();
        _performance.End("error", Surface.VisualCreationCount, Surface.GridCreationCount);
        UpdatePuzzleGate();
        if (!_viewBlocked) Status(string.Format(ProductStrings.Get("Wall.GestureFailed"), error.Message));
    }

    private void TraceInput(string message)
    {
        if (BackdropTrace.Enabled)
        {
            // The narrow backdrop trace must not turn every input event into IO
            // or synchronously flush the background logger during a transition.
            if (message.StartsWith("Backdrop", StringComparison.Ordinal) || message.StartsWith("Activated ", StringComparison.Ordinal))
                BackdropTrace.Write($"{message} generation={_snapshotGeneration}");
            return;
        }
        if (!_traceInput && !AppLog.IsTraceEnabled("Phase2Input")) return;
        AppLog.Trace("Phase2Input", message);
        AppLog.Flush();
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint parameter, out WorkAreaRect rect, uint flags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out WorkAreaRect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hwnd, out WorkAreaRect rect);
    [StructLayout(LayoutKind.Sequential)]
    private struct WorkAreaRect { public int Left; public int Top; public int Right; public int Bottom; }
}
