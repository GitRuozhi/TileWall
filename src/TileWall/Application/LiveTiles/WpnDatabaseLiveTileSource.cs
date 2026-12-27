using System.Globalization;
using TileWall.Core.LiveTiles;
using TileWall.Core.Shell;

namespace TileWall.ApplicationModel.LiveTiles;

/// <summary>Read-only reader for the current user's Windows Notification database (wpndatabase.db).</summary>
internal static class WpnDatabaseLiveTileSource
{
    private const string NotificationQuery =
        "SELECT n.Id, n.Type, n.Payload, n.Tag, n.\"Group\", n.ExpiryTime, n.ArrivalTime, n.\"Order\", n.ExpiresOnReboot " +
        "FROM Notification AS n " +
        "JOIN NotificationHandler AS h ON n.HandlerId = h.RecordId " +
        "WHERE h.PrimaryId = ?1 COLLATE NOCASE " +
        "AND n.Type COLLATE NOCASE IN ('tile', 'badge') " +
        "AND n.PayloadType = 'Xml' COLLATE NOCASE " +
        "AND LENGTH(n.Payload) <= 65536 " +
        "ORDER BY n.ArrivalTime DESC, n.\"Order\" DESC LIMIT 32";

    private const string DataQuery =
        "SELECT Key, Value FROM NotificationData WHERE NotificationId = ?1 LIMIT 64";

    internal static string DefaultDatabasePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft", "Windows", "Notifications", "wpndatabase.db");

    internal static IReadOnlyDictionary<string, LiveTileSnapshot> ReadSnapshots(
        IReadOnlyDictionary<string, IReadOnlyList<string>> memberCandidates,
        CancellationToken token = default,
        string? databasePath = null,
        DateTimeOffset? nowUtcOverride = null,
        DateTimeOffset? bootUtcOverride = null)
    {
        var results = new Dictionary<string, LiveTileSnapshot>(StringComparer.Ordinal);
        if (memberCandidates.Count == 0) return results;

        var path = databasePath ?? DefaultDatabasePath;
        if (!IsSafeDatabasePath(path)) return results;

        var nowUtc = nowUtcOverride ?? DateTimeOffset.UtcNow;
        var bootUtc = bootUtcOverride ?? nowUtc.AddMilliseconds(-Environment.TickCount64);

        try
        {
            using var db = ReadOnlyWinSqlite.TryOpenReadOnly(path);
            if (db is null) return results;

            // Cache per distinct handlerId so duplicate pinned tiles for the same app only query once.
            var byHandler = new Dictionary<string, LiveTileSnapshot>(StringComparer.OrdinalIgnoreCase);

            foreach (var (memberId, candidates) in memberCandidates)
            {
                token.ThrowIfCancellationRequested();
                foreach (var handlerId in candidates)
                {
                    if (!byHandler.TryGetValue(handlerId, out var snapshot))
                    {
                        snapshot = QueryHandler(db, handlerId, nowUtc, bootUtc);
                        byHandler[handlerId] = snapshot;
                    }
                    if (!snapshot.IsEmpty)
                    {
                        results[memberId] = snapshot;
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Trace("LiveTiles", $"wpndatabase read degraded gracefully: {ex.GetType().Name}: {ex.Message}");
        }
        return results;
    }

    private static LiveTileSnapshot QueryHandler(
        ReadOnlyWinSqlite db,
        string handlerId,
        DateTimeOffset nowUtc,
        DateTimeOffset bootUtc)
    {
        var rawEntries = new List<LiveTileQueueEntry>();
        LiveTileBadge? latestBadge = null;

        db.Query(NotificationQuery, row =>
        {
            var id = row.Int64(0);
            var type = row.TextOrBlobUtf8(1, 32).Trim().ToLowerInvariant();
            var payload = row.TextOrBlobUtf8(2, LiveTileXmlParser.MaxPayloadLength);
            if (string.IsNullOrWhiteSpace(payload)) return;

            var tag = NullIfWhiteSpace(row.TextOrBlobUtf8(3, 256));
            var group = NullIfWhiteSpace(row.TextOrBlobUtf8(4, 256));
            var expiryUtc = TryFileTimeToUtc(row.Int64(5));
            var arrivalUtc = TryFileTimeToUtc(row.Int64(6)) ?? nowUtc;
            var order = row.Int64(7);
            var expiresOnReboot = ParseBooleanColumn(row, 8);

            if (type == "badge")
            {
                if (latestBadge is null &&
                    (expiryUtc is null || expiryUtc > nowUtc) &&
                    (!expiresOnReboot || arrivalUtc >= bootUtc))
                {
                    latestBadge = LiveTileXmlParser.ParseBadgeXml(payload);
                }
                return;
            }

            if (type != "tile") return;

            IReadOnlyDictionary<string, string>? data = payload.Contains('{')
                ? QueryNotificationData(db, id)
                : null;

            var bindings = LiveTileXmlParser.ParseTileXml(payload, data);

            if (bindings.Count == 0) return;
            rawEntries.Add(new LiveTileQueueEntry(
                Id: id.ToString(CultureInfo.InvariantCulture),
                Tag: tag,
                Group: group,
                ArrivalUtc: arrivalUtc,
                ExpiryUtc: expiryUtc,
                ExpiresOnReboot: expiresOnReboot,
                Order: order,
                Bindings: bindings));
        }, maxRows: 32, handlerId);

        return LiveTileQueuePolicy.BuildSnapshot(handlerId, rawEntries, latestBadge, nowUtc, bootUtc);
    }

    private static IReadOnlyDictionary<string, string> QueryNotificationData(ReadOnlyWinSqlite db, long notificationId)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        db.Query(DataQuery, row =>
        {
            var key = row.TextOrBlobUtf8(0, 128).Trim();
            if (key.Length == 0 || key.Any(char.IsControl)) return;
            var value = row.TextOrBlobUtf8(1, 2048);
            values.TryAdd(key, value);
        }, maxRows: 64, notificationId);
        return values;
    }

    private static bool ParseBooleanColumn(ReadOnlyWinSqlite.StatementRow row, int column)
    {
        if (row.IsNull(column)) return false;
        var text = row.TextOrBlobUtf8(column, 16).Trim();
        if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) || text == "1")
            return true;
        return row.Int64(column) != 0 && !string.Equals(text, "false", StringComparison.OrdinalIgnoreCase);
    }

    private static DateTimeOffset? TryFileTimeToUtc(long fileTime)
    {
        if (fileTime <= 0) return null;
        try
        {
            return DateTimeOffset.FromFileTime(fileTime).ToUniversalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsSafeDatabasePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        try
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full)) return false;
            var attrs = File.GetAttributes(full);
            if ((attrs & FileAttributes.ReparsePoint) != 0) return false;
            var dir = Path.GetDirectoryName(full);
            while (!string.IsNullOrEmpty(dir))
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return false;
                var parent = Path.GetDirectoryName(dir);
                if (string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) break;
                dir = parent;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
