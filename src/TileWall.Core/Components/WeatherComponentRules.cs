using System.Text;
using TileWall.Core.Grid;
using TileWall.Core.Wall;

namespace TileWall.Core.Components;

public static class WeatherComponentRules
{
    public const TileSizePreset DefaultSize = TileSizePreset.Medium;
    public const int MaximumLocationLength = 120;

    public static IReadOnlyList<TileSizePreset> SizePresets => MemberSizeRules.TilePresets;
    public static GridRect Bounds(TileSizePreset preset) => MemberSizeRules.TileBounds(preset);
    public static bool IsSize(GridSize size) => FindSize(size) is not null;
    public static TileSizePreset GetSize(GridSize size) => FindSize(size) ?? throw new ArgumentOutOfRangeException(nameof(size));

    public static bool IsValidLocationText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumLocationLength ||
            value.AsSpan().Trim().Length != value.Length)
            return false;
        for (var i = 0; i < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, i, out var rune) || Rune.IsControl(rune)) return false;
            i += rune.Utf16SequenceLength;
        }
        return true;
    }

    internal static bool HasValidContent(WeatherMember member) =>
        Enum.IsDefined(member.Provider) && Enum.IsDefined(member.TemperatureUnit) &&
        (member.LocationKey is null && member.LocationLabel is null ||
         IsValidLocationText(member.LocationKey) && IsValidLocationText(member.LocationLabel)) &&
        member.Entry is null && member.TargetInput is null && member.SourceShortcutPath is null &&
        member.TargetDisplayName is null && member.Carousel is null &&
        member.Images is { Kind: MemberImageSourceKind.None, Path: null, Media: null, ManagedGallery: null, IconSeries: null };

    private static TileSizePreset? FindSize(GridSize size)
    {
        foreach (var preset in SizePresets)
            if (Bounds(preset).Size == size) return preset;
        return null;
    }
}
