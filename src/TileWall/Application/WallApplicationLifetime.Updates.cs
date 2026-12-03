using System.Diagnostics;
using Microsoft.UI.Dispatching;
using TileWall.Core.Shell;
using TileWall.Core.Updates;

namespace TileWall.ApplicationModel;

internal sealed partial class WallApplicationLifetime
{
    private long _updateStartupTimestamp;
    private bool _updateCheckAttempted, _updateNoticeArmed;
    private CancellationTokenSource? _updateCheckCancellation;
    private Task? _updateCheckTask;
    private UpdateNotice? _pendingUpdateNotice;
    private DispatcherQueueTimer? _updateNoticeRetry;

    private void ApplyUpdatePreference()
    {
        if (!_window.Settings.AutoCheckForUpdates) CancelUpdateCheck();
        else ScheduleUpdateCheck();
    }

    private void ScheduleUpdateCheck()
    {
        if (!_started || _exitPending || _tearingDown || _updateCheckAttempted || _updateCheckCancellation is not null ||
            _window.SettingsPersistenceBlocked || !_window.Settings.AutoCheckForUpdates) return;
        var remaining = UpdateCheck.StartupDelay - Stopwatch.GetElapsedTime(_updateStartupTimestamp);
        var request = new CancellationTokenSource();
        _updateCheckCancellation = request;
        _updateCheckTask = CheckForUpdateAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, request);
    }

    private async Task CheckForUpdateAsync(TimeSpan delay, CancellationTokenSource request)
    {
        try
        {
            // Always leave the startup/setting-commit stack before entering a platform service.
            await Task.Yield();
            var notice = await UpdateCheck.AfterDelayAsync(delay, async token =>
            {
                if (_window.SettingsPersistenceBlocked) return null;
                _updateCheckAttempted = true;
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(TimeSpan.FromSeconds(8));
                var result = await ReleaseUpdateService.CheckAsync(WinRT.Interop.WindowNative.GetWindowHandle(_window), budget.Token);
                budget.Token.ThrowIfCancellationRequested();
                return result;
            }, request.Token);
            if (notice is null || _exitPending || _tearingDown || !_window.Settings.AutoCheckForUpdates) return;
            _pendingUpdateNotice = notice;
            _updateNoticeArmed = HasVisibleDisplay;
            TryPresentUpdateNotice();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Info("UpdateCheck", $"Query unavailable: {ex.GetType().Name}"); }
        finally
        {
            var canceled = request.IsCancellationRequested;
            _updateCheckCancellation = null;
            _updateCheckTask = null;
            request.Dispose();
            if (canceled) ScheduleUpdateCheck();
        }
    }

    private void CancelUpdateCheck()
    {
        _updateCheckCancellation?.Cancel();
        _pendingUpdateNotice = null;
        _updateNoticeArmed = false;
        _updateNoticeRetry?.Stop();
        _window.ClearUpdateNotices();
    }

    private void TryPresentUpdateNotice()
    {
        if (!_updateNoticeArmed || !HasVisibleDisplay || _pendingUpdateNotice is not { } notice ||
            _exitPending || _tearingDown || _window.ModalActive || _window.PersistenceBusy || !_window.CanHostUpdateNotice ||
            !_window.Settings.AutoCheckForUpdates || _displaySummonRequest is not null)
        {
            _updateNoticeRetry?.Stop();
            return;
        }
        if (_window.TryShowUpdateNotice(_requestedDisplay, notice, () => _ = OpenUpdatePageAsync(notice)))
        {
            _pendingUpdateNotice = null;
            _updateNoticeRetry?.Stop();
            return;
        }
        if (_updateNoticeRetry is null)
        {
            _updateNoticeRetry = _window.DispatcherQueue.CreateTimer();
            _updateNoticeRetry.Interval = TimeSpan.FromMilliseconds(250);
            _updateNoticeRetry.Tick += (_, _) => TryPresentUpdateNotice();
        }
        if (!_updateNoticeRetry.IsRunning) _updateNoticeRetry.Start();
    }

    private async Task OpenUpdatePageAsync(UpdateNotice notice)
    {
        if (_exitPending || _tearingDown || !_window.Settings.AutoCheckForUpdates) return;
        try { await ReleaseUpdateService.OpenAsync(notice); }
        catch (Exception ex) { AppLog.Info("UpdateCheck", $"Update page unavailable: {ex.GetType().Name}"); }
    }
}
