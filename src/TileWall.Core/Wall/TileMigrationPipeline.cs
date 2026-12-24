using TileWall.Core.Entries;
using TileWall.Core.Storage;

namespace TileWall.Core.Wall;

/// <summary>Result of migrating a single wall member.</summary>
public sealed record TileMigrationMemberResult(WallMember Member, EntryChange? EntryChange = null);

/// <summary>Planned, atomic migration output for a wall document.</summary>
public sealed record TileMigrationPlan(
    WallDocument Document,
    IReadOnlyList<EntryChange> EntryChanges,
    IReadOnlyList<string> AppliedActionIds)
{
    public bool HasChanges => AppliedActionIds.Count > 0;
}

/// <summary>Idempotent, single-member migration rule executed during trusted wall open.</summary>
public interface ITileMigrationAction
{
    string Id { get; }

    bool Matches(WallMember member, Func<WallMember, string?>? readManagedShellTarget = null);

    TileMigrationMemberResult? Migrate(
        WallMember member,
        Func<WallMember, string?>? readManagedShellTarget = null,
        Func<string, string>? resolveShellIdentityKey = null);
}

/// <summary>Ordered, idempotent pipeline for silently upgrading legacy tiles during trusted open.</summary>
public sealed class TileMigrationPipeline
{
    public static TileMigrationPipeline Default { get; } = new([new ControlPanelHomeMigration()]);

    public TileMigrationPipeline(IEnumerable<ITileMigrationAction> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        var list = actions.ToArray();
        if (list.Any(action => action is null || string.IsNullOrWhiteSpace(action.Id)))
            throw new ArgumentException("Migration actions must be non-null with non-empty IDs.", nameof(actions));
        Actions = Array.AsReadOnly(list);
    }

    public IReadOnlyList<ITileMigrationAction> Actions { get; }

    public bool RequiresMigration(WallDocument document, Func<WallMember, string?>? readManagedShellTarget = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Actions.Count == 0) return false;
        foreach (var member in document.EnumerateAllMembers())
        {
            foreach (var action in Actions)
            {
                if (action.Matches(member, readManagedShellTarget))
                    return true;
            }
        }
        return false;
    }

    public TileMigrationPlan Plan(
        WallDocument document,
        Func<WallMember, string?>? readManagedShellTarget = null,
        Func<string, string>? resolveShellIdentityKey = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Actions.Count == 0) return new TileMigrationPlan(document, [], []);

        var anyChanged = false;
        var entryChangesByMember = new Dictionary<string, EntryChange>(StringComparer.Ordinal);
        var entryChangeOrder = new List<string>();
        var appliedActions = new List<string>();
        var appliedActionSet = new HashSet<string>(StringComparer.Ordinal);

        WallMember MigrateMember(WallMember member)
        {
            var current = member;
            foreach (var action in Actions)
            {
                if (!action.Matches(current, readManagedShellTarget)) continue;
                var result = action.Migrate(current, readManagedShellTarget, resolveShellIdentityKey);
                if (result is null) continue;
                anyChanged = true;
                current = result.Member;
                if (appliedActionSet.Add(action.Id))
                    appliedActions.Add(action.Id);
                if (result.EntryChange is { } change)
                {
                    if (!entryChangesByMember.ContainsKey(change.MemberId))
                        entryChangeOrder.Add(change.MemberId);
                    entryChangesByMember[change.MemberId] = change;
                }
            }
            return current;
        }

        var lanes = document.Lanes.Select(lane =>
        {
            var laneChanged = false;
            var groups = lane.Groups.Select(group =>
            {
                var groupChanged = false;
                var members = new WallMember[group.Members.Count];
                for (var i = 0; i < group.Members.Count; i++)
                {
                    var original = group.Members[i];
                    var migrated = MigrateMember(original);
                    members[i] = migrated;
                    if (!ReferenceEquals(original, migrated)) groupChanged = true;
                }
                if (groupChanged) laneChanged = true;
                return groupChanged ? group with { Members = members } : group;
            }).ToArray();
            return laneChanged ? lane with { Groups = groups } : lane;
        }).ToArray();

        var inactiveChanged = false;
        var inactive = new WallMember[document.InactiveMembers.Count];
        for (var i = 0; i < document.InactiveMembers.Count; i++)
        {
            var original = document.InactiveMembers[i];
            var migrated = MigrateMember(original);
            inactive[i] = migrated;
            if (!ReferenceEquals(original, migrated)) inactiveChanged = true;
        }

        if (!anyChanged)
            return new TileMigrationPlan(document, [], []);

        var updatedDocument = document with
        {
            Lanes = lanes,
            InactiveMembers = inactiveChanged ? inactive : document.InactiveMembers,
        };
        var changes = entryChangeOrder.Select(id => entryChangesByMember[id]).ToArray();
        return new TileMigrationPlan(updatedDocument, changes, appliedActions);
    }
}

/// <summary>Upgrades legacy All-Control-Panel-Items tiles to Control Panel Home.</summary>
public sealed class ControlPanelHomeMigration : ITileMigrationAction
{
    public const string ActionId = "control-panel-home";
    public const string TargetParsingName = "shell:::{26EE0668-A00A-44D7-9371-BEB064C98683}";

    private static readonly HashSet<string> LegacyTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "shell:ControlPanelFolder",
        "::{21EC2020-3AEA-1069-A2DD-08002B30309D}",
        "shell:::{21EC2020-3AEA-1069-A2DD-08002B30309D}",
        "::{26EE0668-A00A-44D7-9371-BEB064C98683}\\0",
        "shell:::{26EE0668-A00A-44D7-9371-BEB064C98683}\\0",
    };

    public string Id => ActionId;

    public bool Matches(WallMember member, Func<WallMember, string?>? readManagedShellTarget = null)
    {
        if (member is not TileMember tile) return false;
        if (IsLegacyTarget(tile.TargetInput)) return true;
        if (readManagedShellTarget is not null && tile.Entry is { Kind: ManagedEntryKind.Lnk })
            return IsLegacyTarget(readManagedShellTarget(tile));
        return false;
    }

    public TileMigrationMemberResult? Migrate(
        WallMember member,
        Func<WallMember, string?>? readManagedShellTarget = null,
        Func<string, string>? resolveShellIdentityKey = null)
    {
        if (member is not TileMember tile || !Matches(tile, readManagedShellTarget))
            return null;

        var updated = tile with { TargetInput = TargetParsingName };
        if (tile.Entry is null)
            return new TileMigrationMemberResult(updated);

        var identityKey = (resolveShellIdentityKey ?? DefaultShellIdentityKey)(TargetParsingName);
        var entryChange = new EntryChange.CreateShellLink(tile.Id, TargetParsingName, identityKey);
        return new TileMigrationMemberResult(updated, entryChange);
    }

    public static bool IsLegacyTarget(string? target) =>
        !string.IsNullOrWhiteSpace(target) && LegacyTargets.Contains(target.Trim());

    private static string DefaultShellIdentityKey(string parsingName) =>
        LaunchIdentityService.ForShell(parsingName).Key;
}
