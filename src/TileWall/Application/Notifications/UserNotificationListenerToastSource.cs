using TileWall.Core.Notifications;
using TileWall.Core.Shell;
#if TILEWALL_PACKAGED
using Windows.Foundation;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;
#endif

namespace TileWall.ApplicationModel.Notifications;

internal enum StoreNotificationAccessState
{
    Unavailable = 0,
    Unspecified = 1,
    Allowed = 2,
    Denied = 3,
}

/// <summary>Official Store MSIX UserNotificationListener channel (event-driven, read-only).</summary>
internal sealed class UserNotificationListenerToastSource : IDisposable
{
    internal static bool IsPackagedBuild =>
#if TILEWALL_PACKAGED
        true;
#else
        false;
#endif

#if TILEWALL_PACKAGED
    private TypedEventHandler<UserNotificationListener, UserNotificationChangedEventArgs>? _handler;
#endif

    internal StoreNotificationAccessState GetAccessStatus()
    {
#if TILEWALL_PACKAGED
        try
        {
            return UserNotificationListener.Current.GetAccessStatus() switch
            {
                UserNotificationListenerAccessStatus.Allowed => StoreNotificationAccessState.Allowed,
                UserNotificationListenerAccessStatus.Denied => StoreNotificationAccessState.Denied,
                _ => StoreNotificationAccessState.Unspecified,
            };
        }
        catch (Exception ex)
        {
            AppLog.Trace("ToastNotifications", $"UserNotificationListener.GetAccessStatus unavailable: {ex.GetType().Name}: {ex.Message}");
            return StoreNotificationAccessState.Unavailable;
        }
#else
        return StoreNotificationAccessState.Unavailable;
#endif
    }

    internal async Task<StoreNotificationAccessState> RequestAccessAsync()
    {
#if TILEWALL_PACKAGED
        try
        {
            var result = await UserNotificationListener.Current.RequestAccessAsync();
            return result switch
            {
                UserNotificationListenerAccessStatus.Allowed => StoreNotificationAccessState.Allowed,
                UserNotificationListenerAccessStatus.Denied => StoreNotificationAccessState.Denied,
                _ => StoreNotificationAccessState.Unspecified,
            };
        }
        catch (Exception ex)
        {
            AppLog.Warn("ToastNotifications", $"UserNotificationListener.RequestAccessAsync failed: {ex.GetType().Name}: {ex.Message}");
            return StoreNotificationAccessState.Unavailable;
        }
#else
        return await Task.FromResult(StoreNotificationAccessState.Unavailable);
#endif
    }

    internal void SubscribeChanged(Action onChanged)
    {
#if TILEWALL_PACKAGED
        UnsubscribeChanged();
        try
        {
            if (UserNotificationListener.Current.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed)
                return;
            _handler = (_, _) => onChanged();
            UserNotificationListener.Current.NotificationChanged += _handler;
        }
        catch (Exception ex)
        {
            AppLog.Trace("ToastNotifications", $"NotificationChanged subscribe skipped: {ex.GetType().Name}: {ex.Message}");
            _handler = null;
        }
#endif
    }

    internal void UnsubscribeChanged()
    {
#if TILEWALL_PACKAGED
        if (_handler is null) return;
        try
        {
            UserNotificationListener.Current.NotificationChanged -= _handler;
        }
        catch (Exception) { }
        _handler = null;
#endif
    }

    internal async Task<IReadOnlyDictionary<string, ToastNotificationSnapshot>> ReadSnapshotsAsync(
        IReadOnlyDictionary<string, IReadOnlyList<string>> memberCandidates,
        DateTimeOffset nowUtc,
        DateTimeOffset bootUtc,
        CancellationToken token)
    {
        var results = new Dictionary<string, ToastNotificationSnapshot>(StringComparer.Ordinal);
#if TILEWALL_PACKAGED
        if (memberCandidates.Count == 0) return results;
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed)
                return results;

            var notifications = await listener.GetNotificationsAsync(NotificationKinds.Toast);
            token.ThrowIfCancellationRequested();
            if (notifications is null || notifications.Count == 0) return results;

            var byAppId = new Dictionary<string, List<ToastNotificationItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (var notification in notifications)
            {
                token.ThrowIfCancellationRequested();
                var appId = ToastIdentityMatcher.NormalizeAppId(notification.AppInfo?.AppUserModelId);
                if (appId is null) continue;

                var binding = notification.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                var textElements = binding?.GetTextElements();
                string? title = null;
                string? body = null;
                if (textElements is { Count: > 0 })
                {
                    var lines = new List<string>(textElements.Count);
                    foreach (var el in textElements)
                    {
                        var text = el?.Text?.Trim();
                        if (!string.IsNullOrEmpty(text)) lines.Add(text);
                    }
                    if (lines.Count > 0) title = lines[0];
                    if (lines.Count > 1) body = string.Join("\n", lines.Skip(1));
                }

                var arrivalUtc = notification.CreationTime.ToUniversalTime();
                var expiryUtc = notification.Notification?.ExpirationTime?.ToUniversalTime();
                var item = new ToastNotificationItem(
                    Id: notification.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Tag: null,
                    Group: null,
                    ArrivalUtc: arrivalUtc,
                    ExpiryUtc: expiryUtc,
                    ExpiresOnReboot: false,
                    Title: title,
                    Body: body);

                if (!byAppId.TryGetValue(appId, out var list))
                {
                    list = [];
                    byAppId[appId] = list;
                }
                list.Add(item);
            }

            if (byAppId.Count == 0) return results;

            var snapshotsByApp = new Dictionary<string, ToastNotificationSnapshot>(StringComparer.OrdinalIgnoreCase);
            foreach (var (appId, items) in byAppId)
            {
                var snap = ToastNotificationPolicy.BuildSnapshot(appId, items, nowUtc, bootUtc);
                if (!snap.IsEmpty)
                    snapshotsByApp[appId] = snap;
            }

            foreach (var (memberId, candidates) in memberCandidates)
            {
                foreach (var candidate in candidates)
                {
                    if (snapshotsByApp.TryGetValue(candidate, out var snap))
                    {
                        results[memberId] = snap;
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Trace("ToastNotifications", $"UserNotificationListener read degraded gracefully: {ex.GetType().Name}: {ex.Message}");
        }
#else
        await Task.CompletedTask;
#endif
        return results;
    }

    public void Dispose() => UnsubscribeChanged();
}
