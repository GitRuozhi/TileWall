namespace TileWall.Core.Notifications;

/// <summary>One active Windows Toast notification held strictly in memory (never persisted).</summary>
public sealed record ToastNotificationItem(
    string Id,
    string? Tag,
    string? Group,
    DateTimeOffset ArrivalUtc,
    DateTimeOffset? ExpiryUtc,
    bool ExpiresOnReboot,
    string? Title,
    string? Body)
{
    public bool HasVisibleText =>
        !string.IsNullOrWhiteSpace(Title) || !string.IsNullOrWhiteSpace(Body);
}

/// <summary>Aggregated active Toast notifications for a single application identity.</summary>
public sealed record ToastNotificationSnapshot(
    string AppIdentity,
    IReadOnlyList<ToastNotificationItem> Items,
    int TotalCount,
    DateTimeOffset? NextExpiryUtc)
{
    public static readonly ToastNotificationSnapshot Empty = new(string.Empty, [], 0, null);

    public bool IsEmpty => TotalCount <= 0;
    public bool HasDisplayableItems => Items.Count > 0;
}

public enum ToastRelativeTimeUnit
{
    JustNow = 0,
    Minutes = 1,
    Hours = 2,
    Yesterday = 3,
    Days = 4,
}

public readonly record struct ToastRelativeTimeParts(ToastRelativeTimeUnit Unit, int Value);
