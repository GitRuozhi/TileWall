using TileWall.Core.Grid;
using TinyPinyin;

namespace TileWall.Core.Wall;

public sealed record FolderEntryFact(
    string FullPath,
    string Name,
    string DisplayName,
    bool IsDirectory,
    bool IsShortcut,
    bool IsHidden,
    bool IsSystem,
    long SizeBytes,
    DateTimeOffset ModifiedUtc,
    string? FirstLetterBucket = null);

public sealed record FolderLayoutItem(FolderEntryFact Entry, GridRect Bounds);

public enum FolderFileTypeCategory
{
    Folders = 0,
    AppsAndShortcuts = 1,
    Images = 2,
    Documents = 3,
    AudioAndVideo = 4,
    Archives = 5,
    CodeAndText = 6,
    Other = 7,
}

public enum FolderModifiedDateBucket
{
    Today = 0,
    Yesterday = 1,
    ThisWeek = 2,
    ThisMonth = 3,
    Earlier = 4,
}

/// <summary>Pure filtering, categorization, sorting and row-wrapping layout rules for Folder automatic groups.</summary>
public static class FolderGroupRules
{
    public const int MaxFolderPathLength = 32768;
    public const int ColumnsPerRow = WallLayoutEngine.CellsPerLane;

    private static readonly HashSet<string> AppAndShortcutExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".lnk", ".url", ".msi", ".bat", ".cmd", ".ps1",
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".svg", ".ico", ".tif", ".tiff", ".avif", ".heic",
    };

    private static readonly HashSet<string> RasterImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".avif", ".heic",
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".rtf", ".odt", ".ods", ".odp", ".epub",
    };

    private static readonly HashSet<string> AudioAndVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".mp3", ".flac", ".wav", ".aac", ".ogg", ".m4a",
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".xz", ".iso",
    };

    private static readonly HashSet<string> CodeAndTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".xml", ".yaml", ".yml", ".csv", ".ini", ".log",
        ".cs", ".cpp", ".h", ".py", ".js", ".ts", ".html", ".css", ".sql",
    };

    public static string? NormalizeFolderPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        if (trimmed.Length > MaxFolderPathLength || trimmed.IndexOf('\0') >= 0) return null;
        if (trimmed.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!Path.IsPathFullyQualified(trimmed)) return null;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            return full.Length is > 0 and <= MaxFolderPathLength ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public static bool IsValidFolderPath(string? path) => NormalizeFolderPath(path) is not null;

    public static bool IsValidConfig(FolderGroupConfig? config) =>
        config is not null && IsValidFolderPath(config.Path) &&
        Enum.IsDefined(config.SortBy) && Enum.IsDefined(config.GroupBy);

    public static string DefaultDisplayTitle(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return string.Empty;
        var trimmed = Path.TrimEndingDirectorySeparator(folderPath.Trim());
        var leaf = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(leaf) ? trimmed : leaf;
    }

    public static bool IsShortcutName(string? name, bool isDirectory)
    {
        if (isDirectory || string.IsNullOrWhiteSpace(name)) return false;
        var ext = Path.GetExtension(name);
        return ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".url", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a non-directory file name is a bitmap image suitable for direct image-tile display.</summary>
    public static bool IsRasterImageFileName(string? name, bool isDirectory = false)
    {
        if (isDirectory || string.IsNullOrWhiteSpace(name)) return false;
        var ext = Path.GetExtension(name);
        return !string.IsNullOrEmpty(ext) && RasterImageExtensions.Contains(ext);
    }

    public static bool ShouldInclude(FolderEntryFact entry, bool showHidden = false)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.Name)) return false;
        if (entry.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
            entry.Name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase))
            return false;
        if (entry.IsHidden && entry.IsSystem) return false;
        if (!showHidden && entry.IsHidden) return false;
        return true;
    }

    public static bool ShouldInclude(FolderEntryFact entry, FolderGroupConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return ShouldInclude(entry, config.ShowHidden);
    }

    public static FolderFileTypeCategory ClassifyFileType(FolderEntryFact entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsDirectory) return FolderFileTypeCategory.Folders;
        var ext = Path.GetExtension(entry.Name);
        if (string.IsNullOrEmpty(ext)) return FolderFileTypeCategory.Other;
        if (AppAndShortcutExtensions.Contains(ext)) return FolderFileTypeCategory.AppsAndShortcuts;
        if (ImageExtensions.Contains(ext)) return FolderFileTypeCategory.Images;
        if (DocumentExtensions.Contains(ext)) return FolderFileTypeCategory.Documents;
        if (AudioAndVideoExtensions.Contains(ext)) return FolderFileTypeCategory.AudioAndVideo;
        if (ArchiveExtensions.Contains(ext)) return FolderFileTypeCategory.Archives;
        if (CodeAndTextExtensions.Contains(ext)) return FolderFileTypeCategory.CodeAndText;
        return FolderFileTypeCategory.Other;
    }

    public static FolderModifiedDateBucket ClassifyModifiedDate(DateTimeOffset modifiedUtc, DateTimeOffset nowLocal)
    {
        var today = nowLocal.Date;
        var localDate = modifiedUtc.ToOffset(nowLocal.Offset).Date;
        if (localDate >= today) return FolderModifiedDateBucket.Today;
        if (localDate == today.AddDays(-1)) return FolderModifiedDateBucket.Yesterday;
        var daysSinceMonday = ((int)today.DayOfWeek + 6) % 7;
        var weekStart = today.AddDays(-daysSinceMonday);
        if (localDate >= weekStart) return FolderModifiedDateBucket.ThisWeek;
        if (localDate.Year == today.Year && localDate.Month == today.Month)
            return FolderModifiedDateBucket.ThisMonth;
        return FolderModifiedDateBucket.Earlier;
    }

    public static string ResolveFirstLetterBucket(FolderEntryFact entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!string.IsNullOrWhiteSpace(entry.FirstLetterBucket))
            return NormalizeFirstLetterToken(entry.FirstLetterBucket);
        return ResolveFirstLetterBucket(string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Name : entry.DisplayName);
    }

    public static string ResolveFirstLetterBucket(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "#";
        var trimmed = name.TrimStart();
        if (trimmed.Length == 0) return "#";
        var first = trimmed[0];
        if (char.IsAsciiLetter(first)) return char.ToUpperInvariant(first).ToString();
        if (PinyinHelper.IsChinese(first))
        {
            var pinyin = PinyinHelper.GetPinyin(first.ToString(), string.Empty);
            if (!string.IsNullOrEmpty(pinyin) && char.IsAsciiLetter(pinyin[0]))
                return char.ToUpperInvariant(pinyin[0]).ToString();
        }
        return "#";
    }

    /// <summary>Computes the adaptive row count (1..AutoGroupRules.MaxRows) needed to display all visible entries.</summary>
    public static int MeasureRequiredRows(
        IEnumerable<FolderEntryFact> entries,
        FolderGroupConfig config,
        DateTimeOffset? nowLocal = null,
        bool? showHiddenOverride = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(config);
        var showHidden = showHiddenOverride ?? config.ShowHidden;
        var filtered = entries.Where(entry => entry is not null && ShouldInclude(entry, showHidden)).ToList();
        if (filtered.Count == 0) return 1;

        if (!config.GroupItems)
            return Math.Clamp((filtered.Count + ColumnsPerRow - 1) / ColumnsPerRow, 1, AutoGroupRules.MaxRows);

        var referenceNow = nowLocal ?? DateTimeOffset.Now;
        var counts = new Dictionary<GroupKey, int>();
        foreach (var entry in filtered)
        {
            var key = ResolveGroupKey(entry, config.GroupBy, referenceNow);
            counts[key] = counts.TryGetValue(key, out var existing) ? existing + 1 : 1;
        }

        var rows = 0;
        foreach (var count in counts.Values)
        {
            rows += (count + ColumnsPerRow - 1) / ColumnsPerRow;
            if (rows >= AutoGroupRules.MaxRows) return AutoGroupRules.MaxRows;
        }
        return Math.Clamp(rows, 1, AutoGroupRules.MaxRows);
    }

    public static IReadOnlyList<FolderLayoutItem> LayoutItems(
        IEnumerable<FolderEntryFact> entries,
        FolderGroupConfig config,
        int displayRows,
        DateTimeOffset? nowLocal = null,
        bool? showHiddenOverride = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(config);
        var maxRows = Math.Clamp(displayRows, 1, AutoGroupRules.MaxRows);
        var showHidden = showHiddenOverride ?? config.ShowHidden;
        var filtered = entries.Where(entry => entry is not null && ShouldInclude(entry, showHidden)).ToList();
        if (filtered.Count == 0) return [];

        var itemComparer = Comparer<FolderEntryFact>.Create((left, right) =>
            CompareEntries(left, right, config.SortBy, config.SortDescending));

        if (!config.GroupItems)
        {
            filtered.Sort(itemComparer);
            var capacity = Math.Min(filtered.Count, maxRows * ColumnsPerRow);
            var flat = new List<FolderLayoutItem>(capacity);
            for (var index = 0; index < capacity; index++)
                flat.Add(new(filtered[index], new(index % ColumnsPerRow, index / ColumnsPerRow, 1, 1)));
            return flat;
        }

        var referenceNow = nowLocal ?? DateTimeOffset.Now;
        var buckets = new Dictionary<GroupKey, List<FolderEntryFact>>();
        foreach (var entry in filtered)
        {
            var key = ResolveGroupKey(entry, config.GroupBy, referenceNow);
            if (!buckets.TryGetValue(key, out var list))
            {
                list = [];
                buckets.Add(key, list);
            }
            list.Add(entry);
        }

        var groups = new List<LogicalGroup>(buckets.Count);
        foreach (var (key, list) in buckets)
        {
            list.Sort(itemComparer);
            groups.Add(new(key, list));
        }

        groups.Sort((left, right) => CompareGroups(left, right, config.GroupDescending));

        var result = new List<FolderLayoutItem>();
        var row = 0;
        foreach (var group in groups)
        {
            if (row >= maxRows) break;
            var col = 0;
            foreach (var entry in group.Items)
            {
                if (col >= ColumnsPerRow)
                {
                    row++;
                    col = 0;
                    if (row >= maxRows) break;
                }
                result.Add(new(entry, new(col, row, 1, 1)));
                col++;
            }
            row++;
        }
        return result;
    }

    private static int CompareEntries(FolderEntryFact left, FolderEntryFact right,
        FolderGroupSortBy sortBy, bool descending)
    {
        int primary;
        switch (sortBy)
        {
            case FolderGroupSortBy.Name:
                if (left.IsDirectory != right.IsDirectory) return left.IsDirectory ? -1 : 1;
                primary = CompareName(left, right);
                return descending ? -primary : primary;

            case FolderGroupSortBy.FileType:
                if (left.IsDirectory != right.IsDirectory) return left.IsDirectory ? -1 : 1;
                primary = ((int)ClassifyFileType(left)).CompareTo((int)ClassifyFileType(right));
                if (primary == 0)
                    primary = StringComparer.OrdinalIgnoreCase.Compare(
                        NormalizedExtension(left), NormalizedExtension(right));
                if (primary != 0) return descending ? -primary : primary;
                return CompareName(left, right);

            case FolderGroupSortBy.ModifiedTime:
                primary = left.ModifiedUtc.CompareTo(right.ModifiedUtc);
                if (primary != 0) return descending ? -primary : primary;
                return CompareName(left, right);

            case FolderGroupSortBy.Size:
                primary = left.SizeBytes.CompareTo(right.SizeBytes);
                if (primary != 0) return descending ? -primary : primary;
                return CompareName(left, right);

            default:
                return CompareName(left, right);
        }
    }

    private static int CompareGroups(LogicalGroup left, LogicalGroup right, bool groupDescending)
    {
        var cmp = left.Key.CompareTo(right.Key);
        return groupDescending ? -cmp : cmp;
    }

    private static int CompareName(FolderEntryFact left, FolderEntryFact right)
    {
        var cmp = StringComparer.OrdinalIgnoreCase.Compare(left.DisplayName, right.DisplayName);
        if (cmp != 0) return cmp;
        cmp = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        if (cmp != 0) return cmp;
        return StringComparer.OrdinalIgnoreCase.Compare(left.FullPath, right.FullPath);
    }

    private static string NormalizedExtension(FolderEntryFact entry) =>
        entry.IsDirectory ? string.Empty : Path.GetExtension(entry.Name).ToLowerInvariant();

    private static string NormalizeFirstLetterToken(string token)
    {
        var trimmed = token.Trim();
        if (trimmed.Length == 0) return "#";
        var first = trimmed[0];
        return char.IsAsciiLetter(first) ? char.ToUpperInvariant(first).ToString() : "#";
    }

    private static GroupKey ResolveGroupKey(FolderEntryFact entry, FolderGroupGrouping groupBy, DateTimeOffset nowLocal)
    {
        switch (groupBy)
        {
            case FolderGroupGrouping.FileType:
                return new((int)ClassifyFileType(entry), string.Empty);

            case FolderGroupGrouping.ModifiedDate:
                return new((int)ClassifyModifiedDate(entry.ModifiedUtc, nowLocal), string.Empty);

            case FolderGroupGrouping.Extension:
                if (entry.IsDirectory) return new(0, string.Empty);
                var ext = NormalizedExtension(entry);
                return string.IsNullOrEmpty(ext) ? new(2, string.Empty) : new(1, ext);

            case FolderGroupGrouping.FirstLetter:
                var letter = ResolveFirstLetterBucket(entry);
                var rank = letter.Length == 1 && letter[0] is >= 'A' and <= 'Z' ? letter[0] - 'A' : 26;
                return new(rank, letter);

            default:
                return new((int)ClassifyFileType(entry), string.Empty);
        }
    }

    private readonly record struct GroupKey(int Rank, string Text) : IComparable<GroupKey>
    {
        public int CompareTo(GroupKey other)
        {
            var cmp = Rank.CompareTo(other.Rank);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(Text, other.Text);
        }
    }

    private sealed record LogicalGroup(
        GroupKey Key,
        List<FolderEntryFact> Items);
}
