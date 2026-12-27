using System.Text.Json;
using System.Text.Json.Serialization;
using TileWall.Core.Storage;
using TileWall.Core.Components;
using TileWall.Core.Grid;
using TileWall.Core.Imaging;
using TileWall.Core.Settings;

namespace TileWall.Core.Wall;

/// <summary>Wall state. Storage uses a temporary joint document; the session retains only its active view.</summary>
public sealed record WallDocument
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }

    [JsonIgnore]
    internal UserDataFormatMetadata? StorageMetadata { get; init; }

    [JsonIgnore]
    internal IReadOnlyList<RecentUsageEntry> RecentUsage { get; init; } = [];

    [JsonIgnore]
    internal IReadOnlyList<RecentSeed> RecentSeeds { get; init; } = [];

    internal const int RecentSeedLimit = WallLayoutEngine.CellsPerLane * AutoGroupRules.MaxRows;

    public const int CurrentSchemaVersion = 6;
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public long Generation { get; init; }
    public required int Columns { get; init; }
    public required int Rows { get; init; }
    public required IReadOnlyList<WallLane> Lanes { get; init; }
    public IReadOnlyList<WallMember> InactiveMembers { get; init; } = [];
    public bool RecycleBinEnabled { get; init; } = true;
    public WallSettings Settings { get; init; } = new();

    /// <summary>Releases retained members before a document becomes session or ordinary UI state.</summary>
    public WallDocument ActiveView() => InactiveMembers.Count == 0 ? this : this with { InactiveMembers = [] };

    /// <summary>All formally owned members, including retained unpinned content.</summary>
    public IEnumerable<WallMember> EnumerateAllMembers() =>
        Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members).Concat(InactiveMembers);

    internal IEnumerable<WallMember> EnumerateOwnedMembers() =>
        EnumerateAllMembers().Concat(RecentSeeds.Select(seed => seed.Source));

    public static WallDocument Empty(int columns, int rows) => new()
    {
        Columns = columns,
        Rows = rows,
        Lanes = Enumerable.Range(0, columns).Select(_ => new WallLane { Groups = [] }).ToArray(),
    };
}

public sealed record WallLane
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }

    public required IReadOnlyList<StartGroup> Groups { get; init; }
    public string? ImportBatchId { get; init; }
}

public sealed record StartGroup
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }

    public required string Id { get; init; }
    public string? Title { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public StartGroupKind Kind { get; init; }
    [JsonIgnore]
    public bool IsRecentlyUsed => Kind == StartGroupKind.RecentlyUsed;
    [JsonIgnore]
    public bool IsSystemAutomatic => Kind is StartGroupKind.RecentlyUsed or StartGroupKind.RecentlyAdded;
    [JsonIgnore]
    public bool IsAutomatic => Kind is StartGroupKind.RecentlyUsed or StartGroupKind.RecentlyAdded or StartGroupKind.Folder;
    [JsonIgnore]
    public int AutomaticRows => Kind switch
    {
        StartGroupKind.RecentlyUsed => AutoGroupRules.RowsForMedium(
            AutoGroupRules.Rows(DisplayRows, AutoGroupRules.DefaultRecentlyUsedRows),
            AutoGroupRules.MediumCount(MediumCount)),
        StartGroupKind.RecentlyAdded => AutoGroupRules.Rows(DisplayRows, AutoGroupRules.DefaultRecentlyAddedRows),
        StartGroupKind.Folder => AutoGroupRules.Rows(DisplayRows, AutoGroupRules.DefaultFolderRows),
        _ => 0,
    };
    [JsonIgnore]
    public int AutomaticRetentionDays => Kind == StartGroupKind.RecentlyAdded
        ? AutoGroupRules.Days(RetentionDays)
        : 0;
    [JsonIgnore]
    public int AutomaticMediumCount => Kind == StartGroupKind.RecentlyUsed
        ? AutoGroupRules.MediumCount(MediumCount, AutomaticRows)
        : 0;
    /// <summary>Optional display rows for an automatic group; null uses its default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DisplayRows { get; init; }
    /// <summary>Optional retention in days for the "recently added" group.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RetentionDays { get; init; }
    /// <summary>Optional medium-tile count for the "recently used" group.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MediumCount { get; init; }
    /// <summary>Binding and layout options for a Folder automatic group.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FolderGroupConfig? Folder { get; init; }
    public required IReadOnlyList<WallMember> Members { get; init; }
    /// <summary>Retains the group footprint after locked moves, including an empty source group.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ReservedRows { get; init; }
    public ImportSourceMetadata? ImportSource { get; init; }
    public bool UserClaimed { get; init; }
}

public enum StartGroupKind { Standard, RecentlyUsed, RecentlyAdded, Folder }

public enum FolderGroupSortBy
{
    ModifiedTime = 0,
    Name = 1,
    Size = 2,
    FileType = 3,
}

public enum FolderGroupGrouping
{
    FileType = 0,
    ModifiedDate = 1,
    Extension = 2,
    FirstLetter = 3,
}

public sealed record FolderGroupConfig
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }

    public required string Path { get; init; }
    public FolderGroupSortBy SortBy { get; init; } = FolderGroupSortBy.ModifiedTime;
    public bool SortDescending { get; init; } = true;
    public bool GroupItems { get; init; }
    public FolderGroupGrouping GroupBy { get; init; } = FolderGroupGrouping.FileType;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GroupDescending { get; init; }
    public bool AutoRows { get; init; } = true;
    public bool ShowHidden { get; init; }
    public bool HideSubfolders { get; init; }
}

public enum AnchorCorner { BottomLeft, BottomRight, TopLeft, TopRight }
public enum WallLanguageMode
{
    System = 0, Chinese = 1, English = 2, TraditionalChinese = 3,
    Japanese = 4, Korean = 5, German = 6, French = 7, Spanish = 8,
    PortugueseBrazilian = 9, Russian = 10, Polish = 11, Italian = 12, Turkish = 13,
    Vietnamese = 14, Indonesian = 15, Thai = 16, Malay = 17, Filipino = 18
}
public enum WallVisualStyle { Win10 = 0, Win11 = 1 }
public enum WallThemeMode { System = 0, Light = 1, Dark = 2 }
public enum WallBackgroundMode { Acrylic = 0, Mica = 1, Custom = 2, SolidColor = 3 }

public sealed record WallSettings
{
    public const string DefaultSolidBackgroundColor = "#84C1BB";

    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }

    public AnchorCorner AnchorCorner { get; init; } = AnchorCorner.BottomLeft;
    public bool FullScreen { get; init; }
    public bool ExpandColumns { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LayoutLocked { get; init; }
    public bool MenuStart { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RecentlyAddedGroupInitialized { get; init; }
    public int? WindowedColumns { get; init; }
    public int? WindowedRows { get; init; }
    /// <summary>Visible window client width, including the fixed sidebar and optional menu.</summary>
    public double? WindowedViewportWidthDip { get; init; }
    /// <summary>Last successfully committed manual window width; automatic sizing does not update it.</summary>
    public double? ManualWindowedViewportWidthDip { get; init; }
    public WallVisualStyle VisualStyle { get; init; } = WallVisualStyle.Win10;
    public WallThemeMode ThemeMode { get; init; } = WallThemeMode.Dark;
    public WallBackgroundMode BackgroundMode { get; init; } = WallBackgroundMode.Acrylic;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BackgroundColor { get; init; }
    public int BackgroundTransparency { get; init; } = 5;
    public string? BackgroundImagePath { get; init; }
    public ManagedMediaReference? BackgroundMedia { get; init; }
    public bool AlwaysOnTop { get; init; } = true;
    public bool StayVisibleOnFocusLoss { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MultiDisplaySummon { get; init; }
    public bool ShowGrid { get; init; }
    public bool ShowUnavailableControls { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WallContextMenuActions HiddenWallMenuActions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WallContextMenuActions HiddenMemberMenuActions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WallContextMenuActions HiddenGroupMenuActions { get; init; }
    public TileSizePreset DefaultTileSize { get; init; } = TileSizePreset.Medium;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public MemberBackgroundMode DefaultTileBackground { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultTileBackgroundColor { get; init; }
    public int DefaultIconFitPercent { get; init; } = 100;
    public WallLanguageMode LanguageMode { get; init; } = WallLanguageMode.System;
    public string? HotKey { get; init; } = "Win+Oem3";
    public string SecondaryHotKey { get; init; } = "Win+Ctrl+Oem3";
    public bool ReplaceStartMenu { get; init; }
    public bool RedirectTaskbarStartButton { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InterceptSystemStartMenu { get; init; }
    public bool ActivateTaskbar { get; init; } = true;
    public bool RunAtLogin { get; init; }
    public bool AutoCheckForUpdates { get; init; } = true;
    public bool LiveTilesEnabled { get; init; } = true;
    public bool SystemNotificationsEnabled { get; init; }
    public bool ShowNotificationBadges { get; init; } = true;
    public bool ShowNotificationSummaries { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SystemNotificationPromptDismissed { get; init; }
    /// <summary>Retired dev-only key retained as read-only compatibility so existing dev settings load cleanly.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LiveTileToastFallbackEnabled { get; init; }

    internal WallSettings NormalizeStartInputPreferences(bool preferSystemStartMenu = false)
    {
        if (!InterceptSystemStartMenu || (!ReplaceStartMenu && !RedirectTaskbarStartButton)) return this;

        return preferSystemStartMenu
            ? this with { ReplaceStartMenu = false, RedirectTaskbarStartButton = false }
            : this with { InterceptSystemStartMenu = false };
    }
}

public enum ManagedEntryKind { Lnk, Url }
public sealed record ManagedEntryReference(string ObjectId, string RelativePath, ManagedEntryKind Kind)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
    public bool Equals(ManagedEntryReference? other) => other is not null && ObjectId == other.ObjectId && RelativePath == other.RelativePath && Kind == other.Kind;
    public override int GetHashCode() => HashCode.Combine(ObjectId, RelativePath, Kind);
}

/// <summary>An immutable original whose SHA-256 is also its asset directory identity.</summary>
public sealed record ManagedMediaReference(string Sha256, string Extension, long Length)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
    public bool Equals(ManagedMediaReference? other) => other is not null && Sha256 == other.Sha256 && Extension == other.Extension && Length == other.Length;
    public override int GetHashCode() => HashCode.Combine(Sha256, Extension, Length);
}

/// <summary>A native resolution of one confirmed automatic icon image.</summary>
public sealed record AutomaticIconFrame(ManagedMediaReference Media, int Width, int Height)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
}

/// <summary>The confirmed image and all its resolutions; only logical tile resizing selects another frame.</summary>
public sealed record AutomaticIconSeries(string Identity, IReadOnlyList<AutomaticIconFrame> Frames,
    int SelectedFrame, int Columns, int Rows)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AutomaticIconFrame>? LightFrames { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LightSelectedFrame { get; init; }
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
}

/// <summary>Content-addressed, immutable application-owned gallery. Its path is derived by storage.</summary>
public sealed record ManagedGalleryReference(string ContentId, string ManifestSha256)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
    public bool Equals(ManagedGalleryReference? other) => other is not null && ContentId == other.ContentId && ManifestSha256 == other.ManifestSha256;
    public override int GetHashCode() => HashCode.Combine(ContentId, ManifestSha256);
}

public sealed record MemberVisual
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }

    public MemberTitleMode TitleMode { get; init; } = MemberTitleMode.Automatic;
    public string? Title { get; init; }
    public bool ShowTitle { get; init; } = true;
    public MemberBackgroundMode BackgroundMode { get; init; } = MemberBackgroundMode.Default;
    public int BackgroundTransparency { get; init; } = 50;
    public string? BackgroundColor { get; init; }
}

public enum MemberTitleMode { Automatic, Manual }
public enum MemberBackgroundMode { Default, Color, Blur, None }
public enum MemberImageSourceKind { Automatic, Single, Folder, None }
public enum MemberResourceOrigin { Local, Package }
public enum ImageRotationInterval { Seconds5 = 5, Seconds15 = 15, Seconds30 = 30, Minute1 = 60,
    Minute5 = 300, Minute15 = 900, Minute30 = 1800 }

/// <summary>How a tile's appearance responds to external states (theme, system state, etc.).</summary>
public enum ResponsiveAppearanceMode
{
    Auto = 0,
    None = 1,
    LightAndDark = 2,
}

/// <summary>Preferred source when resolving an automatic tile icon.</summary>
public enum IconSourcePreference
{
    Auto = 0,
    None = 1,
    Shortcut = 2,
    Package = 3,
    Executable = 4,
    Shell = 5,
    Bundled = 6,
}

/// <summary>Well-known appearance variant state keys.</summary>
public static class AppearanceVariantKeys
{
    public const string Light = "light";
}

/// <summary>Per-state appearance override within the same shared background/foreground mode.</summary>
public sealed record AppearanceVariant
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BackgroundColor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ManagedMediaReference? Media { get; init; }

    [JsonIgnore]
    public bool IsEmpty => string.IsNullOrWhiteSpace(BackgroundColor) && string.IsNullOrWhiteSpace(Path) && Media is null;
}

/// <summary>One source and display policy for a complete tile or puzzle canvas.</summary>
public sealed record MemberImageSource
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }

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
    public IReadOnlyDictionary<string, AppearanceVariant>? AppearanceVariants { get; init; }
    // Legacy V1.74-early read-only compatibility fields (normalized into ResponsiveMode / AppearanceVariants on load, never written).
    [JsonInclude]
    [JsonPropertyName("lightPath")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? LegacyLightPath { get; init; }
    [JsonInclude]
    [JsonPropertyName("lightMedia")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal ManagedMediaReference? LegacyLightMedia { get; init; }
    [JsonInclude]
    [JsonPropertyName("responsiveAppearance")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal bool? LegacyResponsiveAppearance { get; init; }
    public ManagedGalleryReference? ManagedGallery { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomaticIconSeries? IconSeries { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FollowedIconSource? FollowedIcon { get; init; }

    [JsonIgnore]
    public bool IsResponsiveEnabled => ResponsiveMode != ResponsiveAppearanceMode.None;

    public AppearanceVariant? GetVariant(string key) =>
        AppearanceVariants is not null && AppearanceVariants.TryGetValue(key, out var variant) ? variant : null;

    public MemberImageSource WithVariant(string key, AppearanceVariant? variant)
    {
        var map = AppearanceVariants is null
            ? new Dictionary<string, AppearanceVariant>(StringComparer.Ordinal)
            : new Dictionary<string, AppearanceVariant>(AppearanceVariants, StringComparer.Ordinal);
        if (variant is null || variant.IsEmpty)
            map.Remove(key);
        else
            map[key] = variant;
        return this with { AppearanceVariants = map.Count == 0 ? null : map };
    }

    public IEnumerable<ManagedMediaReference> VariantMedia() =>
        AppearanceVariants?.Values.Select(variant => variant?.Media).OfType<ManagedMediaReference>() ?? [];

    public bool Equals(MemberImageSource? other)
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
               LegacyLightPath == other.LegacyLightPath &&
               Equals(LegacyLightMedia, other.LegacyLightMedia) &&
               LegacyResponsiveAppearance == other.LegacyResponsiveAppearance &&
               Equals(ManagedGallery, other.ManagedGallery) &&
               Equals(IconSeries, other.IconSeries) &&
               Equals(FollowedIcon, other.FollowedIcon) &&
               ReferenceEquals(ExtensionData, other.ExtensionData);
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
        hash.Add(ManagedGallery);
        hash.Add(IconSeries);
        hash.Add(FollowedIcon);
        return hash.ToHashCode();
    }

    internal static bool VariantsEqual(
        IReadOnlyDictionary<string, AppearanceVariant>? left,
        IReadOnlyDictionary<string, AppearanceVariant>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || left.Count == 0) return right is null || right.Count == 0;
        if (right is null || left.Count != right.Count) return false;
        foreach (var (key, value) in left)
            if (!right.TryGetValue(key, out var other) || !Equals(value, other)) return false;
        return true;
    }
}

/// <summary>Queue position is persisted only when the asynchronously prepared image is adopted.</summary>
public sealed record ImageCarouselState
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }

    public string? CurrentImageId { get; init; }
    public DateTimeOffset? LastSwitchUtc { get; init; }
    public IReadOnlyList<string> CandidateIds { get; init; } = [];
    public IReadOnlyList<string> Queue { get; init; } = [];
    public int NextIndex { get; init; }
    public long Round { get; init; }
}

public enum ImportSourceKind { StartMenu }
public sealed record ImportSourceMetadata
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }

    public ImportSourceKind Kind { get; init; } = ImportSourceKind.StartMenu;
    public required string BatchId { get; init; }
    public required string GroupBucketKey { get; init; }
    public required string OriginGroupId { get; init; }
    // Group metadata spans both roots. Member metadata identifies the exact original source.
    public string? SourceRoot { get; init; }
    public string? RelativePath { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind")]
[JsonDerivedType(typeof(TileMember), "tile")]
[JsonDerivedType(typeof(PuzzleMember), "puzzle")]
[JsonDerivedType(typeof(ClockMember), "clock")]
[JsonDerivedType(typeof(SearchMember), "search")]
[JsonDerivedType(typeof(CalendarMember), "calendar")]
[JsonDerivedType(typeof(WeatherMember), "weather")]
public abstract record WallMember
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }

    public required string Id { get; init; }
    public required GridRect LocalBounds { get; init; }
    public MemberVisual Visual { get; init; } = new();
    public ManagedEntryReference? Entry { get; init; }
    public string? TargetInput { get; init; }
    public string? SourceShortcutPath { get; init; }
    public string? TargetDisplayName { get; init; }
    public MemberResourceOrigin ResourceOrigin { get; init; } = MemberResourceOrigin.Local;
    public MemberImageSource Images { get; init; } = new();
    public MemberImageDisplay ImageDisplay { get; init; } = new();
    public ImageRotationInterval RotationInterval { get; init; } = ImageRotationInterval.Minute1;
    public ImageCarouselState? Carousel { get; init; }
    public ImportSourceMetadata? ImportSource { get; init; }
    public bool UserClaimed { get; init; }
}

public sealed record TileMember : WallMember
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NotificationsMuted { get; init; }
}

public sealed record PuzzleMember : WallMember
{
    public required IReadOnlyList<GridRect> Partitions { get; init; }
}

public sealed record ClockMember : WallMember
{
    public string TimeFormat { get; init; } = ClockFormatOptions.DefaultTimeFormat;
    public string DateFormat { get; init; } = ClockFormatOptions.DefaultDateFormat;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClockDisplayParts? DisplayParts { get; init; }
}

public sealed record SearchMember : WallMember
{
    public SearchMember() => Images = new() { Kind = MemberImageSourceKind.None };
}

public sealed record CalendarMember : WallMember
{
    public CalendarMember() => Images = new() { Kind = MemberImageSourceKind.None };

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecondaryCalendar { get; init; }
}

public enum WeatherProvider { VisualCrossing = 0, UApiPro = 1, Dwd = 2 }
public enum WeatherTemperatureUnit { Celsius = 0, Fahrenheit = 1 }

public sealed record WeatherMember : WallMember
{
    public WeatherMember() => Images = new() { Kind = MemberImageSourceKind.None };

    public required WeatherProvider Provider { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LocationKey { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LocationLabel { get; init; }
    public WeatherTemperatureUnit TemperatureUnit { get; init; } = WeatherTemperatureUnit.Celsius;
}
