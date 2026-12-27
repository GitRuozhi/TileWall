using Microsoft.UI.Xaml;
using TileWall.ApplicationModel.LiveTiles;
using TileWall.ApplicationModel.Notifications;
using TileWall.Core.Settings;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Shell;
using TileWall.Shell.Interop;
using TileWall.Views;
using Windows.Graphics;

namespace TileWall.ApplicationModel;

/// <summary>The single owner of process resources, visibility decisions and settings side effects.</summary>
internal sealed partial class WallApplicationLifetime : IWallShowHost, IExitHost
{
    private readonly MainWindow _window;
    private readonly ShellMessageHost _host;
    private readonly LaunchCommandChannel _launchChannel;
    private readonly SingleInstanceGate _instance;
    private readonly RuntimeScope _scope;
    private ShellNotifyIconHost? _tray;
    private readonly ExplorerAddNotification _notifications;
    private readonly GlobalHotKeyRegistrar _hotKey;
    private readonly GlobalHotKeyRegistrar _secondaryHotKey;
    private readonly LoginStartupController _login;
    private readonly Microsoft.UI.Xaml.Application _application;
    private readonly WallShowMachine _show;
    private readonly ExitCoordinator _exit;
    private readonly WeatherRefreshCoordinator _weather;
    private readonly LiveTileCoordinator _liveTiles;
    private readonly ToastNotificationCoordinator _toastNotifications;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _notificationPromptTimer;
    private readonly Queue<(ExplorerAddMessage Message, SecondaryWallWindow? Origin, double? RasterizationScale)> _pendingAdds = new();
    private int _queuedPaths;
    private bool? _loginEnabled;
    private bool _settingsBusy;
    private int _hotKeyRecordingSlots;
    private int _pausedHotKeySlots;
    private bool _hotKeyRecording => _hotKeyRecordingSlots != 0;
    private string? _hotKeyError, _secondaryHotKeyError;
    private bool _exitPending;
    private bool _resetRequested;
    private bool _tearingDown;
    private bool _started;
    private bool _startRequestedDuringStartup;
    private Task? _startup;
    private bool _showWhenStarted;
    private bool _drainQueued;
    private Task? _addDrain;
    private CancellationTokenSource? _addPreparation;
    private bool _inAddSequence;
    private int _addSucceeded, _addFailed, _addCount;
    private string? _lastAddFailure;
    private bool _addTruncated;
    private bool _displayPowerSubscribed;

    public WallApplicationLifetime(RuntimeScope scope, SingleInstanceGate instance,
        Microsoft.UI.Xaml.Application application)
    {
        _instance = instance;
        _scope = scope;
        _application = application;
        _host = new ShellMessageHost(scope.ShellWindowName);
        _host.ActivateRequested += () => Request(WallShowTrigger.Show);
        _hotKey = new GlobalHotKeyRegistrar(_host, 1);
        _secondaryHotKey = new GlobalHotKeyRegistrar(_host, 2);
        _login = new LoginStartupController(scope);
        _window = new MainWindow(scope);
        _weather = new WeatherRefreshCoordinator(_window.DispatcherQueue, scope.DataRoot);
        _window.ConnectWeather(_weather);
        _liveTiles = new LiveTileCoordinator(_window.DispatcherQueue);
        _window.ConnectLiveTiles(_liveTiles);
        _toastNotifications = new ToastNotificationCoordinator(_window.DispatcherQueue);
        _window.ConnectToastNotifications(_toastNotifications);
        _notificationPromptTimer = _window.DispatcherQueue.CreateTimer();
        _notificationPromptTimer.Interval = TimeSpan.FromSeconds(3.5);
        _notificationPromptTimer.IsRepeating = false;
        _notificationPromptTimer.Tick += (_, _) => TryOfferSystemNotificationsPrompt();
        _window.ApplyPackageSettingsAsync = async (settings, includesLogin, commit) =>
            (await ApplySettingsAsync(settings, restoreDefaults: false, preparedBackground: null, commitPackage: commit,
                includesPackageLogin: includesLogin)).Error;
        _isTest = scope.IsTest;
        _taskbarActivation = new TaskbarActivationService(scope.DataRoot, scope.IsTest);
        _taskbarActivation.StateChanged += QueueTaskbarActivationState;
        _startReplacement = new StartReplacementService(generation => QueueStartReplacementToggle(generation), StartReplacementChannel.WindowsKey);
        _taskbarStartReplacement = new StartReplacementService(generation => QueueStartReplacementToggle(generation, taskbar: true), StartReplacementChannel.TaskbarButton)
        {
            TaskbarToggle = (generation, x, y) => QueueStartReplacementToggle(generation, new PointInt32(x, y), taskbar: true),
        };
        _startReplacement.Faulted += failure => QueueStartReplacementFault(failure);
        _taskbarStartReplacement.Faulted += failure => QueueStartReplacementFault(failure, taskbar: true);
        _systemStartInterception = new SystemStartMenuInterception(_window.DispatcherQueue, AcceptSystemStartRequest,
            OnInterceptedExplorerExited);
        _show = new WallShowMachine(WallShowState.Hidden, this);
        _exit = new ExitCoordinator(this);
        _window.HideRequested += () => Request(WallShowTrigger.Hide);
        _window.AutomaticHideRequested += OnAutomaticHideRequested;
        _window.SettingsRequested += OpenSettingsFromWall;
        _window.TrustedWallOpened += () =>
        {
            if (!_started) return;
            _window.ScheduleImportPreparation(_host);
            _ = QueueExplorerMenuSynchronization();
            ScheduleUpdateCheck();
        };
        _window.DialogClosed += QueueAddDrain;
        _window.DialogClosed += QueueWindowsStartInvitation;
        _window.DialogClosed += ScheduleSystemNotificationsPrompt;
        _window.DialogClosed += TryPresentUpdateNotice;
        _window.WindowsStartInvitationReady += QueueWindowsStartInvitation;
        _window.ImportReadinessChanged += () =>
        {
            NoteHiddenMemoryActivity();
            QueueWindowsStartInvitation();
            ScheduleSystemNotificationsPrompt();
            TryPresentUpdateNotice();
            if (_window.CanProcessExternalImport) QueueAddDrain();
            if (_window.SettingsPersistenceBlocked &&
                (_started || _startRequestedDuringStartup || _taskbarStartReplacement.IsActive || _systemStartInterception.IsActive))
            {
                _ = StopInputForBlockedPersistenceAsync();
                SuspendTaskbarForBlockedPersistence();
            }
        };
        _window.DialogOpened += () =>
        {
            _notificationPromptTimer.Stop();
            CancelHiddenMemoryCollection();
            CancelDisplaySummon();
            if (!_window.SecondaryModalActive) _show.Request(WallShowTrigger.Show);
        };
        _window.AppWindow.Closing += (sender, e) =>
        {
            if (_tearingDown) return;
            e.Cancel = true;
            RequestExit();
        };
        _window.SecondaryExitRequested += RequestExit;
        _host.HotKeyPressed += HandleGlobalHotKey;
        _host.DisplayChanged += displayChanged =>
        {
            _taskbarStartReplacement.InvalidateButtons();
            _window.RefreshMicaWallpaperEnvironment(displayChanged);
            _window.QueueEnvironmentRefresh(observeDisplay: true);
            QueueTaskbarEnvironmentRefresh();
            _window.DispatcherQueue.TryEnqueue(RefreshOpenedDisplays);
        };
        _host.TaskbarCreated += TaskbarExplorerRecreated;
        _host.TaskbarCreated += QueueTaskbarStartReplacementRecovery;
        _host.TaskbarCreated += QueueSystemStartRecovery;
        _host.AcceptPaths = ReceiveAdd;
        _host.ExitRequested += RequestExit;
        _window.AcceptDroppedPaths = ReceiveAdd;
        _hotKey.RegistrationChanged += UpdateTray;
        _secondaryHotKey.RegistrationChanged += UpdateTray;
        _notifications = new ExplorerAddNotification(scope.IsTest, () =>
            _window.DispatcherQueue.TryEnqueue(() => Request(WallShowTrigger.Show)));
        try
        {
            Microsoft.Windows.System.Power.PowerManager.DisplayStatusChanged += OnDisplayStatusChanged;
            _displayPowerSubscribed = true;
        }
        catch (Exception ex) { AppLog.Warn("DisplayEnvironment", $"Display power subscription unavailable: {ex.Message}"); }
        _launchChannel = new(scope.ShellWindowName, QueueLaunchCommandAsync);
    }

    internal static bool IsSessionDisplayOn()
    {
        try
        {
            return Microsoft.Windows.System.Power.PowerManager.DisplayStatus is
                Microsoft.Windows.System.Power.DisplayStatus.On or Microsoft.Windows.System.Power.DisplayStatus.Dimmed;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void OnDisplayStatusChanged(object? sender, object args)
    {
        var on = IsSessionDisplayOn();
        _window.DispatcherQueue.TryEnqueue(() => _window.EnvironmentDisplayPowerChanged(on));
    }

    public Task StartAsync(StartupIntent intent) => _startup ??= StartCoreAsync(intent);

    internal string DiagnosticStateSummary
    {
        get
        {
            var started = System.Threading.Volatile.Read(ref _started);
            var exiting = System.Threading.Volatile.Read(ref _exitPending);
            var tearingDown = System.Threading.Volatile.Read(ref _tearingDown);
            var modal = _window.ModalActiveSnapshot;
            return $"started={started} exiting={exiting} tearingDown={tearingDown} modal={modal}";
        }
    }

    private async Task StartCoreAsync(StartupIntent intent)
    {
        try
        {
            _automaticMenuHandoffPending = !intent.Background && intent.Add is null && !intent.NotificationActivation;
            _notifications.Register(intent.NotificationActivation);
            await RecoverPreviousTaskbarAsync();
            if (_exitPending || _tearingDown) return;
            // No Activate/Show is needed to open the committed session or register process resources.
            var command = intent.Launch;
            var hasCommand = command?.NeedsDelivery == true;
            await _window.InitializeSessionAsync(_showWhenStarted || !hasCommand && !intent.Background && intent.Add is null);
            if (_exitPending || _tearingDown) return;
            QueueTaskbarEnvironmentRefresh();
            ProductStrings.ApplyLanguage(_window.Settings.LanguageMode);
            _window.RefreshAppearance();
            _window.RefreshProductStrings();
            // A settled wall session can handle taskbar clicks while the unrelated startup work continues.
            await InitializeStartReplacementAsync(taskbar: true);
            await InitializeSystemStartInterceptionAsync();
            if (_exitPending || _tearingDown) return;
            await QueueExplorerMenuSynchronization();
            if (_exitPending || _tearingDown) return;
            RestoreCommittedHotKeys();
            var login = await _login.ReadAsync();
            _loginEnabled = login.Enabled;
            await InitializeStartReplacementAsync(taskbar: false);
            _updateStartupTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            _started = true;
            if (_exitPending || _tearingDown) return;
            InitializeTray();
            QueueAddDrain();
            if (intent.Add is { } add) ReceiveAdd(add);
            // External adds use the same background lifetime as login startup;
            // only an explicit show request may bring that cold start forward.
            if (hasCommand)
            {
                var result = await ExecuteLaunchCommandAsync(command!);
                if (result.Code != 0)
                {
                    Environment.ExitCode = LaunchConsole.Report(result);
                    if (!_showWhenStarted && !_startRequestedDuringStartup) RequestExit();
                }
                if (_showWhenStarted && (result.Code != 0 || command!.Action == LaunchAction.Background))
                    Request(WallShowTrigger.Show);
            }
            else if (_showWhenStarted || !_startRequestedDuringStartup && !intent.Background && intent.Add is null)
                Request(WallShowTrigger.Show);
            if (_startRequestedDuringStartup) QueueWindowsStartInvitation();
            if (!_hotKey.IsRegistered && !_secondaryHotKey.IsRegistered) _window.ShowStatus(ProductStrings.Get("Wall.HotKeyUnavailable"));
            if (login.Error is not null) _window.ShowStatus(login.Error);
            if (_startReplacementError is not null) _window.ShowStatus(_startReplacementError);
            if (_taskbarStartReplacementError is not null) _window.ShowStatus(_taskbarStartReplacementError);
            UpdateTray();
            ScheduleUpdateCheck();
            _window.StartRecentUsageCleanup();
            _window.ScheduleImportPreparation(_host);
            if (intent.Background || intent.Add is not null) ScheduleHiddenMemoryCollection();
        }
        catch (OperationCanceledException) when (_exitPending) { }
        catch (Exception ex)
        {
            AppLog.Error("Startup", ex.ToString());
            if (intent.Launch is not null)
                Environment.ExitCode = LaunchConsole.Report(new(1, "TileWall could not start."));
            // Startup may already own image/cache/storage work. Use the same
            // queued, asynchronous drain as every other exit route.
            RequestExit();
        }
    }

    private void Request(WallShowTrigger trigger, PointInt32? point = null, DisplayMonitor? commandDisplay = null,
        DisplaySummonScope scope = DisplaySummonScope.Preference, bool startEntry = false, nint focusLossTarget = 0)
    {
        if (_tearingDown || _exitPending) return;
        _systemStartDismissal = null;
        if (trigger != WallShowTrigger.Hide) CancelHiddenMemoryCollection();
        if (!_started)
        {
            if (startEntry) _startRequestedDuringStartup = true;
            else if (trigger != WallShowTrigger.Hide || !_startRequestedDuringStartup)
            {
                if (trigger != WallShowTrigger.Hide) _showWhenStarted = true;
                return;
            }
        }
        if (_window.ModalActive)
        {
            if (trigger != WallShowTrigger.Hide) _window.FocusTopSession();
            return;
        }
        if (trigger != WallShowTrigger.Hide)
        {
            var display = commandDisplay?.Id ?? DisplayAt(point);
            if (trigger == WallShowTrigger.Toggle && !_window.Settings.MultiDisplaySummon &&
                _show.State == WallShowState.Visible && display != _requestedDisplay)
                trigger = WallShowTrigger.Show;
            _requestedDisplay = display;
            _displaySummonScope = scope;
            if (_pendingUpdateNotice is not null) _updateNoticeArmed = true;
        }
        else if (focusLossTarget != 0 && _systemStartInterception.IsActive && _show.State == WallShowState.Visible)
            _systemStartDismissal = (focusLossTarget, Environment.TickCount64, _requestedDisplay);
        _show.Request(trigger);
    }

    private void OpenSettings() => ObserveTask(OpenLaunchPageAsync(LaunchAction.Settings), "OpenSettings");

    private void OpenSettingsFromWall(SecondaryWallWindow? origin) =>
        ObserveTask(OpenLaunchPageAsync(LaunchAction.Settings, origin), "OpenSettings");

    private static void ObserveTask(Task task, string category)
    {
        _ = ObserveAsync(task, category);

        static async Task ObserveAsync(Task pending, string scope)
        {
            try { await pending; }
            catch (Exception ex) { AppLog.Error(scope, ex.ToString()); }
        }
    }

    private void QueueWindowsStartInvitation()
    {
        bool CanOffer() => _started && !_exitPending && !_tearingDown && _displaySummonRequest is null &&
            _show.State == WallShowState.Visible && HasVisibleDisplay &&
            _window.HasPendingWindowsStartInvitation && !_window.ModalActive;
        if (!CanOffer()) return;
        _notificationPromptTimer.Stop();
        _window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (CanOffer()) _ = _window.OfferWindowsStartImportAsync(_window.VisibleSecondaryWall(_requestedDisplay));
        });
    }

    private bool CanOfferSystemNotificationsPrompt() =>
        _started && !_exitPending && !_tearingDown && _displaySummonRequest is null &&
        _show.State == WallShowState.Visible && HasVisibleDisplay &&
        _window.HasPendingSystemNotificationsPrompt && !_window.ModalActive && _window.CanProcessExternalImport;

    private void ScheduleSystemNotificationsPrompt()
    {
        if (!CanOfferSystemNotificationsPrompt())
        {
            _notificationPromptTimer.Stop();
            return;
        }
        if (!_notificationPromptTimer.IsRunning)
            _notificationPromptTimer.Start();
    }

    private void TryOfferSystemNotificationsPrompt()
    {
        if (!CanOfferSystemNotificationsPrompt()) return;
        _ = _window.OfferSystemNotificationsPromptAsync(
            _window.VisibleSecondaryWall(_requestedDisplay),
            async accepted =>
            {
                var next = _window.Settings with
                {
                    SystemNotificationsEnabled = accepted,
                    SystemNotificationPromptDismissed = true,
                };
                await ApplySettingsAsync(next, restoreDefaults: false, preparedBackground: null);
            });
    }

    private bool ReceiveAdd(ExplorerAddMessage message) => ReceiveAdd(message, null);

    private bool ReceiveAdd(ExplorerAddMessage message, SecondaryWallWindow? origin)
    {
        if (_tearingDown || _exitPending) return false;
        if (_pendingAdds.Count + (_addPreparation is null ? 0 : 1) >= 64 || _queuedPaths + message.Paths.Count > 4096)
        {
            _window.DispatcherQueue.TryEnqueue(() =>
            {
                if (_tearingDown || _exitPending) return;
                ShowExternalAddStatus(origin, ProductStrings.Get("Wall.QueueFull"), transient: false);
                AppLog.Warn("ExternalAdd", "Add queue rejected an oversized/full batch.");
            });
            return false;
        }
        _pendingAdds.Enqueue((message, origin, origin?.RasterizationScale));
        NoteHiddenMemoryActivity();
        _queuedPaths += message.Paths.Count;
        QueueAddDrain();
        return true;
    }

    private void QueueAddDrain()
    {
        if (_drainQueued || _addDrain is { IsCompleted: false } || _pendingAdds.Count == 0 || _tearingDown || _exitPending) return;
        _drainQueued = _window.DispatcherQueue.TryEnqueue(DrainNextAdd);
    }

    private void DrainNextAdd()
    {
        _drainQueued = false;
        if (_addDrain is { IsCompleted: false }) return;
        var operation = DrainNextAddAsync();
        _addDrain = operation.IsCompleted ? null : operation;
    }

    private async Task DrainNextAddAsync()
    {
        if (!_started || _tearingDown || _exitPending || _pendingAdds.Count == 0) return;
        if (!_window.CanProcessExternalImport)
        {
            ShowExternalAddStatus(_pendingAdds.Peek().Origin,
                $"{ProductStrings.Get("Wall.PendingAdd")} ({_pendingAdds.Count})", transient: false);
            return;
        }
        var (message, origin, rasterizationScale) = _pendingAdds.Dequeue();
        if (!_inAddSequence)
        {
            _addSucceeded = _addFailed = _addCount = 0;
            _lastAddFailure = null;
            _addTruncated = false;
        }
        using var preparation = new CancellationTokenSource();
        _addPreparation = preparation;
        ExternalImportResult result;
        try { result = await _window.ImportExternalBatchAsync(message, rasterizationScale, preparation.Token); }
        catch (OperationCanceledException) when (preparation.IsCancellationRequested)
        {
            _inAddSequence = false;
            return;
        }
        catch (Exception ex)
        {
            AppLog.Warn("ExternalAdd", ex.ToString());
            result = new(string.Format(ProductStrings.Get("Import.Failed"), ex.Message), false, 0);
        }
        finally
        {
            _queuedPaths -= message.Paths.Count;
            if (ReferenceEquals(_addPreparation, preparation)) _addPreparation = null;
            _addDrain = null;
            NoteHiddenMemoryActivity();
        }
        if (result.Succeeded) { _addSucceeded++; _addCount += result.AddedCount; }
        else { _addFailed++; _lastAddFailure = result.Message; }
        _addTruncated |= message.Truncated;
        AppLog.Info("ExternalAdd", result.Message);
        var resultMessage = string.Format(ProductStrings.Get("Import.QueueResult"), _addSucceeded, _addFailed, _addCount)
            + (_lastAddFailure is null ? string.Empty : " " + _lastAddFailure)
            + (_addTruncated ? " " + ProductStrings.Get("Import.Truncated") : string.Empty);
        ShowExternalAddStatus(origin, resultMessage, transient: true);
        _inAddSequence = _pendingAdds.Count != 0;
        // ImportExternalBatchAsync returns a positive count only after the formal
        // commit succeeds. Notification delivery is outside that transaction.
        if (!_inAddSequence && !_exitPending && !_tearingDown && _addCount > 0)
            _notifications.ShowAdded(_addCount, _addFailed != 0 || _addTruncated);
        QueueAddDrain();
    }

    private void ShowExternalAddStatus(SecondaryWallWindow? origin, string message, bool transient)
    {
        if (origin?.IsVisible == true) origin.ShowStatus(message, FeedbackKind.Information);
        else if (transient) _window.ShowTransientStatus(message);
        else _window.ShowStatus(message);
    }
    private void InitializeTray()
    {
        var tray = new ShellNotifyIconHost(_host, Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"), _isTest);
        tray.ShowOrFocusRequested += () => Request(WallShowTrigger.Show);
        tray.SettingsRequested += OpenSettings;
        tray.ExitRequested += RequestExit;
        _tray = tray;
    }

    private void UpdateTray()
    {
        if (_tray is not { } tray) return;
        var available = new[] { _hotKey.CurrentGesture, _secondaryHotKey.CurrentGesture }
            .OfType<HotKeyGesture>().Select(gesture => gesture.ToDisplayString());
        var combinations = string.Join(" / ", available);
        tray.UpdateTooltip($"TileWall · {(combinations.Length != 0 ? combinations : ProductStrings.Get("Wall.HotKeyUnavailable"))}");
    }

    private void RequestDataReset()
    {
        if (_exitPending || _tearingDown)
            throw new InvalidOperationException(ProductStrings.Get("Wall.SettingsBlocked"));
        RuntimeDataReset.Validate(_scope);
        _resetRequested = true;
        RequestExit();
        if (_exitPending) return;
        _resetRequested = false;
        throw new InvalidOperationException(ProductStrings.Get("Wall.SettingsBlocked"));
    }

    private void RequestExit()
    {
        if (_exitPending || _tearingDown) return;
        _exitPending = true;
        CancelDisplaySummon();
        CancelHiddenMemoryCollection();
        CancelTaskbarStartReplacementRecovery();
        CancelSystemStartRecovery();
        CancelUpdateCheck();
        _notificationPromptTimer.Stop();
        _window.CancelWelcomeInitialization();
        _addPreparation?.Cancel();
        // Tray commands and AppWindow.Closing arrive inside native callbacks. Let
        // their menus/closing frames unwind before destroying any HWND or XAML state.
        if (!_window.DispatcherQueue.TryEnqueue(() => _ = RequestExitAsync()))
        {
            _exitPending = false;
            QueueSystemStartRecovery();
            AppLog.Warn("Exit", "Exit request could not be queued because the UI dispatcher is shutting down.");
        }
    }

    private async Task RequestExitAsync()
    {
        try
        {
            // In packaged runs the login-state read can yield during startup.
            // Its continuation must finish before any owned resource is stopped.
            if (_startup is { } startup) await startup;
            if (_addDrain is { } adding) await adding;
            await _window.WaitForUserMutationsAsync();
            var titleError = _window.FinishActiveTitleEditForExit();
            if (titleError is not null)
            {
                _window.TraceExit("title-edit-rejected");
                _window.ShowStatus(titleError);
                return;
            }
            // Blur can commit a NumberBox's pending text or start a final settings
            // apply. Settle that while writes are still admitted, then freeze.
            var session = _window.ActiveDialog;
            if (session is not null) await session.WaitForPendingAsync();
            await _window.WaitForUserMutationsAsync();
            _window.TraceExit("admission-close");
            _window.SuspendPersistenceAdmission();
            await _window.DrainPersistenceAsync();
            session = _window.ActiveDialog;
            _window.TraceExit($"dialog-wait type={session?.GetType().Name ?? "none"}");
            if (session is not null) await session.WaitForPendingAsync();
            session = _window.ActiveDialog;
            var modalClosed = _window.WaitForModalClosedAsync();
            if (_exit.ShouldConfirmDraft(session))
            {
                _window.FocusTopSession();
                if (!_window.ApplyExitDecision(_exit, session!, await session!.ConfirmExitAsync())) return;
            }
            else _exit.CloseDraftlessSession();
            // ContentDialog.Hide starts an asynchronous close. Its ShowAsync/finally
            // must release the owned host before Application.Exit destroys XAML;
            // otherwise queued layout callbacks can still read a closed AppWindow.
            await modalClosed;
            await _explorerMenuSynchronization;
            _window.TraceExit("dialog-closed");
            await _window.DrainRecentUsageForExitAsync();
            if (!await StopInputForExitAsync()) return;
            _window.TraceExit("shutdown-workers");
            BeginTaskbarShutdown();
            SnapHide();
            await _weather.ShutdownAsync();
            _liveTiles.Dispose();
            _toastNotifications.Dispose();
            if (_displaySummonWork is { } displaySummonWork) await displaySummonWork;
            if (_hiddenMemoryWork is { } hiddenMemoryWork) await hiddenMemoryWork;
            if (_updateCheckTask is { } updateCheck) await updateCheck;
            var resetBlock = await ShutdownTaskbarAsync();
            try { await _window.ShutdownPersistenceAsync(); }
            catch (Exception ex)
            {
                AppLog.Warn("Exit", $"Storage worker shutdown: {ex.Message}");
                resetBlock ??= ex.Message;
            }
            if (_resetRequested && resetBlock is not null)
            {
                _resetRequested = false;
                RuntimeDataReset.ReportFailure("Settings.ResetDataFailed", resetBlock);
            }
            _tearingDown = true;
            _window.TraceExit("teardown");
            _exit.RunTeardown();
        }
        catch (Exception ex) { _window.ShowStatus(string.Format(ProductStrings.Get("Wall.OperationFailed"), ex.Message)); }
        finally
        {
            if (!_tearingDown)
            {
                _resetRequested = false;
                _window.ResumePersistenceAdmission();
            }
            _exitPending = false;
            if (!_tearingDown)
            {
                ScheduleUpdateCheck();
                await RestoreInputAfterCanceledExitAsync();
                QueueSystemStartRecovery();
            }
            QueueAddDrain();
        }
    }

    public void SnapShow()
    {
        _hiddenMemoryCollectionScheduled = false;
        PresentRequestedDisplays(activate: true);
        if (_show.State != WallShowState.Visible) return;
        if (_window.AppWindow.IsVisible) _window.SetBackdropVisibility(visible: true);
        QueueWindowsStartInvitation();
        ScheduleSystemNotificationsPrompt();
    }
    public void SnapHide()
    {
        _notificationPromptTimer.Stop();
        CancelDisplaySummon();
        _sharedDisplaySession = false;
        _updateNoticeArmed = false;
        _updateNoticeRetry?.Stop();
        if (_window.AppWindow.IsVisible) _window.HideWall();
        _window.HideSecondaryWalls();
        TaskbarWallsChanged();
        _window.SetBackdropVisibility(visible: false);
        ScheduleHiddenMemoryCollection();
    }
    public void FocusWall()
    {
        PresentRequestedDisplays(activate: true);
        QueueWindowsStartInvitation();
        ScheduleSystemNotificationsPrompt();
    }
    public IExitParticipant? TopParticipant => _window.ActiveDialog;
    public void CloseTopSession() => _window.ActiveDialog?.Close();
    public void CancelTransientState() => _window.CancelTransientState();
    public void SnapHideWall() => SnapHide();
    public void UnregisterHotKey() { _hotKey.Dispose(); _secondaryHotKey.Dispose(); }
    public void RemoveTrayIcon() => _tray?.Dispose();
    public void DestroyShellHostWindow()
    {
        _launchChannel.Dispose();
        try
        {
            if (_displayPowerSubscribed)
                Microsoft.Windows.System.Power.PowerManager.DisplayStatusChanged -= OnDisplayStatusChanged;
        }
        catch (Exception ex) { AppLog.Warn("DisplayEnvironment", $"Display power unsubscribe failed: {ex.Message}"); }
        _notifications.Dispose();
        _host.Dispose();
    }
    public void ReleaseSingleInstanceMutex()
    {
        // The next owner must never acquire the gate while this process still
        // owns the rolling file handle.
        try
        {
            AppLog.Shutdown();
            if (_resetRequested) RuntimeDataReset.ClearAndRestart(_scope);
        }
        finally { _instance.Dispose(); }
    }
    // Application.Exit closes the XAML windows and raises their Closed cleanup
    // handlers. Closing the last window first would begin shutdown twice.
    public void ExitApplication()
    {
        try { AppLog.Shutdown(); }
        finally { _application.Exit(); }
    }
}
