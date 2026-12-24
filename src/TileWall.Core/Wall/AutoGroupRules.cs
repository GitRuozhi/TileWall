namespace TileWall.Core.Wall;

/// <summary>Bounds and defaults for the two automatic groups. Kept in one place so
/// projection, layout and the edit pages cannot drift apart.</summary>
public static class AutoGroupRules
{
    public const int DefaultRecentlyUsedRows = 2;
    public const int DefaultRecentlyAddedRows = 1;
    public const int DefaultFolderRows = 4;
    public const int MaxRows = 8;
    public const int DefaultRecentlyAddedDays = 7;
    public const int MaxRecentlyAddedDays = 30;
    public const int DefaultRecentlyUsedMediumCount = 2;
    public const int MediumColumns = WallLayoutEngine.CellsPerLane / 2;
    public const int MaxRecentlyUsedMediumCount = MaxRows / 2 * MediumColumns;

    public static int Rows(int? value, int fallback) => Math.Clamp(value ?? fallback, 1, MaxRows);

    public static int Days(int? value) => Math.Clamp(value ?? DefaultRecentlyAddedDays, 1, MaxRecentlyAddedDays);

    public static int MediumCount(int? value) =>
        Math.Clamp(value ?? DefaultRecentlyUsedMediumCount, 0, MaxRecentlyUsedMediumCount);

    /// <summary>Each 2-row band holds one medium tile per pair of columns.</summary>
    public static int MediumCapacity(int rows) => Math.Max(0, rows / 2) * MediumColumns;

    public static int MediumCount(int? value, int rows) =>
        Math.Clamp(value ?? DefaultRecentlyUsedMediumCount, 0, MediumCapacity(rows));

    /// <summary>Rows needed to display every medium tile, without a medium-specific hard cap.</summary>
    public static int RowsForMedium(int rows, int mediumCount)
    {
        var bands = (mediumCount + MediumColumns - 1) / MediumColumns;
        return Math.Clamp(Math.Max(rows, mediumCount > 0 ? Math.Max(2, bands * 2) : 1), 1, MaxRows);
    }

    /// <summary>Medium tiles are 2x2, so a group that shows any medium tile needs two rows.</summary>
    public static int NormalizeRowsForMedium(int rows, int mediumCount) =>
        RowsForMedium(rows, mediumCount);
}
