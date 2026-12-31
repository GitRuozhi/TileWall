using TileWall.Core.Notifications;
using TileWall.Core.Wall;

namespace TileWall.Views;

public sealed partial class WallSurface
{
    internal Func<string, ToastNotificationSnapshot?>? ResolveToastNotification { get; set; }
    internal Func<(bool ShowBadges, bool ShowSummaries)>? ReadToastDisplayPreferences { get; set; }

    internal void RefreshToastNotifications()
    {
        var prefs = ReadToastDisplayPreferences?.Invoke() ?? (true, true);
        foreach (var (id, tile) in _puzzles)
        {
            if (tile.Member is not TileMember) continue;
            ApplyToastNotificationToMember(id, tile, prefs.ShowBadges, prefs.ShowSummaries);
        }
    }

    internal void RefreshToastRelativeTimes()
    {
        foreach (var tile in _puzzles.Values)
            if (tile.Member is TileMember)
                tile.RefreshToastRelativeTime();
    }

    internal void SetToastNotificationAnimations(IReadOnlySet<string>? visible)
    {
        foreach (var (id, tile) in _puzzles)
        {
            if (tile.Member is TileMember)
                tile.SetToastNotificationRunning(visible?.Contains(id) == true);
        }
    }

    internal bool SuppressToastNotificationsForCapture(bool suppress)
    {
        var changed = false;
        foreach (var tile in _puzzles.Values)
            if (tile.Member is TileMember)
                changed |= tile.SetToastSuppressedForCapture(suppress);
        return changed;
    }

    private void ApplyToastNotificationToMember(string id, MemberTile tile)
    {
        var prefs = ReadToastDisplayPreferences?.Invoke() ?? (true, true);
        ApplyToastNotificationToMember(id, tile, prefs.ShowBadges, prefs.ShowSummaries);
    }

    private void ApplyToastNotificationToMember(string id, MemberTile tile, bool showBadges, bool showSummaries)
    {
        if (tile.Member is TileMember { NotificationsMuted: true })
        {
            tile.SetToastNotification(null, showBadges, showSummaries);
            return;
        }
        var snapshot = ResolveToastNotification?.Invoke(id);
        tile.SetToastNotification(snapshot, showBadges, showSummaries);
    }
}
