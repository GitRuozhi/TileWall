using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TileWall.Core.Wall;

namespace TileWall.Core.Storage;

/// <summary>Current-format document serialization and immutable storage boundary.</summary>
public static class WallJson
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(typeInfo =>
        {
            if (typeInfo.Type != typeof(MemberImageSource)) return;
            foreach (var property in typeInfo.Properties)
            {
                if (property.Name is "lightPath" or "lightMedia" or "responsiveAppearance")
                    property.ShouldSerialize = (_, _) => false;
            }
        });
        return new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            TypeInfoResolver = resolver,
        };
    }

    public static byte[] Serialize(WallDocument document) => JsonSerializer.SerializeToUtf8Bytes(document, Options);

    public static WallDocument Deserialize(byte[] bytes)
    {
        var document = JsonSerializer.Deserialize<WallDocument>(bytes, Options)
            ?? throw new JsonException("Empty wall document.");
        using var json = JsonDocument.Parse(bytes);
        var settingsJson = json.RootElement.EnumerateObject().LastOrDefault(property =>
            property.Name.Equals("settings", StringComparison.OrdinalIgnoreCase)).Value;
        if (document.Settings is not null && settingsJson.ValueKind == JsonValueKind.Object)
        {
            if (document.SchemaVersion < WallDocument.CurrentSchemaVersion && settingsJson.EnumerateObject().Any(property =>
                property.Name.Equals("activateTaskbar", StringComparison.OrdinalIgnoreCase)))
                throw new JsonException("Taskbar activation requires the current wall schema.");
            if (document.SchemaVersion < WallDocument.CurrentSchemaVersion && settingsJson.EnumerateObject().Any(property =>
                property.Name.Equals("interceptSystemStartMenu", StringComparison.OrdinalIgnoreCase)))
                throw new JsonException("System Start menu interception requires wall schema 6.");
            if (document.SchemaVersion < WallDocument.CurrentSchemaVersion && settingsJson.EnumerateObject().Any(property =>
                property.Name.Equals("defaultTileBackground", StringComparison.OrdinalIgnoreCase) ||
                property.Name.Equals("defaultTileBackgroundColor", StringComparison.OrdinalIgnoreCase)))
                throw new JsonException("Initial tile background requires the current wall schema.");
            if (document.SchemaVersion < WallDocument.CurrentSchemaVersion &&
                (document.Settings.BackgroundMode == WallBackgroundMode.SolidColor || settingsJson.EnumerateObject().Any(property =>
                    property.Name.Equals("backgroundColor", StringComparison.OrdinalIgnoreCase))))
                throw new JsonException("Solid wall background requires wall schema 6.");
            document = document with { Settings = ReadStartInputPreferences(document.Settings, settingsJson, caseInsensitive: true) };
        }
        return ValidateAndFreeze(document);
    }

    internal static WallSettings ReadStartInputPreferences(WallSettings settings, JsonElement json, bool caseInsensitive = false)
    {
        var comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!json.EnumerateObject().Any(property => property.Name.Equals("redirectTaskbarStartButton", comparison)))
            settings = settings with { RedirectTaskbarStartButton = settings.ReplaceStartMenu };

        return settings.NormalizeStartInputPreferences();
    }

    internal static WallDocument ValidateAndFreeze(WallDocument document)
    {
        if (document.SchemaVersion is not (4 or 5 or WallDocument.CurrentSchemaVersion))
            throw new JsonException("Unsupported wall document schema.");
        if (document.Settings is null || document.Lanes is null || document.InactiveMembers is null || document.Lanes.Any(l => l?.Groups is null ||
            l.Groups.Any(g => g?.Members is null || g.Members.Any(m => m is null ||
                m.Images is null || m.Images.IconSeries is { Frames: null } || m.ImageDisplay is null || m.Visual is null ||
                m.Carousel is { } carousel && (carousel.CandidateIds is null || carousel.Queue is null) ||
                m is PuzzleMember p && p.Partitions is null))) ||
            document.InactiveMembers.Any(m => m is null || m.Images is null || m.Images.IconSeries is { Frames: null } || m.ImageDisplay is null ||
                m.Visual is null || m.Carousel is { } carousel && (carousel.CandidateIds is null || carousel.Queue is null) ||
                m is PuzzleMember p && p.Partitions is null))
            throw new JsonException("Malformed wall document collection.");
        if (document.RecentSeeds is null || document.RecentSeeds.Any(seed => seed is not { Source: { Images: not null,
                Visual: not null, ImageDisplay: not null, Carousel: null } } ||
            seed.Source.Images.IconSeries is { Frames: null }))
            throw new JsonException("Malformed recently added sources.");
        if (document.SchemaVersion == 4 && document.EnumerateOwnedMembers().Any(member => member.Images.IconSeries is not null))
            throw new JsonException("Automatic icon series require the current wall schema.");
        if (document.SchemaVersion < 6 && (!document.Settings.ActivateTaskbar || document.Settings.LayoutLocked ||
            document.Settings.RecentlyAddedGroupInitialized ||
            document.Lanes.SelectMany(lane => lane.Groups).Any(group => group.ReservedRows is not null)))
            throw new JsonException("Taskbar activation and reserved layout geometry require the current wall schema.");
        if (document.SchemaVersion < 6 && document.EnumerateOwnedMembers().Any(member => member is CalendarMember))
            throw new JsonException("Calendar components require wall schema 6.");
        if (document.SchemaVersion < 6 && document.EnumerateOwnedMembers().Any(member => member is WeatherMember))
            throw new JsonException("Weather components require wall schema 6.");
        document = document with { SchemaVersion = WallDocument.CurrentSchemaVersion };
        return Freeze(document);
    }

    public static WallDocument Freeze(WallDocument document) => document with
    {
        ExtensionData = ForwardDataCompatibility.FreezeFields(document.ExtensionData),
        StorageMetadata = ForwardDataCompatibility.FreezeMetadata(document.StorageMetadata),
        RecentUsage = ReadOnly(document.RecentUsage.Select(entry => entry with { Records = ReadOnly(entry.Records) })),
        RecentSeeds = ReadOnly(document.RecentSeeds.Select(seed => seed with { Source = (TileMember)FreezeMember(seed.Source) })),
        Settings = document.Settings with
        {
            ExtensionData = ForwardDataCompatibility.FreezeFields(document.Settings.ExtensionData),
            BackgroundMedia = FreezeMedia(document.Settings.BackgroundMedia),
        },
        Lanes = ReadOnly(document.Lanes.Select(lane => lane with
        {
            ExtensionData = ForwardDataCompatibility.FreezeFields(lane.ExtensionData),
            Groups = ReadOnly(lane.Groups.Select(group => group with
            {
                ExtensionData = ForwardDataCompatibility.FreezeFields(group.ExtensionData),
                Folder = group.Folder is { } folder ? folder with
                    { ExtensionData = ForwardDataCompatibility.FreezeFields(folder.ExtensionData) } : null,
                ImportSource = FreezeSource(group.ImportSource),
                Members = ReadOnly(group.Members.Select(FreezeMember))
            }))
        })),
        InactiveMembers = ReadOnly(document.InactiveMembers.Select(FreezeMember))
    };

    private static ManagedMediaReference? FreezeMedia(ManagedMediaReference? media) => media is null ? null : media with
        { ExtensionData = ForwardDataCompatibility.FreezeFields(media.ExtensionData) };

    private static ImportSourceMetadata? FreezeSource(ImportSourceMetadata? source) => source is null ? null : source with
        { ExtensionData = ForwardDataCompatibility.FreezeFields(source.ExtensionData) };

    private static WallMember FreezeMember(WallMember member)
    {
        var source = NormalizeLegacyAppearance(member.Images);
        var frozenVariants = FreezeVariants(source.AppearanceVariants);
        var images = source with
        {
            ExtensionData = ForwardDataCompatibility.FreezeFields(source.ExtensionData),
            Media = FreezeMedia(source.Media),
            AppearanceVariants = frozenVariants,
            LegacyLightPath = null,
            LegacyLightMedia = null,
            LegacyResponsiveAppearance = null,
            ManagedGallery = source.ManagedGallery is { } gallery ? gallery with
                { ExtensionData = ForwardDataCompatibility.FreezeFields(gallery.ExtensionData) } : null,
        };
        if (images.IconSeries is { } series)
            images = images with { IconSeries = series with
            {
                ExtensionData = ForwardDataCompatibility.FreezeFields(series.ExtensionData),
                Frames = ReadOnly(series.Frames.Select(frame => frame is null ? frame! : frame with
                {
                    ExtensionData = ForwardDataCompatibility.FreezeFields(frame.ExtensionData),
                    Media = FreezeMedia(frame.Media)!,
                })),
                LightFrames = series.LightFrames is null ? null : ReadOnly(series.LightFrames.Select(frame => frame is null ? frame! : frame with
                {
                    ExtensionData = ForwardDataCompatibility.FreezeFields(frame.ExtensionData),
                    Media = FreezeMedia(frame.Media)!,
                })),
            } };
        var carousel = member.Carousel is { } state ? state with
        {
            ExtensionData = ForwardDataCompatibility.FreezeFields(state.ExtensionData),
            CandidateIds = ReadOnly(state.CandidateIds), Queue = ReadOnly(state.Queue)
        } : null;
        var frozen = member with
        {
            ExtensionData = ForwardDataCompatibility.FreezeFields(member.ExtensionData),
            Visual = member.Visual with { ExtensionData = ForwardDataCompatibility.FreezeFields(member.Visual.ExtensionData) },
            ImageDisplay = member.ImageDisplay with
                { ExtensionData = ForwardDataCompatibility.FreezeFields(member.ImageDisplay.ExtensionData) },
            Entry = member.Entry is { } entry ? entry with
                { ExtensionData = ForwardDataCompatibility.FreezeFields(entry.ExtensionData) } : null,
            ImportSource = FreezeSource(member.ImportSource),
            Carousel = carousel, Images = images,
        };
        return frozen switch
        {
            PuzzleMember puzzle => puzzle with { Partitions = ReadOnly(puzzle.Partitions) },
            TileMember or ClockMember or SearchMember or CalendarMember or WeatherMember => frozen,
            _ => throw new JsonException("Unknown member type.")
        };
    }

    private static MemberImageSource NormalizeLegacyAppearance(MemberImageSource images)
    {
        var responsiveMode = images.ResponsiveMode;
        if (responsiveMode == ResponsiveAppearanceMode.Auto && images.LegacyResponsiveAppearance == false)
            responsiveMode = ResponsiveAppearanceMode.None;
        var variants = images.AppearanceVariants;
        if (images.LegacyLightPath is not null || images.LegacyLightMedia is not null)
        {
            var map = variants is null
                ? new Dictionary<string, AppearanceVariant>(StringComparer.Ordinal)
                : new Dictionary<string, AppearanceVariant>(variants, StringComparer.Ordinal);
            if (!map.ContainsKey(AppearanceVariantKeys.Light))
            {
                map[AppearanceVariantKeys.Light] = new AppearanceVariant
                {
                    Path = images.LegacyLightPath,
                    Media = images.LegacyLightMedia,
                };
            }
            variants = map;
        }
        return images with
        {
            ResponsiveMode = responsiveMode,
            AppearanceVariants = variants,
            LegacyLightPath = null,
            LegacyLightMedia = null,
            LegacyResponsiveAppearance = null,
        };
    }

    private static IReadOnlyDictionary<string, AppearanceVariant>? FreezeVariants(
        IReadOnlyDictionary<string, AppearanceVariant>? variants)
    {
        if (variants is null || variants.Count == 0) return null;
        var frozen = new Dictionary<string, AppearanceVariant>(variants.Count, StringComparer.Ordinal);
        foreach (var (key, value) in variants)
        {
            if (value is null)
            {
                frozen[key] = value!;
                continue;
            }
            frozen[key] = value with
            {
                Media = FreezeMedia(value.Media),
                ExtensionData = ForwardDataCompatibility.FreezeFields(value.ExtensionData),
            };
        }
        return new ReadOnlyDictionary<string, AppearanceVariant>(frozen);
    }

    private static IReadOnlyList<T> ReadOnly<T>(IEnumerable<T> items) =>
        new ReadOnlyCollection<T>(items.ToArray());
}
