using TileWall.Core.Shell;
using TileWall.Core.Wall;

namespace TileWall.Core.LiveTiles;

/// <summary>Implements Windows 10 Live Tile notification queue (up to 5 entries) and expiry filtering.</summary>
public static class LiveTileQueuePolicy
{
    public const int MaxQueueSize = 5;

    public static LiveTileSnapshot BuildSnapshot(
        string appIdentity,
        IEnumerable<LiveTileQueueEntry> rawEntries,
        LiveTileBadge? badge,
        DateTimeOffset nowUtc,
        DateTimeOffset bootUtc)
    {
        ArgumentNullException.ThrowIfNull(rawEntries);
        var active = new List<LiveTileQueueEntry>();
        foreach (var entry in rawEntries)
        {
            if (entry.Bindings.Count == 0) continue;
            if (entry.ExpiryUtc is { } expiry && expiry <= nowUtc) continue;
            if (entry.ExpiresOnReboot && entry.ArrivalUtc < bootUtc) continue;
            if (entry.ArrivalUtc > nowUtc.AddMinutes(1)) continue;
            active.Add(entry);
        }

        // Newest first, deduplicating by (Group, Tag) when Tag is specified (matching Windows TileUpdater replacement).
        active.Sort((a, b) =>
        {
            var cmp = b.ArrivalUtc.CompareTo(a.ArrivalUtc);
            if (cmp != 0) return cmp;
            cmp = b.Order.CompareTo(a.Order);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(b.Id, a.Id);
        });

        var queued = new List<LiveTileQueueEntry>(Math.Min(MaxQueueSize, active.Count));
        var seenTagGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in active)
        {
            if (!string.IsNullOrWhiteSpace(entry.Tag))
            {
                var key = (entry.Group?.Trim() ?? string.Empty) + "\0" + entry.Tag.Trim();
                if (!seenTagGroups.Add(key)) continue;
            }
            queued.Add(entry);
            if (queued.Count >= MaxQueueSize) break;
        }

        DateTimeOffset? nextExpiry = null;
        foreach (var entry in queued)
            if (entry.ExpiryUtc is { } exp && (nextExpiry is null || exp < nextExpiry.Value))
                nextExpiry = exp;

        var normalizedBadge = badge is { IsEmpty: false } ? badge : null;
        return new LiveTileSnapshot(appIdentity, queued, normalizedBadge, nextExpiry);
    }
}

/// <summary>Maps pinned wall tiles to the 4 verified Microsoft inbox Live Tile apps.</summary>
public static class LiveTileIdentityMatcher
{
    private const string AppsFolderPrefix = "shell:AppsFolder\\";

    public static IReadOnlySet<string> SupportedMicrosoftAumids { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.BingWeather_8wekyb3d8bbwe!App",
        "Microsoft.Windows.Photos_8wekyb3d8bbwe!App",
        "Microsoft.WindowsAlarms_8wekyb3d8bbwe!App",
        "Microsoft.MicrosoftSolitaireCollection_8wekyb3d8bbwe!App",
    };

    public static bool IsEligibleTile(WallMember member) =>
        member is TileMember tile && tile.Entry is not null &&
        !MemberContextMenuRules.IsRecycleBinTarget(tile.TargetInput) &&
        !MemberContextMenuRules.IsThisPcTarget(tile.TargetInput);

    public static string? TryExtractPackagedAumid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[AppsFolderPrefix.Length..];
        if (trimmed.Length > 512) return null;
        var bang = trimmed.IndexOf('!');
        if (bang <= 0 || bang != trimmed.LastIndexOf('!')) return null;
        var family = MemberContextMenuRules.TryNormalizePackageFamilyName(trimmed[..bang]);
        if (family is null) return null;
        var appId = trimmed[(bang + 1)..];
        if (appId.Length is < 1 or > 64) return null;
        foreach (var ch in appId)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-'))
                return null;
        return family + "!" + appId;
    }

    public static IReadOnlyList<string> CollectCandidateHandlerIds(
        TileMember member,
        string? resolvedPackagedAumid = null)
    {
        string? TrySupported(string? candidate) =>
            TryExtractPackagedAumid(candidate) is { } aumid && SupportedMicrosoftAumids.Contains(aumid)
                ? aumid
                : null;

        var matched =
            TrySupported(resolvedPackagedAumid) ??
            TrySupported(member.TargetInput) ??
            (member.Images.FollowedIcon is { Kind: FollowedIconKind.Package } followed
                ? TrySupported(followed.Source)
                : null);

        return matched is not null ? [matched] : [];
    }
}
