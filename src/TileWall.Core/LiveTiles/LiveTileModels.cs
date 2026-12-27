using TileWall.Core.Grid;

namespace TileWall.Core.LiveTiles;

public enum LiveTileSize
{
    Small = 0,
    Medium = 1,
    Wide = 2,
    Large = 3,
}

public enum LiveTileBranding
{
    Auto = 0,
    None = 1,
    Name = 2,
    Logo = 3,
    NameAndLogo = 4,
}

public enum LiveTileTextStyle
{
    Body = 0,
    Caption,
    CaptionSubtle,
    BodySubtle,
    Base,
    BaseSubtle,
    Subtitle,
    SubtitleSubtle,
    Title,
    TitleSubtle,
    TitleNumeral,
    Subheader,
    SubheaderSubtle,
    SubheaderNumeral,
    Header,
    HeaderSubtle,
    HeaderNumeral,
}

public enum LiveTileTextAlign
{
    Auto = 0,
    Left = 1,
    Center = 2,
    Right = 3,
}

public enum LiveTileStacking
{
    Top = 0,
    Center = 1,
    Bottom = 2,
}

public enum LiveTileImagePlacement
{
    Inline = 0,
    Background = 1,
    Peek = 2,
}

public enum LiveTileImageCrop
{
    Default = 0,
    Circle = 1,
}

public enum LiveTileBadgeGlyph
{
    None = 0,
    Activity,
    Alert,
    Alarm,
    Available,
    Away,
    Busy,
    NewMessage,
    Paused,
    Playing,
    Unavailable,
    Error,
    Attention,
}

public abstract record LiveTileNode;

public sealed record LiveTileTextNode(
    string Text,
    LiveTileTextStyle Style = LiveTileTextStyle.Body,
    bool Wrap = false,
    int? MaxLines = null,
    int? MinLines = null,
    LiveTileTextAlign Align = LiveTileTextAlign.Auto) : LiveTileNode;

public sealed record LiveTileImageNode(
    string Source,
    LiveTileImagePlacement Placement = LiveTileImagePlacement.Inline,
    LiveTileImageCrop Crop = LiveTileImageCrop.Default,
    bool RemoveMargin = false,
    int? Overlay = null,
    LiveTileTextAlign Align = LiveTileTextAlign.Auto,
    string? Alt = null) : LiveTileNode;

public sealed record LiveTileSubgroup(
    int? Weight,
    LiveTileStacking TextStacking,
    IReadOnlyList<LiveTileNode> Children);

public sealed record LiveTileGroupNode(
    IReadOnlyList<LiveTileSubgroup> Subgroups) : LiveTileNode;

public sealed record LiveTileBinding(
    LiveTileSize Size,
    string? DisplayName,
    LiveTileBranding Branding,
    LiveTileStacking TextStacking,
    int? Overlay,
    LiveTileImageNode? BackgroundImage,
    LiveTileImageNode? PeekImage,
    IReadOnlyList<LiveTileNode> Children,
    string? HintPresentation = null)
{
    public bool HasContent =>
        BackgroundImage is not null || PeekImage is not null || Children.Count > 0;
}

public sealed record LiveTileBadge(
    int? Number,
    LiveTileBadgeGlyph Glyph = LiveTileBadgeGlyph.None)
{
    public static readonly LiveTileBadge Empty = new(null, LiveTileBadgeGlyph.None);

    public bool IsEmpty => (Number is null or <= 0) && Glyph == LiveTileBadgeGlyph.None;

    public string? DisplayNumber => Number switch
    {
        null or <= 0 => null,
        > 99 => "99+",
        int n => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

public sealed record LiveTileQueueEntry(
    string Id,
    string? Tag,
    string? Group,
    DateTimeOffset ArrivalUtc,
    DateTimeOffset? ExpiryUtc,
    bool ExpiresOnReboot,
    long Order,
    IReadOnlyList<LiveTileBinding> Bindings);

public sealed record LiveTileSnapshot(
    string AppIdentity,
    IReadOnlyList<LiveTileQueueEntry> Entries,
    LiveTileBadge? Badge,
    DateTimeOffset? NextExpiryUtc = null)
{
    public bool HasVisualContent => Entries.Count > 0;
    public bool HasBadge => Badge is { IsEmpty: false };
    public bool IsEmpty => !HasVisualContent && !HasBadge;

    public IReadOnlyList<LiveTileBinding> SelectMatchingBindings(GridSize gridSize)
    {
        if (Entries.Count == 0) return [];
        var preferred = LiveTileSizeRules.ForGridSize(gridSize);
        var exact = new List<LiveTileBinding>(Entries.Count);
        foreach (var entry in Entries)
        {
            foreach (var binding in entry.Bindings)
            {
                if (binding.Size == preferred && binding.HasContent)
                {
                    exact.Add(binding);
                    break;
                }
            }
        }
        if (exact.Count > 0) return exact;

        var fallback = new List<LiveTileBinding>(Entries.Count);
        foreach (var entry in Entries)
        {
            if (LiveTileSizeRules.SelectBinding(entry.Bindings, gridSize) is { } binding)
                fallback.Add(binding);
        }
        return fallback;
    }

    public LiveTileBinding? SelectBinding(int entryIndex, GridSize gridSize)
    {
        var matching = SelectMatchingBindings(gridSize);
        if (matching.Count == 0) return null;
        var safeIndex = entryIndex >= 0 ? entryIndex % matching.Count : 0;
        return matching[safeIndex];
    }
}

public static class LiveTileSizeRules
{
    public static LiveTileSize ForGridSize(GridSize size)
    {
        if (size.Columns <= 1 && size.Rows <= 1) return LiveTileSize.Small;
        if (size.Columns >= 3 && size.Rows >= 3) return LiveTileSize.Large;
        if (size.Columns >= 3 && size.Rows <= 2) return LiveTileSize.Wide;
        if (size.Columns <= 2 && size.Rows <= 2) return LiveTileSize.Medium;
        return size.Columns > size.Rows ? LiveTileSize.Wide : LiveTileSize.Medium;
    }

    public static LiveTileBinding? SelectBinding(IReadOnlyList<LiveTileBinding> bindings, GridSize gridSize)
    {
        if (bindings.Count == 0) return null;
        var preferred = ForGridSize(gridSize);
        foreach (var binding in bindings)
            if (binding.Size == preferred && binding.HasContent)
                return binding;

        // Small tiles do not pull in wide/large text blocks; only explicit small bindings render on 1x1.
        if (preferred == LiveTileSize.Small) return null;

        ReadOnlySpan<LiveTileSize> fallbackOrder = preferred switch
        {
            LiveTileSize.Large => [LiveTileSize.Wide, LiveTileSize.Medium],
            LiveTileSize.Wide => [LiveTileSize.Medium, LiveTileSize.Large],
            _ => [LiveTileSize.Wide, LiveTileSize.Large],
        };
        foreach (var size in fallbackOrder)
            foreach (var binding in bindings)
                if (binding.Size == size && binding.HasContent)
                    return binding;
        return null;
    }
}
