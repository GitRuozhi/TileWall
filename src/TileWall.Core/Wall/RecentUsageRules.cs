using TileWall.Core.Grid;

namespace TileWall.Core.Wall;

internal sealed record RecentUsageEntry(string Identity, string SourceMemberId, DateTimeOffset SourceAt, bool IsMedium,
    IReadOnlyList<DateTimeOffset> Records);

internal sealed record RecentSeed(TileMember Source, DateTimeOffset SeededAt);

internal readonly record struct RecentLaunch(string MemberId, string Identity, DateTimeOffset At);

public sealed record RecentWallItem(WallMember Source, GridRect Bounds)
{
    public bool IsMedium => Bounds.Width == 2;
    internal bool IsSeed { get; init; }
    internal bool IsRecentlyAdded { get; init; }
    internal string? SourceRevision { get; init; }
}

public static class RecentUsageRules
{
    public const int GroupRows = AutoGroupRules.DefaultRecentlyUsedRows;
    private const int MediumLimit = AutoGroupRules.DefaultRecentlyUsedMediumCount;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private static StartGroup? AutomaticGroup(WallDocument document, StartGroupKind kind) =>
        document.Lanes.SelectMany(lane => lane.Groups).FirstOrDefault(group => group.Kind == kind);

    public static bool IsEligibleSource(WallMember member) =>
        member is TileMember or PuzzleMember && member.Entry is not null;

    internal static bool HasExpiredRecords(WallDocument document, IReadOnlyDictionary<string, string> identities,
        DateTimeOffset now) =>
        document.RecentUsage.Any(entry => entry.Records[0] < now - Retention) ||
        document.RecentSeeds.Any(seed => !ShouldKeepSeed(seed, document.RecentUsage, identities, now));

    internal static bool ShouldKeepSeed(RecentSeed seed, IReadOnlyList<RecentUsageEntry> activity,
        IReadOnlyDictionary<string, string> identities, DateTimeOffset now) =>
        seed.SeededAt >= now - Retention ||
        identities.TryGetValue(seed.Source.Id, out var identity) &&
        activity.Any(entry => entry.Identity == identity && entry.Records[^1] >= now - Retention);

    internal static IReadOnlyList<RecentUsageEntry> Update(IReadOnlyList<RecentUsageEntry> current,
        IReadOnlyDictionary<string, string> activeIdentities, IReadOnlyList<RecentLaunch> launches,
        string? fixedMemberId, DateTimeOffset now, bool cleanExpired, int? mediumLimit = null)
    {
        var limit = mediumLimit ?? MediumLimit;
        var cutoff = now - Retention;
        var sources = activeIdentities.ToLookup(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
        var entries = new Dictionary<string, RecentUsageEntry>(StringComparer.Ordinal);
        var order = new LinkedList<string>();
        foreach (var entry in current)
        {
            if (!sources.Contains(entry.Identity)) continue;
            var records = cleanExpired && entry.Records[0] < cutoff
                ? entry.Records.Where(at => at >= cutoff).ToArray()
                : entry.Records;
            if (records.Count == 0) continue;
            var item = records == entry.Records ? entry : entry with { Records = records };
            if (activeIdentities.GetValueOrDefault(item.SourceMemberId) != item.Identity)
                item = item with { SourceMemberId = sources[item.Identity].First() };
            entries.Add(item.Identity, item);
            order.AddLast(item.Identity);
        }

        var observations = launches;
        if (fixedMemberId is not null && activeIdentities.TryGetValue(fixedMemberId, out var fixedIdentity))
            observations = [.. launches, new(fixedMemberId, fixedIdentity, now)];
        foreach (var launch in observations.OrderBy(launch => launch.At))
        {
            if (launch.At < cutoff || activeIdentities.GetValueOrDefault(launch.MemberId) != launch.Identity)
                continue;
            entries.TryGetValue(launch.Identity, out var before);
            var isActive = before is not null && before.Records[^1] >= launch.At - Retention;
            var entry = before ?? new(launch.Identity, launch.MemberId, launch.At, false, []);
            if (launch.At >= entry.SourceAt)
                entry = entry with { SourceMemberId = launch.MemberId, SourceAt = launch.At };
            entry = Record(entry with { IsMedium = isActive && entry.IsMedium }, launch.At);
            if (!entry.IsMedium && (entry.Records.Count(at => at >= launch.At.AddDays(-1) && at <= launch.At) >= 3 ||
                                    entry.Records.Count(at => at >= launch.At.AddDays(-7) && at <= launch.At) >= 10))
            {
                var medium = Ranked(order, entries, launch.At - Retention, isMedium: true).ToArray();
                if (limit > 0 && medium.Length >= limit)
                {
                    var last = medium[^1];
                    InsertFirst(Record(last with { IsMedium = false }, launch.At));
                }
                entry = entry with { IsMedium = limit > 0 };
            }
            InsertFirst(entry);
        }
        var updated = order.Select(identity => entries[identity]).ToArray();
        return current.SequenceEqual(updated) ? current : updated;

        void InsertFirst(RecentUsageEntry entry)
        {
            entries[entry.Identity] = entry;
            order.Remove(entry.Identity);
            order.AddFirst(entry.Identity);
        }
    }

    private static RecentUsageEntry Record(RecentUsageEntry entry, DateTimeOffset at) =>
        entry with
        {
            Records = entry.Records.Append(at).Order().ToArray(),
        };

    private static IEnumerable<RecentUsageEntry> Ranked(IEnumerable<string> order,
        Dictionary<string, RecentUsageEntry> entries, DateTimeOffset cutoff, bool isMedium) =>
        order.Select(identity => entries[identity]).Where(entry => entry.IsMedium == isMedium && entry.Records[^1] >= cutoff)
            .OrderByDescending(entry => entry.Records[^1]);

    internal static IReadOnlyList<RecentWallItem> Project(WallDocument document,
        IReadOnlyDictionary<string, string> identities, DateTimeOffset now)
    {
        var cutoff = now - Retention;
        var sources = document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members)
            .Where(member => identities.ContainsKey(member.Id)).ToLookup(member => identities[member.Id], StringComparer.Ordinal);
        var seeds = document.RecentSeeds.Where(seed => identities.ContainsKey(seed.Source.Id))
            .ToLookup(seed => identities[seed.Source.Id], StringComparer.Ordinal);
        var recent = new List<DisplayCandidate>();
        var displayed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in document.RecentUsage.Where(entry => entry.Records[^1] >= cutoff)
                     .OrderByDescending(entry => entry.Records[^1]))
        {
            var source = sources[entry.Identity].FirstOrDefault(member => member.Id == entry.SourceMemberId)
                ?? sources[entry.Identity].FirstOrDefault();
            if (source is not null)
                recent.Add(new(source, entry.IsMedium, IsSeed: false));
            else if (seeds[entry.Identity].FirstOrDefault() is { } seed)
                recent.Add(new(seed.Source, entry.IsMedium, IsSeed: true));
            else continue;
            displayed.Add(entry.Identity);
        }
        foreach (var seed in document.RecentSeeds)
        {
            if (seed.SeededAt < cutoff || !identities.TryGetValue(seed.Source.Id, out var identity) ||
                !displayed.Add(identity)) continue;
            var source = sources[identity].FirstOrDefault();
            recent.Add(new(source ?? seed.Source, IsMedium: false, IsSeed: source is null));
        }

        var mediumLimit = MediumLimitFor(document);
        var rows = AutomaticGroup(document, StartGroupKind.RecentlyUsed)?.AutomaticRows ?? GroupRows;
        var result = new List<RecentWallItem>();
        var mediumEntries = recent.Take(mediumLimit).ToArray();
        for (var index = 0; index < mediumEntries.Length; index++)
        {
            var band = index / AutoGroupRules.MediumColumns;
            var column = index % AutoGroupRules.MediumColumns * 2;
            result.Add(new(mediumEntries[index].Source, new(column, band * 2, 2, 2))
            {
                IsSeed = mediumEntries[index].IsSeed,
            });
        }
        var bands = mediumEntries.Length / AutoGroupRules.MediumColumns;
        var partial = mediumEntries.Length % AutoGroupRules.MediumColumns;
        bool IsMediumCell(int row, int column) =>
            row / 2 < bands || (row / 2 == bands && column < partial * 2);
        var small = recent.Skip(mediumEntries.Length)
            .Take(rows * WallLayoutEngine.CellsPerLane - mediumEntries.Length * 4).ToArray();
        var smallIndex = 0;
        for (var row = 0; row < rows && smallIndex < small.Length; row++)
        {
            for (var column = 0; column < WallLayoutEngine.CellsPerLane && smallIndex < small.Length; column++)
            {
                if (IsMediumCell(row, column)) continue;
                result.Add(new(small[smallIndex].Source, new(column, row, 1, 1)) { IsSeed = small[smallIndex].IsSeed });
                smallIndex++;
            }
        }
        return result;
    }

    private sealed record DisplayCandidate(WallMember Source, bool IsMedium, bool IsSeed);

    internal static int MediumLimitFor(WallDocument document) =>
        AutomaticGroup(document, StartGroupKind.RecentlyUsed)?.AutomaticMediumCount ?? MediumLimit;

    internal static bool IsValid(IReadOnlyList<RecentUsageEntry>? entries)
    {
        if (entries is null) return false;
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Identity) || !identities.Add(entry.Identity) ||
                string.IsNullOrWhiteSpace(entry.SourceMemberId) || entry.Records is not { Count: > 0 } ||
                entry.SourceAt > entry.Records[^1])
                return false;
            for (var index = 1; index < entry.Records.Count; index++)
                if (entry.Records[index] < entry.Records[index - 1]) return false;
        }
        return true;
    }
}
