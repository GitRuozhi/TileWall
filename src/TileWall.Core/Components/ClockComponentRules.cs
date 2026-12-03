using TileWall.Core.Grid;
using TileWall.Core.Wall;

namespace TileWall.Core.Components;

[Flags]
public enum ClockDisplayParts
{
    None = 0,
    Analog = 1,
    Digital = 2,
    Weekday = 4,
    Gregorian = 8,
    Alternate = 16,
}

public static class ClockComponentRules
{
    private const ClockDisplayParts KnownParts = ClockDisplayParts.Analog | ClockDisplayParts.Digital |
        ClockDisplayParts.Weekday | ClockDisplayParts.Gregorian | ClockDisplayParts.Alternate;
    private static readonly GridSize LegacyLargeSize = MemberSizeRules.TileBounds(TileSizePreset.Large).Size;

    internal static IReadOnlyList<TileSizePreset> SizePresets { get; } = Array.AsReadOnly<TileSizePreset>(
        [TileSizePreset.Small, TileSizePreset.Medium, TileSizePreset.Wide]);

    internal static bool IsCurrentSize(GridSize size) =>
        SizePresets.Any(preset => MemberSizeRules.TileBounds(preset).Size == size);

    public static TileSizePreset ClosestSize(GridSize size) => SizePresets
        .MinBy(preset => (Distance(size, preset), Area(preset)));

    public static ClockDisplayParts DefaultParts(TileSizePreset size) => size switch
    {
        TileSizePreset.Small => ClockDisplayParts.Analog,
        TileSizePreset.Medium => ClockDisplayParts.Digital,
        TileSizePreset.Wide => ClockDisplayParts.Analog | ClockDisplayParts.Digital,
        TileSizePreset.Large => ClockDisplayParts.Analog | ClockDisplayParts.Digital | ClockDisplayParts.Weekday |
            ClockDisplayParts.Gregorian,
        _ => throw new ArgumentOutOfRangeException(nameof(size)),
    };

    public static ClockDisplayParts PartsFor(ClockMember clock) =>
        clock.DisplayParts ?? DefaultParts(ClosestSize(clock.LocalBounds.Size));

    internal static bool IsValid(ClockMember clock) => clock.DisplayParts is { } parts
        ? (parts & ~KnownParts) == 0 && (IsCurrentSize(clock.LocalBounds.Size) || clock.LocalBounds.Size == LegacyLargeSize)
        : ClockFormatOptions.IsValid(clock.TimeFormat, clock.DateFormat);

    internal static bool RequiresUpgrade(WallDocument document) =>
        document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members).Any(RequiresUpgrade);

    private static bool RequiresUpgrade(WallMember member) => member is ClockMember clock &&
        (clock.DisplayParts is null || clock.LocalBounds.Size == LegacyLargeSize);

    internal static WallDocument UpgradeActive(WallDocument document, WallMetrics? metrics = null)
    {
        if (!RequiresUpgrade(document)) return document;
        metrics ??= new WallMetrics();
        return document with
        {
            Lanes = document.Lanes.Select(lane => lane with
            {
                Groups = lane.Groups.Select((group, index) => UpgradeGroup(group,
                    index == lane.Groups.Count - 1
                        ? WallLayoutEngine.MaxMemberRowsForGroup(lane.Groups, index, document.Rows, metrics)
                        : null)).ToArray(),
            }).ToArray(),
        };
    }

    internal static WallLayoutResult UpgradePlacement(WallLayoutResult layout, WallMetrics? metrics)
    {
        if (layout.Proposal is not { } proposal) return layout;
        var document = UpgradeActive(proposal.Document, metrics);
        return ReferenceEquals(document, proposal.Document) ? layout : layout with
        {
            Proposal = proposal with { Document = document, Geometry = WallLayoutEngine.Measure(document, metrics) },
        };
    }

    internal static StartGroup UpgradeGroup(StartGroup group, int? availableRows = null, bool retainFootprint = true)
    {
        if (!group.Members.Any(RequiresUpgrade)) return group;
        var height = availableRows ?? WallLayoutEngine.EffectiveGroupRows(group);
        var members = group.Members.ToArray();
        for (var i = 0; i < members.Length; i++)
        {
            if (members[i] is ClockMember clock && RequiresUpgrade(clock))
                members[i] = UpgradePlaced(clock, height, members.Where((_, index) => index != i));
        }
        var upgraded = group with { Members = members };
        return retainFootprint ? WallLayoutEngine.PreserveGroupFootprint(group, upgraded) : upgraded;
    }

    internal static ClockMember UpgradePlaced(ClockMember clock, int groupRows, IEnumerable<WallMember> neighbors)
    {
        var preferred = ClosestSize(clock.LocalBounds.Size);
        foreach (var preset in SizePresets
            .Where(preset => Area(preset) <= Area(preferred)).OrderByDescending(Area))
        {
            var size = MemberSizeRules.TileBounds(preset);
            var bounds = clock.LocalBounds with { Width = size.Width, Height = size.Height };
            if (bounds.Right <= WallLayoutEngine.CellsPerLane && bounds.Bottom <= groupRows &&
                !neighbors.Any(member => member.LocalBounds.Intersects(bounds)))
                return clock with { LocalBounds = bounds, DisplayParts = clock.DisplayParts ?? DefaultParts(preset) };
        }
        return clock;
    }

    private static int Distance(GridSize size, TileSizePreset preset)
    {
        var bounds = MemberSizeRules.TileBounds(preset);
        return Math.Abs(size.Columns - bounds.Width) + Math.Abs(size.Rows - bounds.Height);
    }

    private static int Area(TileSizePreset preset)
    {
        var bounds = MemberSizeRules.TileBounds(preset);
        return bounds.Width * bounds.Height;
    }
}
