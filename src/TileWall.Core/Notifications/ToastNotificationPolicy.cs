using TileWall.Core.Grid;

namespace TileWall.Core.Notifications;

/// <summary>Pure policy rules for TileWall native Toast badges, message cards, and official app identity matching.</summary>
public static class ToastNotificationPolicy
{
    public const int MaxQueueItems = 5;

    /// <summary>Only tiles at least 2x2 cells trigger the pure message card; smaller sizes show only the red dot.</summary>
    public static bool CanShowSummaryCard(GridSize size) => size.Columns >= 2 && size.Rows >= 2;

    public static bool CanShowSummaryCard(int columns, int rows) => columns >= 2 && rows >= 2;

    /// <summary>Filters expired/reboot-stale toasts, deduplicates by (Group, Tag), and keeps up to 5 newest display items.</summary>
    public static ToastNotificationSnapshot BuildSnapshot(
        string appIdentity,
        IEnumerable<ToastNotificationItem> rawItems,
        DateTimeOffset nowUtc,
        DateTimeOffset? bootUtc = null)
    {
        ArgumentNullException.ThrowIfNull(rawItems);

        var deduped = new Dictionary<string, ToastNotificationItem>(StringComparer.OrdinalIgnoreCase);
        var anonymous = new List<ToastNotificationItem>();

        foreach (var item in rawItems)
        {
            if (item is null) continue;
            if (item.ExpiryUtc is { } expiry && expiry <= nowUtc) continue;
            if (item.ExpiresOnReboot && bootUtc is { } boot && item.ArrivalUtc < boot) continue;

            var hasGroup = !string.IsNullOrWhiteSpace(item.Group);
            var hasTag = !string.IsNullOrWhiteSpace(item.Tag);
            string? key = null;
            if (hasGroup || hasTag)
                key = $"gt:{item.Group?.Trim() ?? string.Empty}\0{item.Tag?.Trim() ?? string.Empty}";
            else if (!string.IsNullOrWhiteSpace(item.Id))
                key = $"id:{item.Id.Trim()}";

            if (key is null)
            {
                anonymous.Add(item);
                continue;
            }

            if (!deduped.TryGetValue(key, out var existing) || item.ArrivalUtc > existing.ArrivalUtc)
                deduped[key] = item;
        }

        var active = deduped.Values
            .Concat(anonymous)
            .OrderByDescending(i => i.ArrivalUtc)
            .ThenByDescending(i => i.Id, StringComparer.Ordinal)
            .ToList();

        if (active.Count == 0)
            return ToastNotificationSnapshot.Empty;

        DateTimeOffset? nextExpiry = null;
        foreach (var item in active)
        {
            if (item.ExpiryUtc is { } exp && exp > nowUtc && (nextExpiry is null || exp < nextExpiry.Value))
                nextExpiry = exp;
        }

        var displayable = active
            .Where(i => i.HasVisibleText)
            .Take(MaxQueueItems)
            .ToArray();

        return new ToastNotificationSnapshot(
            AppIdentity: appIdentity ?? string.Empty,
            Items: displayable,
            TotalCount: active.Count,
            NextExpiryUtc: nextExpiry);
    }

    /// <summary>Computes relative elapsed time bucket for long/short adaptive formatting.</summary>
    public static ToastRelativeTimeParts GetRelativeTime(DateTimeOffset arrivalUtc, DateTimeOffset nowUtc)
    {
        var elapsed = nowUtc - arrivalUtc;
        if (elapsed < TimeSpan.FromMinutes(1))
            return new ToastRelativeTimeParts(ToastRelativeTimeUnit.JustNow, 0);
        if (elapsed < TimeSpan.FromHours(1))
            return new ToastRelativeTimeParts(ToastRelativeTimeUnit.Minutes, Math.Max(1, (int)elapsed.TotalMinutes));
        if (elapsed < TimeSpan.FromHours(24))
            return new ToastRelativeTimeParts(ToastRelativeTimeUnit.Hours, Math.Max(1, (int)elapsed.TotalHours));
        var days = Math.Max(1, (int)elapsed.TotalDays);
        if (days == 1)
            return new ToastRelativeTimeParts(ToastRelativeTimeUnit.Yesterday, 1);
        return new ToastRelativeTimeParts(ToastRelativeTimeUnit.Days, days);
    }
}

/// <summary>Matches official Windows application identities (MSIX/UWP AUMID, .lnk PKEY_AppUserModel_ID, Start Menu EXE->AUMID map, normalized EXE path).</summary>
public static class ToastIdentityMatcher
{
    private const string AppsFolderPrefix = @"shell:AppsFolder\";

    public static string? NormalizeAppId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().Trim('"');
        if (trimmed.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[AppsFolderPrefix.Length..].Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    public static string? NormalizeExecutablePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().Trim('"');
        if (trimmed.Length < 4 || !trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            if (!Path.IsPathFullyQualified(trimmed)) return null;
            return Path.GetFullPath(trimmed).Replace('/', '\\');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public static IReadOnlyList<string> CollectCandidateKeys(
        string? targetInput,
        string? resolvedTargetPath,
        string? explicitShortcutAumid,
        IReadOnlyDictionary<string, string>? startMenuExeToAumid = null,
        IReadOnlyDictionary<string, string>? registryExeToAumid = null)
    {
        var keys = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? candidate)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
                keys.Add(candidate);
        }

        // 1. MSIX/UWP AppsFolder target (exact AUMID)
        if (!string.IsNullOrWhiteSpace(targetInput) &&
            targetInput.Trim().StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            Add(NormalizeAppId(targetInput));
        }

        // 2. Explicit managed .lnk PKEY_AppUserModel_ID
        Add(NormalizeAppId(explicitShortcutAumid));

        // 3. Normalized executable path + Start Menu / HKCU reverse AUMID lookup
        var normalizedExe = NormalizeExecutablePath(resolvedTargetPath) ?? NormalizeExecutablePath(targetInput);
        if (normalizedExe is not null)
        {
            if (startMenuExeToAumid is not null && startMenuExeToAumid.TryGetValue(normalizedExe, out var smAumid))
                Add(NormalizeAppId(smAumid));
            if (registryExeToAumid is not null && registryExeToAumid.TryGetValue(normalizedExe, out var regAumid))
                Add(NormalizeAppId(regAumid));
            Add(normalizedExe);
        }

        return keys;
    }

    /// <summary>Expands well-known Windows KnownFolder GUID prefixes used in wpndatabase.db PrimaryId values.</summary>
    public static string? ExpandKnownFolderPrimaryId(
        string? primaryId,
        IReadOnlyDictionary<string, string>? knownFolderRoots)
    {
        if (string.IsNullOrWhiteSpace(primaryId)) return null;
        var trimmed = primaryId.Trim();
        if (knownFolderRoots is null || trimmed.Length < 40 || trimmed[0] != '{')
            return trimmed;

        var close = trimmed.IndexOf('}');
        if (close <= 1) return trimmed;
        var guid = trimmed[..(close + 1)];
        if (!knownFolderRoots.TryGetValue(guid, out var root) || string.IsNullOrWhiteSpace(root))
            return trimmed;

        var remainder = trimmed[(close + 1)..].TrimStart('\\', '/');
        return NormalizeExecutablePath(Path.Combine(root, remainder)) ?? trimmed;
    }
}
