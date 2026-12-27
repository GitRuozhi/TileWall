using TileWall.ApplicationModel.Notifications;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private ToastNotificationCoordinator? _toastNotifications;

    internal bool HasPendingSystemNotificationsPrompt =>
        _hasDocument &&
        !Document.Settings.SystemNotificationPromptDismissed &&
        !Document.Settings.SystemNotificationsEnabled &&
        !HasPendingWindowsStartInvitation;

    internal void ConnectToastNotifications(ToastNotificationCoordinator toastNotifications)
    {
        _toastNotifications = toastNotifications;
        toastNotifications.ResolveAppsFolderAumid = ResolveMemberPackagedAumid;
        toastNotifications.ResolveManagedEntryPath = _session.ManagedEntryPath;
        Surface.ResolveToastNotification = toastNotifications.SnapshotFor;
        Surface.ReadToastDisplayPreferences = ReadToastDisplayPreferences;
        toastNotifications.Changed += () =>
        {
            if (!WeatherWallVisible) return;
            if (Surface.ImagesActive) Surface.RefreshToastNotifications();
            foreach (var wall in _secondaryWalls.Values)
                if (wall.IsVisible) wall.Surface.RefreshToastNotifications();
        };
        toastNotifications.RelativeTimeTick += () =>
        {
            if (!WeatherWallVisible) return;
            if (Surface.ImagesActive) Surface.RefreshToastRelativeTimes();
            foreach (var wall in _secondaryWalls.Values)
                if (wall.IsVisible) wall.Surface.RefreshToastRelativeTimes();
        };
    }

    private (bool ShowBadges, bool ShowSummaries) ReadToastDisplayPreferences() =>
        _hasDocument
            ? (Document.Settings.ShowNotificationBadges, Document.Settings.ShowNotificationSummaries)
            : (true, true);

    private void SynchronizeToastNotifications(WallDocument document)
    {
        _toastNotifications?.Synchronize(document, WeatherWallVisible);
        if (WeatherWallVisible)
        {
            if (Surface.ImagesActive) Surface.RefreshToastNotifications();
            foreach (var wall in _secondaryWalls.Values)
                if (wall.IsVisible) wall.Surface.RefreshToastNotifications();
        }
    }

    internal async Task OfferSystemNotificationsPromptAsync(
        SecondaryWallWindow? origin,
        Func<bool, Task> onDecision)
    {
        if (!HasPendingSystemNotificationsPrompt ||
            !(origin?.IsVisible ?? AppWindow.IsVisible) ||
            _modal || !CanProcessExternalImport ||
            _windowClosing || ShutdownStarted || _persistenceAdmissionClosed)
            return;

        var accepted = false;
        var presented = false;
        try
        {
            if (!await BeginModalAsync(origin)) return;
            presented = true;
            var dialog = new SystemNotificationsPrompt(DialogOwner);
            ActiveDialog = dialog;
            accepted = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn("ToastNotifications", $"System notifications prompt failed: {ex.Message}");
        }
        finally { EndModal(); }

        if (presented && !_windowClosing && !ShutdownStarted)
        {
            try { await onDecision(accepted); }
            catch (Exception ex) { AppLog.Warn("ToastNotifications", $"System notifications decision failed: {ex.Message}"); }
        }
    }
}
