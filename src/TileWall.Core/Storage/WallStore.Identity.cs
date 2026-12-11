using System.Collections.Frozen;
using TileWall.Core.Entries;
using TileWall.Core.Wall;

namespace TileWall.Core.Storage;

public sealed partial class WallStore
{
    internal (LinkFields? Link, string? Url, string Sha256) ObserveManagedEntry(ManagedEntryReference entry)
    {
        var path = _paths.Entry(entry);
        // Keep the actual file protected against writes and replacement throughout
        // the COM read. GuardedWallLinks independently rechecks the path before IO.
        using var source = _files.OpenReadProtected(path);
        if (source.Length is < 1 or > EntryObservation.MaximumBytes)
            throw new InvalidDataException("Invalid or oversized shortcut.");
        var bytes = new byte[(int)source.Length];
        source.ReadExactly(bytes);
        var hash = Hash(bytes);
        return entry.Kind == ManagedEntryKind.Lnk
            ? (_links.Read(path), null, hash)
            : (null, UrlShortcut.ReadUrlLine(bytes), hash);
    }

    private static IEnumerable<WallMember> LaunchSources(WallDocument document) =>
        document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members)
            .Concat(document.RecentSeeds.Select(seed => seed.Source));

    private static HashSet<string> ActiveMemberIds(WallDocument document) =>
        LaunchSources(document)
            .Select(member => member.Id).ToHashSet(StringComparer.Ordinal);

    private sealed record EntryFact(LaunchIdentity Identity, string? Command);
    private sealed record ActiveLaunchFacts(FrozenDictionary<string, string> Commands, FrozenDictionary<string, string> Identities,
        FrozenDictionary<string, string> AppsFolderKeys)
    {
        internal static readonly ActiveLaunchFacts Empty = new(FrozenDictionary<string, string>.Empty,
            FrozenDictionary<string, string>.Empty, FrozenDictionary<string, string>.Empty);
    }

    private void ObserveIdentity(ManagedEntryKind kind, string path, byte[] bytes, string hash)
    {
        var key = IdentityFactKey(kind, hash);
        if (_identityFacts.ContainsKey(key)) return;
        ReadOnlyMemory<byte> idList = default;
        var fields = kind == ManagedEntryKind.Lnk && bytes.Length is > 0 and <= EntryObservation.MaximumBytes
            ? _links.ReadWithIdList(path, out idList) : null;
        var identity = EntryObservation.Observe(_identities, kind, path, bytes, fields, idList);
        var command = identity.Arguments.Length > 0 && fields?.TargetPath is { } rawPath
            ? LaunchCommandText.ForFile(identity with { Target = rawPath }) ?? LaunchCommandText.ForFile(identity)
            : null;
        _identityFacts.Add(key, new(identity, command));
    }

    private ActiveLaunchFacts GroupLaunchFacts(WallDocument document, WallJournal journal,
        bool validateIdentities = true)
    {
        var hashes = journal.Observed.ToDictionary(entry => entry.MemberId, entry => entry.Hash, StringComparer.Ordinal);
        foreach (var operation in journal.Ops)
            if (operation.NewPath is not null && operation.NewHash is { } hash) hashes[operation.MemberId] = hash;
        return GroupLaunchFacts(document, hashes, validateIdentities);
    }

    private ActiveLaunchFacts GroupLaunchFacts(WallDocument document,
        IReadOnlyDictionary<string, string> hashes, bool validateIdentities = true)
    {
        var commands = new Dictionary<string, string>(StringComparer.Ordinal);
        var activityIdentities = new Dictionary<string, string>(StringComparer.Ordinal);
        var appsFolderKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in document.Lanes.SelectMany(lane => lane.Groups))
        {
            var identities = validateIdentities ? new HashSet<string>(StringComparer.Ordinal) : null;
            foreach (var member in group.Members) Add(member, identities, $"DUPLICATE_GROUP_LAUNCH:{group.Id}");
        }
        var seedIdentities = validateIdentities ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (var seed in document.RecentSeeds) Add(seed.Source, seedIdentities, "DUPLICATE_RECENT_SEED_LAUNCH");
        return new(commands.ToFrozenDictionary(StringComparer.Ordinal), activityIdentities.ToFrozenDictionary(StringComparer.Ordinal),
            appsFolderKeys.ToFrozenDictionary(StringComparer.Ordinal));

        void Add(WallMember member, HashSet<string>? identities, string duplicateError)
        {
            if (member.Entry is not { } entry) return;
            if (!hashes.TryGetValue(member.Id, out var hash) ||
                !_identityFacts.TryGetValue(IdentityFactKey(entry.Kind, hash), out var fact))
            {
                if (validateIdentities) throw new IOException($"Entry identity was not observed for this transaction: {member.Id}");
                return;
            }
            if (identities?.Add(fact.Identity.Key) == false) throw new InvalidDataException(duplicateError);
            if (fact.Command is { } command) commands[member.Id] = command;
            if (fact.Identity.StableAppsFolderLaunchKey is { } app) appsFolderKeys[member.Id] = app;
            if (RecentUsageRules.IsEligibleSource(member) && !fact.Identity.Key.StartsWith("opaque-url:", StringComparison.Ordinal))
                activityIdentities.Add(member.Id, fact.Identity.Key);
        }
    }

    private static string IdentityFactKey(ManagedEntryKind kind, string hash) => $"{kind}:{hash}";
}
