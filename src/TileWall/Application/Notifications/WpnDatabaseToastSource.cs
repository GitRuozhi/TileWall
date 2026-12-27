using System.Globalization;
using TileWall.ApplicationModel.LiveTiles;
using TileWall.Core.Notifications;
using TileWall.Core.Shell;

namespace TileWall.ApplicationModel.Notifications;

/// <summary>Zero-dependency read-only fallback reader for Toast rows in wpndatabase.db.</summary>
internal static class WpnDatabaseToastSource
{
    private const string ToastQuery =
        "SELECT n.Id, h.PrimaryId, n.Payload, n.Tag, n.\"Group\", n.ExpiryTime, n.ArrivalTime, n.ExpiresOnReboot " +
        "FROM Notification AS n " +
        "JOIN NotificationHandler AS h ON n.HandlerId = h.RecordId " +
        "WHERE n.Type COLLATE NOCASE = 'toast' " +
        "AND n.PayloadType = 'Xml' COLLATE NOCASE " +
        "AND LENGTH(n.Payload) <= 65536 " +
        "ORDER BY n.ArrivalTime DESC LIMIT 256";

    private const string DataQuery =
        "SELECT Key, Value FROM NotificationData WHERE NotificationId = ?1 LIMIT 64";

    private const string RegisteredHandlerQuery =
        "SELECT PrimaryId FROM NotificationHandler WHERE HandlerType COLLATE NOCASE != 'app:system' LIMIT 512";

    internal static string DefaultDatabasePath => WpnDatabaseLiveTileSource.DefaultDatabasePath;

    private static readonly IReadOnlyDictionary<string, string> KnownFolderRoots = BuildKnownFolderRoots();

    internal static IReadOnlySet<string> ReadRegisteredHandlers(string? databasePath = null)
    {
        var handlers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = databasePath ?? DefaultDatabasePath;
        if (!IsSafeDatabasePath(path)) return handlers;
        try
        {
            using var db = ReadOnlyWinSqlite.TryOpenReadOnly(path);
            if (db is null) return handlers;
            db.Query(RegisteredHandlerQuery, row =>
            {
                var raw = row.TextOrBlobUtf8(0, 1024).Trim();
                if (string.IsNullOrEmpty(raw)) return;
                handlers.Add(raw);
                var slashed = raw.Replace('/', '\\');
                if (!string.Equals(slashed, raw, StringComparison.Ordinal))
                    handlers.Add(slashed);
                var expanded = ToastIdentityMatcher.ExpandKnownFolderPrimaryId(slashed, KnownFolderRoots);
                if (!string.IsNullOrWhiteSpace(expanded))
                    handlers.Add(expanded);
            }, maxRows: 512);
        }
        catch (Exception ex)
        {
            AppLog.Trace("ToastNotifications", $"Registered handler scan degraded gracefully: {ex.GetType().Name}: {ex.Message}");
        }
        return handlers;
    }

    internal static IReadOnlyDictionary<string, ToastNotificationSnapshot> ReadSnapshots(
        IReadOnlyDictionary<string, IReadOnlyList<string>> memberCandidates,
        CancellationToken token = default,
        string? databasePath = null,
        DateTimeOffset? nowUtcOverride = null,
        DateTimeOffset? bootUtcOverride = null)
    {
        var results = new Dictionary<string, ToastNotificationSnapshot>(StringComparer.Ordinal);
        if (memberCandidates.Count == 0) return results;

        var path = databasePath ?? DefaultDatabasePath;
        if (!IsSafeDatabasePath(path)) return results;

        var nowUtc = nowUtcOverride ?? DateTimeOffset.UtcNow;
        var bootUtc = bootUtcOverride ?? nowUtc.AddMilliseconds(-Environment.TickCount64);

        try
        {
            using var db = ReadOnlyWinSqlite.TryOpenReadOnly(path);
            if (db is null) return results;

            var neededKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var candidates in memberCandidates.Values)
            {
                foreach (var c in candidates)
                    neededKeys.Add(c);
            }
            if (neededKeys.Count == 0) return results;

            var byKey = new Dictionary<string, List<ToastNotificationItem>>(StringComparer.OrdinalIgnoreCase);

            db.Query(ToastQuery, row =>
            {
                token.ThrowIfCancellationRequested();
                var rawPrimaryId = row.TextOrBlobUtf8(1, 1024).Trim();
                if (string.IsNullOrEmpty(rawPrimaryId)) return;

                var normalizedSlashes = rawPrimaryId.Replace('/', '\\');
                var expandedPrimaryId = ToastIdentityMatcher.ExpandKnownFolderPrimaryId(normalizedSlashes, KnownFolderRoots) ?? normalizedSlashes;
                string? matchedKey = null;
                if (neededKeys.Contains(rawPrimaryId))
                    matchedKey = rawPrimaryId;
                else if (neededKeys.Contains(normalizedSlashes))
                    matchedKey = normalizedSlashes;
                else if (neededKeys.Contains(expandedPrimaryId))
                    matchedKey = expandedPrimaryId;
                else
                    return;

                var id = row.Int64(0);
                var payload = row.TextOrBlobUtf8(2, ToastXmlParser.MaxPayloadLength);
                if (string.IsNullOrWhiteSpace(payload)) return;

                var tag = NullIfWhiteSpace(row.TextOrBlobUtf8(3, 256));
                var group = NullIfWhiteSpace(row.TextOrBlobUtf8(4, 256));
                var expiryUtc = TryFileTimeToUtc(row.Int64(5));
                var arrivalUtc = TryFileTimeToUtc(row.Int64(6)) ?? nowUtc;
                var expiresOnReboot = ParseBooleanColumn(row, 7);

                IReadOnlyDictionary<string, string>? data = payload.Contains('{')
                    ? QueryNotificationData(db, id)
                    : null;

                var parsed = ToastXmlParser.Parse(payload, data);
                if (parsed.IsEmpty) return;

                var item = new ToastNotificationItem(
                    Id: id.ToString(CultureInfo.InvariantCulture),
                    Tag: tag,
                    Group: group,
                    ArrivalUtc: arrivalUtc,
                    ExpiryUtc: expiryUtc,
                    ExpiresOnReboot: expiresOnReboot,
                    Title: parsed.Title,
                    Body: parsed.Body);

                if (!byKey.TryGetValue(matchedKey, out var list))
                {
                    list = [];
                    byKey[matchedKey] = list;
                }
                list.Add(item);
            }, maxRows: 256);

            if (byKey.Count == 0) return results;

            var snapshotsByKey = new Dictionary<string, ToastNotificationSnapshot>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, items) in byKey)
            {
                var snap = ToastNotificationPolicy.BuildSnapshot(key, items, nowUtc, bootUtc);
                if (!snap.IsEmpty)
                    snapshotsByKey[key] = snap;
            }

            foreach (var (memberId, candidates) in memberCandidates)
            {
                foreach (var candidate in candidates)
                {
                    if (snapshotsByKey.TryGetValue(candidate, out var snap))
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
            AppLog.Trace("ToastNotifications", $"wpndatabase toast read degraded gracefully: {ex.GetType().Name}: {ex.Message}");
        }

        return results;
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

    private static IReadOnlyDictionary<string, string> BuildKnownFolderRoots()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void TryAdd(string guid, Environment.SpecialFolder folder)
        {
            try
            {
                var path = Environment.GetFolderPath(folder);
                if (!string.IsNullOrWhiteSpace(path)) map[guid] = path;
            }
            catch (Exception) { }
        }
        TryAdd("{6D809377-6AF0-444B-8957-A3773F02200E}", Environment.SpecialFolder.ProgramFiles);
        TryAdd("{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", Environment.SpecialFolder.ProgramFilesX86);
        TryAdd("{905E63B6-C1BF-494E-B29C-65B732D3D21A}", Environment.SpecialFolder.ProgramFiles);
        TryAdd("{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}", Environment.SpecialFolder.LocalApplicationData);
        TryAdd("{3EB685DB-65F9-4CF6-A03A-E3EF65729F3D}", Environment.SpecialFolder.ApplicationData);
        TryAdd("{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}", Environment.SpecialFolder.System);
        TryAdd("{F38BF404-1D43-42F2-9305-67DE0B28FC23}", Environment.SpecialFolder.Windows);
        return map;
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
        try { return DateTimeOffset.FromFileTime(fileTime).ToUniversalTime(); }
        catch (ArgumentOutOfRangeException) { return null; }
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
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return false;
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
