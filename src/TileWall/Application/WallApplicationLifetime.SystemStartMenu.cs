using TileWall.Core.Shell;
using TileWall.Resources;
using TileWall.Shell.Interop;

namespace TileWall.ApplicationModel;

internal sealed partial class WallApplicationLifetime
{
    private readonly SystemStartMenuInterception _systemStartInterception;
    private string? _systemStartInterceptionError;
    private bool _systemStartStoppedForExit;
    private bool _systemStartNeedsRecovery;
    private CancellationTokenSource? _systemStartRecovery;
    private (nint Foreground, long HiddenAt, nint? Display)? _systemStartDismissal;

    private string? SystemStartInterceptionUnavailable => _isTest || !_systemStartInterception.IsAvailable
        ? ProductStrings.Get("Settings.SystemStartMenuInterceptionUnavailable") : null;

    private async Task InitializeSystemStartInterceptionAsync()
    {
        await _inputTransition.WaitAsync();
        try { await ResumeSystemStartInterceptionAsync(); }
        finally { _inputTransition.Release(); }
    }

    private async Task ResumeSystemStartInterceptionAsync()
    {
        try { await PrepareAndEnableSystemStartInterceptionAsync(); }
        catch (Exception ex) { ReportSystemStartInterceptionError(ex.Message); }
    }

    private bool CanActivateSystemStartInterception => _window.Settings.InterceptSystemStartMenu &&
        !_isTest && !_exitPending && !_tearingDown && !_window.SettingsPersistenceBlocked;

    private async Task PrepareAndEnableSystemStartInterceptionAsync(CancellationToken cancellationToken = default)
    {
        if (!CanActivateSystemStartInterception || cancellationToken.IsCancellationRequested ||
            _systemStartInterception.IsActive) return;
        if (!_systemStartInterception.RefreshAvailability())
        {
            AppLog.Warn("StartInterception",
                $"System Start menu interception unavailable on this Windows image (status={_systemStartInterception.LastSupportStatus}); falling back to native Start menu.");
            return;
        }

        await _systemStartInterception.PrepareAsync();
        if (!CanActivateSystemStartInterception || cancellationToken.IsCancellationRequested)
        {
            await StopSystemStartInterceptionAsync();
            return;
        }

        try
        {
            _systemStartInterception.Enable();
            _systemStartInterceptionError = null;
            _systemStartNeedsRecovery = false;
        }
        catch
        {
            await StopSystemStartInterceptionAsync();
            throw;
        }
    }

    private void OnAutomaticHideRequested(nint foreground)
    {
        if (_window.SearchDefersAutomaticHide || _window.Settings.StayVisibleOnFocusLoss) return;
        Request(WallShowTrigger.Hide, focusLossTarget: foreground);
    }

    private void AcceptSystemStartRequest(SystemStartMenuInterception.StartRequest request)
    {
        if (_exitPending || _tearingDown) return;
        // A press in the foreground taskbar can dismiss the wall before Explorer processes its release.
        var alreadyHidden = request.ClickTray != 0 && _systemStartDismissal is { } dismissal &&
            request.ClickTray == dismissal.Foreground && request.PressedAt <= dismissal.HiddenAt &&
            (_window.Settings.MultiDisplaySummon || DisplayAt(request.Point) == dismissal.Display);
        if (alreadyHidden) AppLog.Info("StartInterception", "The taskbar click already dismissed the visible wall.");
        Request(alreadyHidden ? WallShowTrigger.Hide : WallShowTrigger.Toggle, request.Point, startEntry: true);
    }

    private void OnInterceptedExplorerExited()
    {
        if (_tearingDown || !_window.Settings.InterceptSystemStartMenu) return;
        _systemStartNeedsRecovery = true;
        QueueSystemStartRecovery();
    }

    private void QueueSystemStartRecovery()
    {
        if (!_systemStartNeedsRecovery || _systemStartRecovery is not null ||
            !CanActivateSystemStartInterception || _systemStartInterception.IsActive) return;

        var request = new CancellationTokenSource();
        _systemStartRecovery = request;
        _ = RecoverSystemStartInterceptionAsync(request);
    }

    private async Task RecoverSystemStartInterceptionAsync(CancellationTokenSource request)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
        deadline.CancelAfter(TaskbarStartRecoveryWindow);
        var token = deadline.Token;
        string? failure = null;
        try
        {
            // The taskbar broadcast and the old process-exit wait can be delivered
            // in either order. Both feed the same recovery for the lost session.
            foreach (var delay in TaskbarStartRecoveryDelays)
            {
                await Task.Delay(delay, token);
                await _inputTransition.WaitAsync(token);
                try
                {
                    if (!_systemStartNeedsRecovery || !CanActivateSystemStartInterception) return;
                    try { await PrepareAndEnableSystemStartInterceptionAsync(token); }
                    catch (Exception ex) { failure = ex.Message; }
                    if (!_systemStartInterception.IsActive) continue;

                    AppLog.Info("StartInterception", "Start-menu interception recovered after Explorer restarted.");
                    return;
                }
                finally { _inputTransition.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_systemStartRecovery, request))
            {
                _systemStartRecovery = null;
                if (_systemStartNeedsRecovery && CanActivateSystemStartInterception)
                    ReportSystemStartInterceptionError(failure ?? ProductStrings.Get("Settings.SystemStartMenuInterceptionUnavailable"));
                else if (!_exitPending && !_tearingDown)
                    _window.ActiveDialog?.RefreshStrings();
            }
            request.Dispose();
        }
    }

    private void CancelSystemStartRecovery()
    {
        if (_systemStartRecovery is not { } request) return;
        _systemStartRecovery = null;
        request.Cancel();
    }

    private async Task<bool> StopSystemStartInterceptionAsync(CancellationToken stopDeadline = default)
    {
        try
        {
            await _systemStartInterception.StopAsync(stopDeadline);
            return true;
        }
        catch (OperationCanceledException) when (stopDeadline.IsCancellationRequested)
        {
            ReportSystemStartInterceptionError("Start interception did not stop within the five-second budget.");
            return false;
        }
        catch (Exception ex)
        {
            ReportSystemStartInterceptionError(ex.Message);
            return false;
        }
    }

    private void ReportSystemStartInterceptionError(string cause)
    {
        AppLog.Warn("StartInterception", cause);
        _systemStartInterceptionError = StartReplacementFailure(cause);
        if (!_exitPending && !_tearingDown) _window.ShowStatus(_systemStartInterceptionError);
        _window.ActiveDialog?.RefreshStrings();
    }
}
