using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TileWall.Core.Settings;
using TileWall.Core.Wall;

namespace TileWall.Core.Storage;

/// <summary>The sole publication record. Its complete immutable file set has one generation.</summary>
public sealed record UserDataManifest(int SchemaVersion, long Generation, string SnapshotId,
    UserDataFileDigest Settings, UserDataFileDigest Wall, UserDataFileDigest RecycleBin)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
    public bool Equals(UserDataManifest? other) => other is not null && SchemaVersion == other.SchemaVersion &&
        Generation == other.Generation && SnapshotId == other.SnapshotId && Settings == other.Settings &&
        Wall == other.Wall && RecycleBin == other.RecycleBin &&
        ForwardDataCompatibility.FieldsEqual(ExtensionData, other.ExtensionData) &&
        ForwardDataCompatibility.FieldsEqual(Settings.ExtensionData, other.Settings.ExtensionData) &&
        ForwardDataCompatibility.FieldsEqual(Wall.ExtensionData, other.Wall.ExtensionData) &&
        ForwardDataCompatibility.FieldsEqual(RecycleBin.ExtensionData, other.RecycleBin.ExtensionData);
    public override int GetHashCode() => HashCode.Combine(SchemaVersion, Generation, SnapshotId, Settings, Wall, RecycleBin);
    public const int CurrentFormatVersion = 6;
    internal static bool IsSupportedFormatVersion(int? version) => version is >= 1 and <= CurrentFormatVersion;
}
public sealed record UserDataFileDigest(long Length, string Sha256)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
    public bool Equals(UserDataFileDigest? other) => other is not null && Length == other.Length && Sha256 == other.Sha256;
    public override int GetHashCode() => HashCode.Combine(Length, Sha256);
}
internal sealed record UserSettingsData(int SchemaVersion, WallSettings Value)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
}
internal sealed record UserWallData(int SchemaVersion, int Columns, int Rows, IReadOnlyList<WallLane> Lanes)
{
    public IReadOnlyList<RecentUsageEntry> RecentUsage { get; init; } = [];
    public IReadOnlyList<RecentSeed> RecentSeeds { get; init; } = [];
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
}
internal sealed record UserRecycleBinData(int SchemaVersion, bool Enabled, IReadOnlyList<WallMember> Members)
{
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
}
internal sealed record PreparedUserDataSnapshot(UserDataManifest Manifest, byte[] ManifestBytes,
    IReadOnlyDictionary<string, byte[]> Files)
{
    internal UserDataFormatMetadata? WrittenMetadata { get; init; }
}

/// <summary>Only storage DTOs cross the disk boundary; the runtime wall remains a joint view.</summary>
internal static class UserDataSnapshotJson
{
    internal const int DefaultWallEnvelopeVersion = 3;
    private const int WeatherWallEnvelopeVersion = 4;
    private const int V5WallEnvelopeVersion = 5;
    internal const int CurrentWallEnvelopeVersion = V5WallEnvelopeVersion;
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        TypeInfoResolver = CurrentResolver(),
    };

    private static DefaultJsonTypeInfoResolver CurrentResolver()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(typeInfo =>
        {
            if (typeInfo.Type == typeof(WallSettings))
            {
                foreach (var property in typeInfo.Properties)
                {
                    property.ShouldSerialize = property.Name switch
                    {
                        "showUnavailableControls" => (_, value) => value is true,
                        "defaultTileSize" => (_, value) => value is TileSizePreset preset && preset != TileSizePreset.Medium,
                        "defaultIconFitPercent" => (_, value) => value is int percent && percent != 100,
                        "autoCheckForUpdates" => (_, value) => value is false,
                        _ => property.ShouldSerialize,
                    };
                }
                return;
            }
            if (typeInfo.Type == typeof(MemberImageSource))
            {
                foreach (var property in typeInfo.Properties)
                {
                    if (property.Name is "lightPath" or "lightMedia" or "responsiveAppearance")
                        property.ShouldSerialize = (_, _) => false;
                }
            }
        });
        return resolver;
    }

    // Older schemas retain their original field contract, including their optional forward fields.
    private static readonly string[] Format6PreferenceNames = ["showUnavailableControls", "defaultTileSize", "defaultIconFitPercent",
        "hiddenWallMenuActions", "hiddenMemberMenuActions", "defaultTileBackground", "defaultTileBackgroundColor",
        "autoCheckForUpdates", "backgroundColor", "interceptSystemStartMenu", "recentlyAddedGroupInitialized"];
    private static readonly JsonSerializerOptions V1Options = CreateHistoricalOptions(1);
    private static readonly JsonSerializerOptions V2Options = CreateHistoricalOptions(2);
    private static readonly JsonSerializerOptions V3Options = CreateHistoricalOptions(3);
    private static readonly JsonSerializerOptions V4Options = CreateHistoricalOptions(4);
    private static readonly JsonSerializerOptions V5Options = CreateHistoricalOptions(5);

    private static JsonSerializerOptions CreateHistoricalOptions(int version)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(typeInfo =>
        {
            if (version < 4)
                foreach (var extension in typeInfo.Properties.Where(property => property.IsExtensionData).ToArray())
                    typeInfo.Properties.Remove(extension);
            if (typeInfo.Type == typeof(WallSettings))
            {
                foreach (var name in Format6PreferenceNames)
                    typeInfo.Properties.Remove(typeInfo.Properties.Single(property => property.Name == name));
                if (version < 5)
                {
                    typeInfo.Properties.Remove(typeInfo.Properties.Single(property => property.Name == "layoutLocked"));
                    typeInfo.Properties.Remove(typeInfo.Properties.Single(property => property.Name == "redirectTaskbarStartButton"));
                    typeInfo.Properties.Remove(typeInfo.Properties.Single(property => property.Name == "activateTaskbar"));
                }
            }
            if (version < 5 && typeInfo.Type == typeof(StartGroup))
                typeInfo.Properties.Remove(typeInfo.Properties.Single(property => property.Name == "reservedRows"));
            if (version < 6 && typeInfo.Type == typeof(StartGroup))
                typeInfo.Properties.Remove(typeInfo.Properties.Single(property => property.Name == "folder"));
            if (version < 4 && typeInfo.Type == typeof(MemberImageSource))
                typeInfo.Properties.Remove(typeInfo.Properties.Single(property => property.Name == "iconSeries"));
            if (version < 6 && typeInfo.Type == typeof(MemberImageSource))
            {
                foreach (var name in new[] { "autoAppearance", "responsiveMode", "iconSource", "appearanceVariants",
                    "lightPath", "lightMedia", "responsiveAppearance" })
                {
                    var prop = typeInfo.Properties.SingleOrDefault(property => property.Name == name);
                    if (prop is not null) typeInfo.Properties.Remove(prop);
                }
            }
            if (version < 6 && typeInfo.Type == typeof(AutomaticIconSeries))
            {
                typeInfo.Properties.Remove(typeInfo.Properties.Single(property => property.Name == "lightFrames"));
                typeInfo.Properties.Remove(typeInfo.Properties.Single(property => property.Name == "lightSelectedFrame"));
            }
            if (version == 1 && typeInfo.Type == typeof(WallSettings))
                typeInfo.Properties.Remove(typeInfo.Properties.Single(property => property.Name == "secondaryHotKey"));
            if (version >= 3 || !typeof(WallMember).IsAssignableFrom(typeInfo.Type)) return;
            foreach (var name in new[] { "resourceOrigin", "sourceShortcutPath", "targetDisplayName" })
            {
                var property = typeInfo.Properties.SingleOrDefault(property => property.Name == name);
                if (property is not null) typeInfo.Properties.Remove(property);
            }
        });
        return new(Options) { TypeInfoResolver = resolver };
    }
    private static JsonSerializerOptions OptionsFor(int version) => version switch
        { 1 => V1Options, 2 => V2Options, 3 => V3Options, 4 => V4Options, 5 => V5Options, _ => Options };

    internal static bool RequiresUpgrade(WallDocument document) => document.StorageMetadata is { } metadata &&
        (metadata.ManifestVersion < UserDataManifest.CurrentFormatVersion ||
         metadata.SettingsVersion < UserDataManifest.CurrentFormatVersion);

    internal static int WallEnvelopeVersionForWrite(WallDocument document)
    {
        if (document.Lanes.SelectMany(lane => lane.Groups).Any(group => group.Kind == StartGroupKind.Folder) ||
            document.EnumerateOwnedMembers().Any(member =>
                member.Images.IconSeries?.LightFrames is { Count: > 0 } ||
                member.Images.AppearanceVariants is { Count: > 0 } ||
                member.Images.ResponsiveMode != ResponsiveAppearanceMode.Auto ||
                member.Images.IconSource != IconSourcePreference.Auto ||
                member.Images.AutoAppearance is not null))
            return V5WallEnvelopeVersion;
        return document.EnumerateAllMembers().Any(member => member is WeatherMember)
            ? WeatherWallEnvelopeVersion : DefaultWallEnvelopeVersion;
    }

    internal static void CheckSupportedEnvelopeVersion(byte[] bytes, int maximumVersion)
    {
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.ValueKind == JsonValueKind.Object &&
            json.RootElement.TryGetProperty("schemaVersion", out var schema) && schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out var version) &&
            version > maximumVersion)
            throw new UnsupportedSnapshotStructureException("The snapshot format requires a newer TileWall; its data remains untouched.");
    }

    public static PreparedUserDataSnapshot Prepare(WallDocument document)
    {
        if (document.InactiveMembers.Count > 200 || !document.RecycleBinEnabled && document.InactiveMembers.Count != 0)
            throw new InvalidDataException("Invalid recycle-bin retention policy.");
        var clean = MapGalleryPaths(document, _ => null);
        if (!HotKeyGesture.TryParse(clean.Settings.SecondaryHotKey, out _))
            throw new InvalidDataException("Invalid secondary hotkey.");
        var metadata = clean.StorageMetadata;
        var version = Math.Max(UserDataManifest.CurrentFormatVersion, metadata?.ManifestVersion ?? 0);
        var settingsVersion = Math.Max(UserDataManifest.CurrentFormatVersion, metadata?.SettingsVersion ?? 0);
        var wallVersion = WallEnvelopeVersionForWrite(clean);
        var recycleVersion = Math.Max(1, metadata?.RecycleBinVersion ?? 0);
        var settingsOptions = OptionsFor(version);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["settings.json"] = JsonSerializer.SerializeToUtf8Bytes(new UserSettingsData(settingsVersion, clean.Settings) { ExtensionData = metadata?.SettingsFields }, settingsOptions),
            ["wall.json"] = JsonSerializer.SerializeToUtf8Bytes(new UserWallData(wallVersion, clean.Columns, clean.Rows, clean.Lanes)
                { RecentUsage = clean.RecentUsage, RecentSeeds = clean.RecentSeeds, ExtensionData = metadata?.WallFields }, settingsOptions),
            ["recycle-bin.json"] = JsonSerializer.SerializeToUtf8Bytes(new UserRecycleBinData(recycleVersion, clean.RecycleBinEnabled, clean.InactiveMembers) { ExtensionData = metadata?.RecycleBinFields }, settingsOptions),
        };
        UserDataFileDigest Digest(string name) => new(files[name].LongLength, Hash(files[name]));
        var settings = Digest("settings.json"); var wall = Digest("wall.json"); var recycle = Digest("recycle-bin.json");
        if (!ValidDigest(settings) || !ValidDigest(wall) || !ValidDigest(recycle))
            throw new InvalidDataException("A snapshot file exceeds the storage format limit.");
        settings = settings with { ExtensionData = metadata?.SettingsDigestFields };
        wall = wall with { ExtensionData = metadata?.WallDigestFields };
        recycle = recycle with { ExtensionData = metadata?.RecycleBinDigestFields };
        var manifest = new UserDataManifest(version, document.Generation,
            SnapshotIdentity(document.Generation, settings, wall, recycle), settings, wall, recycle)
            { ExtensionData = metadata?.ManifestFields };
        return new(manifest, JsonSerializer.SerializeToUtf8Bytes(manifest, Options), files)
        {
            WrittenMetadata = new(version, settingsVersion, wallVersion, recycleVersion,
                metadata?.ManifestFields, metadata?.SettingsDigestFields, metadata?.WallDigestFields,
                metadata?.RecycleBinDigestFields, metadata?.SettingsFields, metadata?.WallFields, metadata?.RecycleBinFields),
        };
    }
    public static UserDataManifest ReadManifest(byte[] bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        RejectDuplicateProperties(json.RootElement);
        var future = json.RootElement.ValueKind == JsonValueKind.Object &&
            json.RootElement.TryGetProperty("schemaVersion", out var schema) && schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out var version) &&
            version > UserDataManifest.CurrentFormatVersion;
        if (future)
            throw new UnsupportedSnapshotStructureException("The wall format requires a newer TileWall; its data remains untouched.");
        RequireReadableFields(bytes, ["schemaVersion", "generation", "snapshotId", "settings", "wall", "recycleBin"]);
        foreach (var name in new[] { "settings", "wall", "recycleBin" })
            RequireReadableFields(System.Text.Encoding.UTF8.GetBytes(json.RootElement.GetProperty(name).GetRawText()), ["length", "sha256"]);
        var manifest = JsonSerializer.Deserialize<UserDataManifest>(bytes, Options) ?? throw new InvalidDataException("Empty data manifest.");
        if (!UserDataManifest.IsSupportedFormatVersion(manifest.SchemaVersion) || manifest.Generation < 0 ||
            !ValidHash(manifest.SnapshotId) || !ValidDigest(manifest.Settings) || !ValidDigest(manifest.Wall) || !ValidDigest(manifest.RecycleBin))
            throw new InvalidDataException("Invalid or unsupported data manifest.");
        return manifest;
    }
    public static WallDocument Read(UserDataManifest manifest, Func<string, byte[]> read, Func<ManagedGalleryReference, string> galleryPath)
    {
        if (manifest.SchemaVersion > UserDataManifest.CurrentFormatVersion)
            throw new UnsupportedSnapshotStructureException("The wall format requires a newer TileWall; its data remains untouched.");
        if (!UserDataManifest.IsSupportedFormatVersion(manifest.SchemaVersion))
            throw new InvalidDataException("Unsupported data manifest.");
        byte[] File(string name, UserDataFileDigest expected)
        {
            var bytes = read(name);
            if (bytes.LongLength != expected.Length || Hash(bytes) != expected.Sha256)
                throw new InvalidDataException($"Snapshot file digest differs: {name}");
            return bytes;
        }
        var settingsBytes = File("settings.json", manifest.Settings);
        var wallBytes = File("wall.json", manifest.Wall);
        var recycleBytes = File("recycle-bin.json", manifest.RecycleBin);
        if (SnapshotIdentity(manifest.Generation, manifest.Settings, manifest.Wall, manifest.RecycleBin) != manifest.SnapshotId)
            throw new InvalidDataException("Snapshot identity does not cover its complete file set.");
        foreach (var (bytes, maximumVersion) in new[] { (settingsBytes, UserDataManifest.CurrentFormatVersion),
                     (wallBytes, CurrentWallEnvelopeVersion), (recycleBytes, 1) })
        {
            using var json = JsonDocument.Parse(bytes);
            RejectDuplicateProperties(json.RootElement);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("schemaVersion", out var schema) &&
                schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out var version))
                if (version > maximumVersion)
                    throw new UnsupportedSnapshotStructureException("The snapshot format requires a newer TileWall; its data remains untouched.");
        }
        try
        {
            RequireReadableFields(settingsBytes, ["schemaVersion", "value"]);
            RequireReadableFields(wallBytes, ["schemaVersion", "columns", "rows", "lanes"]);
            RequireReadableFields(recycleBytes, ["schemaVersion", "enabled", "members"]);
            using var settingsJson = JsonDocument.Parse(settingsBytes);
            var settingsValue = settingsJson.RootElement.GetProperty("value");
            if (manifest.SchemaVersion < 6 && settingsValue.ValueKind == JsonValueKind.Object &&
                (settingsValue.TryGetProperty("backgroundColor", out _) ||
                 settingsValue.TryGetProperty("backgroundMode", out var mode) && mode.ValueKind == JsonValueKind.Number &&
                 mode.TryGetInt32(out var modeValue) && modeValue == (int)WallBackgroundMode.SolidColor))
                throw new UnsupportedSnapshotStructureException("Solid wall background requires root format 6; data remains untouched.");
            var settingsOptions = OptionsFor(manifest.SchemaVersion);
            var settings = JsonSerializer.Deserialize<UserSettingsData>(settingsBytes, settingsOptions)!;
            var wall = JsonSerializer.Deserialize<UserWallData>(wallBytes, settingsOptions)!;
            var recycle = JsonSerializer.Deserialize<UserRecycleBinData>(recycleBytes, settingsOptions)!;
            if ((manifest.SchemaVersion < UserDataManifest.CurrentFormatVersion
                    ? settings.SchemaVersion != manifest.SchemaVersion : settings.SchemaVersion < UserDataManifest.CurrentFormatVersion) ||
                wall.SchemaVersion < 1 || recycle.SchemaVersion < 1 || settings.Value is null || wall.Lanes is null || recycle.Members is null)
                throw new InvalidDataException("Incomplete or unsupported snapshot set.");
            if (wall.SchemaVersion == 1)
            {
                using var json = JsonDocument.Parse(wallBytes);
                if (json.RootElement.TryGetProperty("recentUsage", out _) ||
                    wall.Lanes.Any(lane => lane?.Groups?.Any(group => group is { Kind: not StartGroupKind.Standard }) == true))
                    throw new UnsupportedSnapshotStructureException("Recently used content requires wall format 2; data remains untouched.");
            }
            else if (!RecentUsageRules.IsValid(wall.RecentUsage))
                throw new InvalidDataException("Invalid recently used activity.");
            if ((wall.SchemaVersion < 3 || manifest.SchemaVersion < 6) && wall.Lanes.Any(lane =>
                    lane?.Groups?.Any(group => group?.Members?.Any(member => member is CalendarMember) == true) == true) ||
                manifest.SchemaVersion < 6 && recycle.Members.Any(member => member is CalendarMember))
                throw new UnsupportedSnapshotStructureException("Calendar components require root format 6 and active-wall format 3; data remains untouched.");
            if ((wall.SchemaVersion < WeatherWallEnvelopeVersion || manifest.SchemaVersion < 6) &&
                (recycle.Members.Any(member => member is WeatherMember) || wall.Lanes.Any(lane =>
                    lane?.Groups?.Any(group => group?.Members?.Any(member => member is WeatherMember) == true) == true)))
                throw new UnsupportedSnapshotStructureException("Weather components require root format 6 and active-wall format 4; data remains untouched.");
            if (wall.SchemaVersion < 3)
            {
                using var json = JsonDocument.Parse(wallBytes);
                if (json.RootElement.TryGetProperty("recentSeeds", out _))
                    throw new UnsupportedSnapshotStructureException("Recently added sources require wall format 3; data remains untouched.");
            }
            if (wall.RecentSeeds is not { Count: <= WallDocument.RecentSeedLimit } ||
                wall.RecentSeeds.Any(seed => seed is not { Source.Entry: not null }))
                throw new InvalidDataException("Invalid recently added sources.");
            if ((wall.SchemaVersion < 3 || manifest.SchemaVersion < 6) && wall.Lanes.Any(lane =>
                lane?.Groups?.Any(group => group is { Kind: StartGroupKind.RecentlyAdded }) == true))
                throw new UnsupportedSnapshotStructureException("The recently added group requires root format 6 and active-wall format 3; data remains untouched.");
            if ((wall.SchemaVersion < V5WallEnvelopeVersion || manifest.SchemaVersion < 6) &&
                (wall.Lanes.Any(lane => lane?.Groups?.Any(group => group is { Kind: StartGroupKind.Folder } or { Folder: not null }) == true) ||
                 wall.Lanes.SelectMany(lane => lane?.Groups ?? []).SelectMany(group => group?.Members ?? [])
                     .Concat(recycle.Members).Concat(wall.RecentSeeds.Select(seed => seed.Source))
                     .Any(member => member?.Images?.IconSeries is { LightFrames: not null } or { LightSelectedFrame: not null })))
                throw new UnsupportedSnapshotStructureException("Folder groups and light-theme icon series require root format 6 and active-wall format 5; data remains untouched.");
            if (wall.Lanes.Any(lane => lane?.Groups?.Any(group => group is not null && !Enum.IsDefined(group.Kind)) == true))
                throw new UnsupportedSnapshotStructureException("The wall contains a newer group type; data remains untouched.");
            if (manifest.SchemaVersion < 6 && settings.Value.ExtensionData is { } extensions &&
                Format6PreferenceNames.Any(extensions.ContainsKey))
                throw new UnsupportedSnapshotStructureException("The snapshot contains preferences that require settings format 6; data remains untouched.");
            // Format 4 can retain unknown optional fields, but these names now carry
            // layout semantics. Do not silently reinterpret or emit duplicate fields
            // when upgrading an older envelope that used them as opaque metadata.
            if (manifest.SchemaVersion == 4 &&
                (settings.Value.ExtensionData?.ContainsKey("layoutLocked") == true ||
                 settings.Value.ExtensionData?.ContainsKey("redirectTaskbarStartButton") == true ||
                 settings.Value.ExtensionData?.ContainsKey("activateTaskbar") == true ||
                 wall.Lanes.Any(lane => lane?.Groups?.Any(group =>
                     group?.ExtensionData?.ContainsKey("reservedRows") == true) == true)))
                throw new UnsupportedSnapshotStructureException("The snapshot contains settings or layout fields outside their supported format; its data remains untouched.");
            if (manifest.SchemaVersion >= 2)
            {
                if (!settingsValue.TryGetProperty("secondaryHotKey", out _))
                    throw new InvalidDataException("Missing secondary hotkey.");
            }
            if (!HotKeyGesture.TryParse(settings.Value.SecondaryHotKey, out _))
                throw new InvalidDataException("Invalid secondary hotkey.");
            settings = settings with { Value = WallJson.ReadStartInputPreferences(settings.Value, settingsValue) };
            if (recycle.Members.Count > 200 || !recycle.Enabled && recycle.Members.Count != 0)
                throw new InvalidDataException("Invalid recycle-bin retention policy.");
            var document = new WallDocument
            {
                Generation = manifest.Generation, Settings = settings.Value, Columns = wall.Columns, Rows = wall.Rows,
                Lanes = wall.Lanes, InactiveMembers = recycle.Members, RecycleBinEnabled = recycle.Enabled, RecentUsage = wall.RecentUsage,
                RecentSeeds = wall.RecentSeeds,
                StorageMetadata = new(manifest.SchemaVersion, settings.SchemaVersion, wall.SchemaVersion, recycle.SchemaVersion,
                    manifest.ExtensionData, manifest.Settings.ExtensionData, manifest.Wall.ExtensionData, manifest.RecycleBin.ExtensionData,
                    settings.ExtensionData, wall.ExtensionData, recycle.ExtensionData),
            };
            return MapGalleryPaths(WallJson.ValidateAndFreeze(document), galleryPath);
        }
        catch (Exception ex) when (manifest.SchemaVersion >= 4 && ex is JsonException)
        {
            throw new UnsupportedSnapshotStructureException("The snapshot structure cannot be interpreted; its data remains untouched.", ex);
        }
    }
    public static WallDocument MapGalleryPaths(WallDocument document, Func<ManagedGalleryReference, string?> path)
    {
        WallMember Map(WallMember member) => member.Images.ManagedGallery is { } gallery
            ? member with { Images = member.Images with { Path = path(gallery) } } : member;
        return WallJson.Freeze(document with
        {
            Lanes = document.Lanes.Select(lane => lane with { Groups = lane.Groups.Select(group => group with
                { Members = group.Members.Select(Map).ToArray() }).ToArray() }).ToArray(),
            InactiveMembers = document.InactiveMembers.Select(Map).ToArray(),
        });
    }
    private static string SnapshotIdentity(long generation, UserDataFileDigest settings, UserDataFileDigest wall, UserDataFileDigest recycle) =>
        Hash(System.Text.Encoding.UTF8.GetBytes($"TileWall.Snapshot/1\n{generation}\n{settings.Sha256}\n{wall.Sha256}\n{recycle.Sha256}\n"));

    private static void RequireReadableFields(byte[] bytes, string[] required)
    {
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a storage object.");
        RejectDuplicateProperties(json.RootElement);
        foreach (var name in required)
            if (!json.RootElement.TryGetProperty(name, out _)) throw new InvalidDataException("Missing required storage field: " + name);
    }

    internal static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate JSON property: " + property.Name);
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RejectDuplicateProperties(item);
    }
    internal static void RequireFields(byte[] bytes, string[] expected)
    {
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a storage object.");
        var names = json.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Length != expected.Length || names.Distinct(StringComparer.Ordinal).Count() != expected.Length ||
            names.Except(expected, StringComparer.Ordinal).Any()) throw new InvalidDataException("Missing, duplicate or unknown storage fields.");
    }
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    internal static bool ValidHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit) && value == value.ToUpperInvariant();
    private static bool ValidDigest(UserDataFileDigest? value) => value is { Length: > 0 and <= 64 * 1024 * 1024 } && ValidHash(value.Sha256);
}
