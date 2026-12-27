using TileWall.Core.Imaging;

namespace TileWall.Core.Wall;

/// <summary>Model rules shared by persistence validation, editors and rendering.</summary>
public static class MemberPresentationRules
{
    public const ImageRotationInterval NewRotationInterval = ImageRotationInterval.Seconds5;

    /// <summary>Retain a view across placement, bookkeeping and equivalent frozen icon series.</summary>
    internal static bool CanReuseVisualScene(WallMember original, WallMember replacement,
        bool retainsPreparedAutomaticFrame = false)
    {
        if (ReferenceEquals(original, replacement)) return true;
        if (original.GetType() != replacement.GetType() || original.LocalBounds.Size != replacement.LocalBounds.Size)
            return false;
        // The caller must prove that the coordinator retained the exact displayed
        // frame while accepting its prepared series; model similarity alone is insufficient.
        if (!AutomaticIconSeriesRules.SameSeries(original.Images.IconSeries, replacement.Images.IconSeries) &&
            !(retainsPreparedAutomaticFrame && original.ResourceOrigin == MemberResourceOrigin.Local &&
              replacement.ResourceOrigin == MemberResourceOrigin.Local &&
              original.Images.Kind == MemberImageSourceKind.Automatic &&
              replacement.Images.Kind == MemberImageSourceKind.Automatic &&
              original.Images.IconSeries is null && replacement.Images.IconSeries is not null))
            return false;
        if (original is PuzzleMember a && replacement is PuzzleMember b)
        {
            if (!a.Partitions.SequenceEqual(b.Partitions)) return false;
            original = a with { Partitions = b.Partitions };
        }
        return (original with
        {
            LocalBounds = replacement.LocalBounds, UserClaimed = replacement.UserClaimed,
            ImportSource = replacement.ImportSource, Carousel = replacement.Carousel,
            // Unknown optional fields round-trip through storage but are not rendered.
            ExtensionData = replacement.ExtensionData,
            Visual = original.Visual with { ExtensionData = replacement.Visual.ExtensionData },
            ImageDisplay = original.ImageDisplay with { ExtensionData = replacement.ImageDisplay.ExtensionData },
            Images = original.Images with
            {
                IconSeries = replacement.Images.IconSeries,
                FollowedIcon = replacement.Images.FollowedIcon,
                ExtensionData = replacement.Images.ExtensionData,
            },
        }) == replacement;
    }

    /// <summary>Whether two members share the same inner view control topology and can update in place.</summary>
    internal static bool HasSameVisualStructure(WallMember original, WallMember replacement)
    {
        if (ReferenceEquals(original, replacement)) return true;
        if (original.GetType() != replacement.GetType() || original.LocalBounds.Size != replacement.LocalBounds.Size)
            return false;
        return (original, replacement) switch
        {
            (TileMember a, TileMember b) => a.Visual.ShowTitle == b.Visual.ShowTitle,
            (PuzzleMember a, PuzzleMember b) => a.Visual.ShowTitle == b.Visual.ShowTitle &&
                a.Partitions.SequenceEqual(b.Partitions),
            _ => CanReuseVisualScene(original, replacement),
        };
    }

    /// <summary>Apply a newly selected source; the caller decides whether its visual defaults still apply.</summary>
    public static WallMember ApplyImageSource(WallMember member, MemberImageSource source, bool applyDefaults = true)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(source);
        return member with
        {
            Images = source, Carousel = null,
            Visual = !applyDefaults ? member.Visual : member.Visual with
            {
                BackgroundMode = source.Kind == MemberImageSourceKind.Automatic ? MemberBackgroundMode.Default : MemberBackgroundMode.Blur,
                BackgroundTransparency = source.Kind == MemberImageSourceKind.Automatic ? 50 : member.Visual.BackgroundTransparency,
            },
        };
    }

    /// <summary>Automatic appearance owns new ordinary tiles; Settings no longer overrides initial background.</summary>
    internal static WallMember ApplyInitialTileBackground(WallMember member, WallSettings settings)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(settings);
        return member;
    }

    /// <summary>Whether an ordinary tile is currently managed by Automatic Appearance.</summary>
    public static bool IsAutoAppearance(WallMember member)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (member is not TileMember) return false;
        if (member.Images.AutoAppearance is { } explicitFlag) return explicitFlag;
        if (member.Visual.BackgroundTransparency != 50 ||
            member.Images.ResponsiveMode != ResponsiveAppearanceMode.Auto ||
            member.Images.AppearanceVariants is { Count: > 0 })
            return false;
        if (member.Images.Kind == MemberImageSourceKind.Automatic)
            return member.Visual.BackgroundMode == MemberBackgroundMode.Default &&
                   member.Images.IconSource == IconSourcePreference.Auto &&
                   member.Images.FollowedIcon?.Kind != FollowedIconKind.Executable;
        if (member.Images.Kind is MemberImageSourceKind.Single or MemberImageSourceKind.Folder)
            return member.Visual.BackgroundMode == MemberBackgroundMode.Blur &&
                   FollowsTargetPath(member);
        return false;
    }

    private static bool FollowsTargetPath(WallMember member)
    {
        if (member.ResourceOrigin != MemberResourceOrigin.Local ||
            string.IsNullOrWhiteSpace(member.Images.Path) ||
            string.IsNullOrWhiteSpace(member.TargetInput) ||
            !Path.IsPathFullyQualified(member.Images.Path) ||
            !Path.IsPathFullyQualified(member.TargetInput))
            return false;
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(member.TargetInput)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(member.Images.Path)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Bind a newly prepared icon; only an unmodified creation default may change its display policy.</summary>
    public static WallMember ApplyAutomaticImageDefaults(WallMember member, AutomaticIconSeries series,
        int physicalWidth, int physicalHeight, bool applyDefaults = true, int fitPercent = 100)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(series);
        if (member.Images.Kind != MemberImageSourceKind.Automatic)
            throw new ArgumentException("An automatic image source is required.", nameof(member));
        if (!applyDefaults) return member with { Images = member.Images with { IconSeries = series } };
        var defaults = AutomaticIconSeriesRules.NewImageDefaults(series, physicalWidth, physicalHeight, fitPercent);
        return member with
        {
            Images = member.Images with { IconSeries = defaults.Series },
            ImageDisplay = defaults.Display,
        };
    }

    public static string? Validate(WallMember member)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (member.Visual is not { } visual) return "VISUAL_NULL";
        if (!Enum.IsDefined(visual.TitleMode) || !Enum.IsDefined(visual.BackgroundMode)) return "VISUAL_ENUM";
        if (visual.BackgroundTransparency is < 0 or > 100) return "VISUAL_TRANSPARENCY";
        if (visual.BackgroundMode == MemberBackgroundMode.Color && !IsColor(visual.BackgroundColor))
            return "VISUAL_COLOR";
        if (member.Images is not { } images || !Enum.IsDefined(images.Kind)) return "IMAGE_SOURCE";
        if (!Enum.IsDefined(images.ResponsiveMode) || !Enum.IsDefined(images.IconSource)) return "IMAGE_SOURCE";
        // A shared managed album may be intentionally exported without any originals.
        var emptyPackageFolder = member.ResourceOrigin == MemberResourceOrigin.Package && images.Path is null;
        if ((images.Kind == MemberImageSourceKind.Folder && images.ManagedGallery is null && !emptyPackageFolder ||
            images.Kind == MemberImageSourceKind.Single && images.Media is null) && string.IsNullOrWhiteSpace(images.Path))
            return "IMAGE_SOURCE_PATH";
        if (images.Media is not null && images.Kind != MemberImageSourceKind.Single) return "IMAGE_SOURCE_MEDIA";
        if (images.AppearanceVariants is { } variants)
        {
            foreach (var (key, variant) in variants)
            {
                if (string.IsNullOrWhiteSpace(key) || variant is null) return "IMAGE_SOURCE";
                if (variant.BackgroundColor is not null && !IsColor(variant.BackgroundColor)) return "VISUAL_COLOR";
                if ((variant.Path is not null || variant.Media is not null) && images.Kind != MemberImageSourceKind.Single)
                    return "IMAGE_SOURCE_MEDIA";
            }
        }
        if (images.FollowedIcon is { } followed &&
            (images.Kind != MemberImageSourceKind.Automatic || member.ResourceOrigin != MemberResourceOrigin.Local ||
            images.IconSeries is null || !followed.IsValid())) return "FOLLOWED_ICON_SOURCE";
        if (!Enum.IsDefined(member.ResourceOrigin)) return "RESOURCE_ORIGIN";
        if (images.Kind == MemberImageSourceKind.None && (images.Path is not null || images.Media is not null ||
            images.ManagedGallery is not null || member.Carousel is not null))
            return "EMPTY_IMAGE_SOURCE";
        if (member.SourceShortcutPath is { Length: > 32768 } || member.TargetDisplayName is { Length: > 32768 }) return "ENTRY_PRESENTATION";
        if (member.ImageDisplay is not { } display || !Enum.IsDefined(display.Mode) ||
            !double.IsFinite(display.CustomScale) || display.CustomScale <= 0 ||
            display.Mode == ImageDisplayMode.Custom && (display.CustomScale < MemberImageGeometry.MinimumCustomScale || display.CustomScale > MemberImageGeometry.MaximumCustomScale)) return "IMAGE_DISPLAY";
        if (!Enum.IsDefined(member.RotationInterval)) return "IMAGE_ROTATION_INTERVAL";
        if (member.Carousel is { } state && (state.CandidateIds is null || state.Queue is null ||
            state.Round < 0 || state.Round == long.MaxValue || state.NextIndex < 0 || state.NextIndex > state.Queue.Count ||
            state.CandidateIds.Any(string.IsNullOrWhiteSpace) || state.Queue.Any(string.IsNullOrWhiteSpace) ||
            state.CandidateIds.Count != state.Queue.Count ||
            state.CandidateIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != state.CandidateIds.Count ||
            !state.CandidateIds.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(state.Queue) ||
            state.Queue.Distinct(StringComparer.OrdinalIgnoreCase).Count() != state.Queue.Count ||
            state.CurrentImageId is not null && !state.CandidateIds.Contains(state.CurrentImageId, StringComparer.OrdinalIgnoreCase)))
            return "IMAGE_CAROUSEL";
        return ValidateImportSource(member.ImportSource, memberSource: true);
    }

    public static string? ValidateImportSource(ImportSourceMetadata? source, bool memberSource = false)
    {
        if (source is null) return null;
        if (!Enum.IsDefined(source.Kind) || string.IsNullOrWhiteSpace(source.BatchId) ||
            string.IsNullOrWhiteSpace(source.GroupBucketKey) || string.IsNullOrWhiteSpace(source.OriginGroupId))
            return "IMPORT_SOURCE";
        if (memberSource && (string.IsNullOrWhiteSpace(source.SourceRoot) || string.IsNullOrWhiteSpace(source.RelativePath)))
            return "IMPORT_MEMBER_SOURCE";
        return null;
    }

    /// <summary>Automatic carousel progress and source bookkeeping never claim a user's content.</summary>
    public static bool HasUserPropertyChanges(WallMember original, WallMember replacement)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(replacement);
        if (original.GetType() != replacement.GetType() || original.LocalBounds != replacement.LocalBounds ||
            original.Visual != replacement.Visual || original.Entry != replacement.Entry ||
            original.TargetInput != replacement.TargetInput || original.SourceShortcutPath != replacement.SourceShortcutPath ||
            original.TargetDisplayName != replacement.TargetDisplayName || original.ResourceOrigin != replacement.ResourceOrigin || HasImageSourceChanges(original.Images, replacement.Images) ||
            original.ImageDisplay != replacement.ImageDisplay || original.RotationInterval != replacement.RotationInterval)
            return true;
        return (original, replacement) switch
        {
            (TileMember a, TileMember b) => a.NotificationsMuted != b.NotificationsMuted,
            (PuzzleMember a, PuzzleMember b) => !a.Partitions.SequenceEqual(b.Partitions),
            (ClockMember a, ClockMember b) => a.DisplayParts != b.DisplayParts ||
                a.TimeFormat != b.TimeFormat || a.DateFormat != b.DateFormat,
            (CalendarMember a, CalendarMember b) => a.SecondaryCalendar != b.SecondaryCalendar,
            (WeatherMember a, WeatherMember b) => a.Provider != b.Provider || a.LocationKey != b.LocationKey ||
                a.LocationLabel != b.LocationLabel || a.TemperatureUnit != b.TemperatureUnit,
            _ => false,
        };
    }

    private static bool HasImageSourceChanges(MemberImageSource? original, MemberImageSource? replacement)
    {
        if (original is null || replacement is null) return original != replacement;
        if ((original with { IconSeries = null }) != (replacement with { IconSeries = null })) return true;
        // Binding a legacy automatic source is acquisition bookkeeping. Once bound,
        // changing the confirmed image is a source edit; selecting its resolution is not.
        if (original.Kind != MemberImageSourceKind.Automatic || original.IconSeries is null) return false;
        return replacement.IconSeries is not { } next || original.IconSeries.Identity != next.Identity ||
            original.IconSeries.Frames is null || next.Frames is null ||
            !original.IconSeries.Frames.SequenceEqual(next.Frames);
    }

    public static string ResolveTitle(WallMember member, bool targetIsFolder = false) =>
        member.Visual.TitleMode == MemberTitleMode.Manual ? member.Visual.Title ?? string.Empty :
            member.TargetDisplayName ?? AutomaticTitle(member.SourceShortcutPath ?? member.TargetInput, targetIsFolder);

    /// <summary>Uses the selected shortcut's own name, never its resolved executable's name.</summary>
    public static string AutomaticTitle(string? targetInput, bool targetIsFolder = false)
    {
        if (string.IsNullOrWhiteSpace(targetInput)) return string.Empty;
        var input = targetInput.Trim();
        if (!LooksLikeWindowsDrivePath(input) && Uri.TryCreate(input, UriKind.Absolute, out var uri) &&
            !uri.Scheme.Equals(Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(uri.Host) ? uri.Scheme : uri.Host;
        }
        var leaf = input.Replace('\\', '/').TrimEnd('/').Split('/')[^1];
        if (targetIsFolder) return leaf;
        var dot = leaf.LastIndexOf('.');
        return dot > 0 ? leaf[..dot] : leaf;
    }

    internal static bool IsColor(string? value) => value is not null && value.Length is 7 or 9 &&
        value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    private static bool LooksLikeWindowsDrivePath(string value) =>
        value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && (value[2] is '\\' or '/');
}
