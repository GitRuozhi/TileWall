using System.Text.Json.Serialization;
using TileWall.Core.Components;
using TileWall.Core.Grid;
using TileWall.Core.Imaging;
using TileWall.Core.Storage;
using TileWall.Core.Wall;

namespace TileWall.Core.Exchange;

// The wall payload projects active content only. Shared settings have a separate package entry.
public sealed record WallPackageContent
{
    public required int Columns { get; init; }
    public required int Rows { get; init; }
    public required IReadOnlyList<WallPackageLane> Lanes { get; init; }
    public required IReadOnlyList<WallPackageGroup> Groups { get; init; }
    public required IReadOnlyList<WallPackageMember> Members { get; init; }
    public IReadOnlyList<WallPackageGalleryReference> Galleries { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasRecentlyUsedGroup { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasRecentlyAddedGroup { get; init; }

    /// <summary>Project only selected active members; source lanes and local geometry stay intact.</summary>
    public static WallPackageContent FromSelection(WallDocument document, IEnumerable<string> selectedMemberIds)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(selectedMemberIds);
        var selected = selectedMemberIds.ToHashSet(StringComparer.Ordinal);
        if (selected.Count == 0 || selected.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Select at least one active wall member.");
        var active = document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members)
            .ToDictionary(member => member.Id, StringComparer.Ordinal);
        if (selected.Any(id => !active.ContainsKey(id)))
            throw new InvalidDataException("Selected member no longer belongs to the active wall.");
        var completeWall = selected.Count == active.Count;
        bool IncludeGroup(StartGroup group) => !group.IsAutomatic && (group.Members.Any(member => selected.Contains(member.Id)) ||
            completeWall && group.Members.Count == 0 && group.ReservedRows is > 0);
        var lanes = document.Lanes.Select(lane => new WallPackageLane(lane.Groups
            .Where(IncludeGroup).Select(group => group.Id).ToArray())).ToArray();
        var groups = document.Lanes.SelectMany(lane => lane.Groups).Where(IncludeGroup)
            .Select(group => new WallPackageGroup(group.Id, group.Title, group.Members.Where(member => selected.Contains(member.Id)).Select(member => member.Id).ToArray())
            { ReservedRows = group.Members.All(member => selected.Contains(member.Id)) ? group.ReservedRows : null }).ToArray();
        return WallPackageJson.Freeze(new()
        {
            Columns = document.Columns, Rows = document.Rows, Lanes = lanes, Groups = groups,
            HasRecentlyUsedGroup = document.Lanes.SelectMany(lane => lane.Groups).Any(group => group.IsRecentlyUsed),
            HasRecentlyAddedGroup = document.Lanes.SelectMany(lane => lane.Groups).Any(group => group.Kind == StartGroupKind.RecentlyAdded),
            Members = document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members)
                .Where(member => selected.Contains(member.Id)).Select(WallPackageMember.FromMember).ToArray(),
            Galleries = document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members)
                .Where(member => selected.Contains(member.Id)).Select(member => member.Images.ManagedGallery)
                .OfType<ManagedGalleryReference>().Distinct().OrderBy(gallery => gallery.ContentId, StringComparer.Ordinal)
                .Select(gallery => new WallPackageGalleryReference(gallery.ContentId, gallery.ManifestSha256)).ToArray(),
        });
    }

    public WallDocument ToDocument()
    {
        var members = Members.ToDictionary(m => m.Id, m => m.ToMember(), StringComparer.Ordinal);
        var groups = Groups.ToDictionary(g => g.Id, g => new StartGroup
        {
            Id = g.Id, Title = g.Title, Members = g.MemberIds.Select(id => members[id]).ToArray(), ReservedRows = g.ReservedRows,
        }, StringComparer.Ordinal);
        return WallJson.Freeze(new WallDocument
        {
            Columns = Columns, Rows = Rows,
            Lanes = Lanes.Select(l => new WallLane { Groups = l.GroupIds.Select(id => groups[id]).ToArray() }).ToArray(),
        });
    }
}

public sealed record WallPackageLane(IReadOnlyList<string> GroupIds);
public sealed record WallPackageGroup(string Id, string? Title, IReadOnlyList<string> MemberIds)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ReservedRows { get; init; }
}
public sealed record WallPackageGalleryReference(string Id, string ManifestSha256);

/// <summary>Exchange projection of a per-state appearance override (never carries sender local paths).</summary>
public sealed record WallPackageAppearanceVariant
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BackgroundColor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ManagedMediaReference? Media { get; init; }
}

/// <summary>Exchange projection: a managed folder is a logical package ID, never a sender path.</summary>
public sealed record WallPackageImageSource
{
    public MemberImageSourceKind Kind { get; init; } = MemberImageSourceKind.Automatic;
    public string? Path { get; init; }
    public ManagedMediaReference? Media { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutoAppearance { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ResponsiveAppearanceMode ResponsiveMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public IconSourcePreference IconSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, WallPackageAppearanceVariant>? AppearanceVariants { get; init; }
    public string? GalleryId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomaticIconSeries? IconSeries { get; init; }

    internal static WallPackageImageSource From(MemberImageSource source)
    {
        Dictionary<string, WallPackageAppearanceVariant>? variants = null;
        if (source.AppearanceVariants is { Count: > 0 })
        {
            variants = new Dictionary<string, WallPackageAppearanceVariant>(StringComparer.Ordinal);
            foreach (var (key, variant) in source.AppearanceVariants)
            {
                if (variant is null) continue;
                var projected = new WallPackageAppearanceVariant
                {
                    BackgroundColor = variant.BackgroundColor,
                    Media = variant.Media,
                };
                if (projected.BackgroundColor is not null || projected.Media is not null)
                    variants[key] = projected;
            }
            if (variants.Count == 0) variants = null;
        }
        return new()
        {
            Kind = source.Kind, Media = source.Media,
            AutoAppearance = source.AutoAppearance,
            ResponsiveMode = source.ResponsiveMode,
            IconSource = source.IconSource,
            AppearanceVariants = variants,
            IconSeries = source.IconSeries,
            Path = source.ManagedGallery is null && source.Media is null ? source.Path : null,
            GalleryId = source.ManagedGallery?.ContentId,
        };
    }

    internal MemberImageSource ToSource()
    {
        Dictionary<string, AppearanceVariant>? variants = null;
        if (AppearanceVariants is { Count: > 0 })
        {
            variants = new Dictionary<string, AppearanceVariant>(StringComparer.Ordinal);
            foreach (var (key, variant) in AppearanceVariants)
            {
                if (variant is null) continue;
                var restored = new AppearanceVariant
                {
                    BackgroundColor = variant.BackgroundColor,
                    Media = variant.Media,
                };
                if (!restored.IsEmpty) variants[key] = restored;
            }
            if (variants.Count == 0) variants = null;
        }
        return new()
        {
            Kind = Kind, Path = GalleryId is null ? Path : null, Media = Media,
            AutoAppearance = AutoAppearance,
            ResponsiveMode = ResponsiveMode,
            IconSource = IconSource,
            AppearanceVariants = variants,
            IconSeries = IconSeries,
            ManagedGallery = GalleryId is { } id ? new(id, id) : null,
        };
    }

    public bool Equals(WallPackageImageSource? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return Kind == other.Kind &&
               Path == other.Path &&
               Equals(Media, other.Media) &&
               AutoAppearance == other.AutoAppearance &&
               ResponsiveMode == other.ResponsiveMode &&
               IconSource == other.IconSource &&
               VariantsEqual(AppearanceVariants, other.AppearanceVariants) &&
               GalleryId == other.GalleryId &&
               Equals(IconSeries, other.IconSeries);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(Path);
        hash.Add(Media);
        hash.Add(AutoAppearance);
        hash.Add(ResponsiveMode);
        hash.Add(IconSource);
        if (AppearanceVariants is { Count: > 0 })
        {
            foreach (var (key, value) in AppearanceVariants.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                hash.Add(key, StringComparer.Ordinal);
                hash.Add(value);
            }
        }
        hash.Add(GalleryId);
        hash.Add(IconSeries);
        return hash.ToHashCode();
    }

    private static bool VariantsEqual(
        IReadOnlyDictionary<string, WallPackageAppearanceVariant>? left,
        IReadOnlyDictionary<string, WallPackageAppearanceVariant>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || left.Count == 0) return right is null || right.Count == 0;
        if (right is null || left.Count != right.Count) return false;
        foreach (var (key, value) in left)
            if (!right.TryGetValue(key, out var other) || !Equals(value, other)) return false;
        return true;
    }
}
public readonly record struct WallPackageBounds(int Column, int Row, int Width, int Height)
{
    public static implicit operator GridRect(WallPackageBounds value) => new(value.Column, value.Row, value.Width, value.Height);
    public static implicit operator WallPackageBounds(GridRect value) => new(value.Column, value.Row, value.Width, value.Height);
}

public sealed record WallPackageMember
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required WallPackageBounds LocalBounds { get; init; }
    public MemberVisual Visual { get; init; } = new();
    public ManagedEntryKind? EntryKind { get; init; }
    public string? TargetInput { get; init; }
    public string? SourceShortcutPath { get; init; }
    public string? TargetDisplayName { get; init; }
    public WallPackageImageSource Images { get; init; } = new();
    public MemberImageDisplay ImageDisplay { get; init; } = new();
    public ImageRotationInterval RotationInterval { get; init; } = ImageRotationInterval.Minute1;
    public IReadOnlyList<WallPackageBounds>? Partitions { get; init; }
    public string? TimeFormat { get; init; }
    public string? DateFormat { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ClockDisplayParts? DisplayParts { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecondaryCalendar { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WeatherProvider? WeatherProvider { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NotificationsMuted { get; init; }

    internal static WallPackageMember FromMember(WallMember member)
    {
        if (member is WeatherMember weather)
            return new()
            {
                Id = weather.Id, Kind = "weather", LocalBounds = weather.LocalBounds,
                WeatherProvider = weather.Provider, Images = new() { Kind = MemberImageSourceKind.None },
            };
        return new()
        {
            Id = member.Id,
            Kind = member switch
            {
                TileMember => "tile", PuzzleMember => "puzzle", ClockMember => "clock",
                SearchMember => "search", CalendarMember => "calendar", _ => throw new InvalidDataException("Unknown member kind."),
            },
            LocalBounds = member.LocalBounds, Visual = member.Visual, EntryKind = member.Entry?.Kind,
            TargetInput = member.TargetInput, SourceShortcutPath = member.SourceShortcutPath,
            TargetDisplayName = member.TargetDisplayName ?? MemberPresentationRules.AutomaticTitle(member.SourceShortcutPath ?? member.TargetInput),
            Images = WallPackageImageSource.From(member.Images), ImageDisplay = member.ImageDisplay,
            RotationInterval = member.RotationInterval,
            Partitions = member is PuzzleMember puzzle ? puzzle.Partitions.Select(part => (WallPackageBounds)part).ToArray() : null,
            TimeFormat = member is ClockMember clock ? clock.TimeFormat : null,
            DateFormat = member is ClockMember clock2 ? clock2.DateFormat : null,
            DisplayParts = (member as ClockMember)?.DisplayParts,
            SecondaryCalendar = (member as CalendarMember)?.SecondaryCalendar,
            NotificationsMuted = member is TileMember tile && tile.NotificationsMuted,
        };
    }

    public WallMember ToMember(string? remappedId = null)
    {
        var id = remappedId ?? Id;
        WallMember member = Kind switch
        {
            "tile" => new TileMember { Id = id, LocalBounds = LocalBounds, NotificationsMuted = NotificationsMuted },
            "puzzle" => new PuzzleMember { Id = id, LocalBounds = LocalBounds, Partitions = Partitions?.Select(p => (GridRect)p).ToArray() ?? throw new InvalidDataException("Missing partitions.") },
            "clock" => new ClockMember
            {
                Id = id, LocalBounds = LocalBounds, DisplayParts = DisplayParts,
                TimeFormat = TimeFormat ?? ClockFormatOptions.DefaultTimeFormat,
                DateFormat = DateFormat ?? ClockFormatOptions.DefaultDateFormat,
            },
            "search" => new SearchMember { Id = id, LocalBounds = LocalBounds },
            "calendar" => new CalendarMember { Id = id, LocalBounds = LocalBounds, SecondaryCalendar = SecondaryCalendar },
            "weather" => new WeatherMember
            {
                Id = id, LocalBounds = LocalBounds,
                Provider = WeatherProvider ?? throw new InvalidDataException("Missing weather provider."),
            },
            _ => throw new InvalidDataException("Unknown member kind."),
        };
        return member with
        {
            Visual = Visual, Entry = EntryKind is { } kind ? new(id, $"Objects/{id}/entry.{(kind == ManagedEntryKind.Lnk ? "lnk" : "url")}", kind) : null,
            TargetInput = TargetInput, SourceShortcutPath = SourceShortcutPath, TargetDisplayName = TargetDisplayName,
            ResourceOrigin = MemberResourceOrigin.Package,
            Images = Images.Kind == MemberImageSourceKind.Automatic && Images.IconSeries is null
                ? new() { Kind = MemberImageSourceKind.None } : Images.ToSource(),
            ImageDisplay = ImageDisplay, RotationInterval = RotationInterval,
        };
    }
}
