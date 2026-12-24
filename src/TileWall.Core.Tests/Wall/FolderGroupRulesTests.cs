using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TileWall.Core.Exchange;
using TileWall.Core.Grid;
using TileWall.Core.Storage;
using TileWall.Core.Tests.Fixtures;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Wall;

public sealed class FolderGroupRulesTests
{
    private static readonly WallMetrics Metrics = new();
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 23, 12, 0, 0, TimeSpan.FromHours(8));

    private static FolderEntryFact Entry(
        string name,
        bool isDirectory = false,
        bool isHidden = false,
        bool isSystem = false,
        long size = 100,
        DateTimeOffset? modifiedUtc = null,
        string? displayName = null,
        string? firstLetter = null)
    {
        var isShortcut = FolderGroupRules.IsShortcutName(name, isDirectory);
        var resolvedDisplay = displayName ?? (isShortcut ? Path.GetFileNameWithoutExtension(name) : name);
        return new FolderEntryFact(
            FullPath: $@"D:\Workspace\{name}",
            Name: name,
            DisplayName: resolvedDisplay,
            IsDirectory: isDirectory,
            IsShortcut: isShortcut,
            IsHidden: isHidden,
            IsSystem: isSystem,
            SizeBytes: isDirectory ? 0 : size,
            ModifiedUtc: modifiedUtc ?? BaseTime.ToUniversalTime(),
            FirstLetterBucket: firstLetter);
    }

    private static FolderGroupConfig DefaultConfig(string path = @"D:\Workspace") => new() { Path = path };

    private static WallLayoutResult Apply(WallDocument wall, WallAction action) =>
        WallLayoutEngine.TryApply(wall, action, Metrics.WallWidth(64), Metrics.WallHeight(Math.Max(wall.Rows, 16)), Metrics);

    private static TileMember Tile(string id, int column = 0, int row = 0) =>
        new() { Id = id, LocalBounds = new(column, row, 1, 1) };

    [Fact]
    public void DefaultsUseFourRowsAndModifiedTimeDescending()
    {
        Assert.Equal(4, AutoGroupRules.DefaultFolderRows);
        var config = DefaultConfig();
        Assert.Equal(FolderGroupSortBy.ModifiedTime, config.SortBy);
        Assert.True(config.SortDescending);
        Assert.False(config.GroupItems);
        Assert.Equal(FolderGroupGrouping.FileType, config.GroupBy);
        Assert.False(config.ShowHidden);
        Assert.False(config.HideSubfolders);

        var entries = Enumerable.Range(1, 35)
            .Select(i => Entry($"file-{i:D2}.txt", modifiedUtc: BaseTime.ToUniversalTime().AddMinutes(i)))
            .ToArray();

        var layout = FolderGroupRules.LayoutItems(entries, config, AutoGroupRules.DefaultFolderRows, BaseTime);

        Assert.Equal(32, layout.Count);
        Assert.Equal("file-35.txt", layout[0].Entry.Name);
        Assert.Equal(new GridRect(0, 0, 1, 1), layout[0].Bounds);
        Assert.Equal("file-28.txt", layout[7].Entry.Name);
        Assert.Equal(new GridRect(7, 0, 1, 1), layout[7].Bounds);
        Assert.Equal("file-27.txt", layout[8].Entry.Name);
        Assert.Equal(new GridRect(0, 1, 1, 1), layout[8].Bounds);
        Assert.Equal("file-04.txt", layout[31].Entry.Name);
        Assert.Equal(new GridRect(7, 3, 1, 1), layout[31].Bounds);
        Assert.All(layout, item =>
        {
            Assert.Equal(1, item.Bounds.Width);
            Assert.Equal(1, item.Bounds.Height);
        });
    }

    [Fact]
    public void FilteringSkipsSystemMetaFilesAndHonorsShowHiddenWhileKeepingSubfolders()
    {
        var entries = new[]
        {
            Entry("desktop.ini"),
            Entry("DESKTOP.INI"),
            Entry("Thumbs.db"),
            Entry("thumbs.DB"),
            Entry("ntuser.dat", isHidden: true, isSystem: true),
            Entry("CustomizedFolder", isDirectory: true, isHidden: false, isSystem: true),
            Entry(".env", isHidden: true, isSystem: false),
            Entry("SubDir", isDirectory: true),
            Entry("folder.lnk", isDirectory: true),
            Entry("app.lnk", isDirectory: false),
            Entry("note.txt"),
        };

        var defaultResult = FolderGroupRules.LayoutItems(entries, DefaultConfig(), 4, BaseTime)
            .Select(item => item.Entry.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("desktop.ini", defaultResult);
        Assert.DoesNotContain("DESKTOP.INI", defaultResult);
        Assert.DoesNotContain("Thumbs.db", defaultResult);
        Assert.DoesNotContain("thumbs.DB", defaultResult);
        Assert.DoesNotContain("ntuser.dat", defaultResult);
        Assert.DoesNotContain(".env", defaultResult);
        Assert.Contains("CustomizedFolder", defaultResult);
        Assert.Contains("SubDir", defaultResult);
        Assert.Contains("folder.lnk", defaultResult);
        Assert.Contains("app.lnk", defaultResult);
        Assert.Contains("note.txt", defaultResult);

        // Directory ending with .lnk must never be misclassified as a shortcut.
        var dirLnk = entries.Single(e => e.Name == "folder.lnk");
        Assert.False(dirLnk.IsShortcut);
        Assert.Equal(FolderFileTypeCategory.Folders, FolderGroupRules.ClassifyFileType(dirLnk));
        Assert.Equal(FolderFileTypeCategory.AppsAndShortcuts,
            FolderGroupRules.ClassifyFileType(entries.Single(e => e.Name == "app.lnk")));

        // Explorer Hidden=1 shows non-system hidden files but still excludes desktop.ini and Hidden+System.
        var withHiddenOverride = FolderGroupRules.LayoutItems(entries, DefaultConfig(), 4, BaseTime, showHiddenOverride: true)
            .Select(item => item.Entry.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(".env", withHiddenOverride);
        Assert.DoesNotContain("ntuser.dat", withHiddenOverride);
        Assert.DoesNotContain("desktop.ini", withHiddenOverride);

        // Legacy HideSubfolders=true no longer hides subfolders; they follow Explorer visibility.
        var legacyHideFolders = FolderGroupRules.LayoutItems(
            entries,
            DefaultConfig() with { HideSubfolders = true },
            4,
            BaseTime,
            showHiddenOverride: false)
            .Select(item => item.Entry.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("SubDir", legacyHideFolders);
        Assert.Contains("folder.lnk", legacyHideFolders);
        Assert.Contains("CustomizedFolder", legacyHideFolders);
        Assert.DoesNotContain(".env", legacyHideFolders);
        Assert.Contains("app.lnk", legacyHideFolders);
        Assert.Contains("note.txt", legacyHideFolders);
    }

    [Fact]
    public void SortModesRespectFoldersFirstAndPureDimensionRules()
    {
        var t0 = BaseTime.ToUniversalTime();
        var entries = new[]
        {
            Entry("z-folder", isDirectory: true, modifiedUtc: t0.AddMinutes(1)),
            Entry("a-folder", isDirectory: true, modifiedUtc: t0.AddMinutes(3)),
            Entry("beta.txt", size: 500, modifiedUtc: t0.AddMinutes(4)),
            Entry("alpha.png", size: 100, modifiedUtc: t0.AddMinutes(2)),
            Entry("gamma.pdf", size: 500, modifiedUtc: t0.AddMinutes(2)),
        };

        // Name Asc: folders first, then files alphabetically.
        var nameAsc = FolderGroupRules.LayoutItems(entries, DefaultConfig() with
        { SortBy = FolderGroupSortBy.Name, SortDescending = false }, 4, BaseTime)
            .Select(i => i.Entry.Name).ToArray();
        Assert.Equal(["a-folder", "z-folder", "alpha.png", "beta.txt", "gamma.pdf"], nameAsc);

        // Name Desc: folders STILL first, descending within folders and within files.
        var nameDesc = FolderGroupRules.LayoutItems(entries, DefaultConfig() with
        { SortBy = FolderGroupSortBy.Name, SortDescending = true }, 4, BaseTime)
            .Select(i => i.Entry.Name).ToArray();
        Assert.Equal(["z-folder", "a-folder", "gamma.pdf", "beta.txt", "alpha.png"], nameDesc);

        // FileType Asc: folders first, then Images (2), Documents (3), CodeAndText (6).
        var typeAsc = FolderGroupRules.LayoutItems(entries, DefaultConfig() with
        { SortBy = FolderGroupSortBy.FileType, SortDescending = false }, 4, BaseTime)
            .Select(i => i.Entry.Name).ToArray();
        Assert.Equal(["a-folder", "z-folder", "alpha.png", "gamma.pdf", "beta.txt"], typeAsc);

        // FileType Desc: folders first, then CodeAndText (6), Documents (3), Images (2).
        var typeDesc = FolderGroupRules.LayoutItems(entries, DefaultConfig() with
        { SortBy = FolderGroupSortBy.FileType, SortDescending = true }, 4, BaseTime)
            .Select(i => i.Entry.Name).ToArray();
        Assert.Equal(["a-folder", "z-folder", "beta.txt", "gamma.pdf", "alpha.png"], typeDesc);

        // ModifiedTime Desc: pure dimension, folders interleaved by timestamp, Name tiebreaker.
        var timeDesc = FolderGroupRules.LayoutItems(entries, DefaultConfig() with
        { SortBy = FolderGroupSortBy.ModifiedTime, SortDescending = true }, 4, BaseTime)
            .Select(i => i.Entry.Name).ToArray();
        Assert.Equal(["beta.txt", "a-folder", "alpha.png", "gamma.pdf", "z-folder"], timeDesc);

        // ModifiedTime Asc: pure dimension ascending, Name tiebreaker.
        var timeAsc = FolderGroupRules.LayoutItems(entries, DefaultConfig() with
        { SortBy = FolderGroupSortBy.ModifiedTime, SortDescending = false }, 4, BaseTime)
            .Select(i => i.Entry.Name).ToArray();
        Assert.Equal(["z-folder", "alpha.png", "gamma.pdf", "a-folder", "beta.txt"], timeAsc);

        // Size Desc: pure dimension descending, Name tiebreaker (beta.txt & gamma.pdf both 500; folders 0).
        var sizeDesc = FolderGroupRules.LayoutItems(entries, DefaultConfig() with
        { SortBy = FolderGroupSortBy.Size, SortDescending = true }, 4, BaseTime)
            .Select(i => i.Entry.Name).ToArray();
        Assert.Equal(["beta.txt", "gamma.pdf", "alpha.png", "a-folder", "z-folder"], sizeDesc);

        // Size Asc: pure dimension ascending, Name tiebreaker.
        var sizeAsc = FolderGroupRules.LayoutItems(entries, DefaultConfig() with
        { SortBy = FolderGroupSortBy.Size, SortDescending = false }, 4, BaseTime)
            .Select(i => i.Entry.Name).ToArray();
        Assert.Equal(["a-folder", "z-folder", "alpha.png", "beta.txt", "gamma.pdf"], sizeAsc);
    }

    [Fact]
    public void PureLayoutGroupingStartsEachGroupOnNewRowWrapsOverEightAndTruncatesAtDisplayRows()
    {
        var entries = new List<FolderEntryFact>
        {
            Entry("Dir1", isDirectory: true),
            Entry("Dir2", isDirectory: true),
            Entry("Dir3", isDirectory: true),
        };
        for (var i = 1; i <= 10; i++)
            entries.Add(Entry($"pic-{i:D2}.png"));
        entries.Add(Entry("doc-01.pdf"));
        entries.Add(Entry("doc-02.pdf"));
        entries.Add(Entry("archive.zip"));

        // Name Asc + GroupBy FileType -> fixed order: Folders (3) -> Images (10) -> Documents (2) -> Archives (1)
        var config = DefaultConfig() with
        {
            SortBy = FolderGroupSortBy.Name,
            SortDescending = false,
            GroupItems = true,
            GroupBy = FolderGroupGrouping.FileType,
        };

        var layout4 = FolderGroupRules.LayoutItems(entries, config, displayRows: 4, BaseTime);

        // Row 0: 3 folders at cols 0..2; cols 3..7 empty (NO sub-header rows).
        Assert.Equal(new GridRect(0, 0, 1, 1), layout4.Single(i => i.Entry.Name == "Dir1").Bounds);
        Assert.Equal(new GridRect(2, 0, 1, 1), layout4.Single(i => i.Entry.Name == "Dir3").Bounds);
        Assert.Equal(3, layout4.Count(i => i.Bounds.Row == 0));

        // Row 1 & Row 2: 10 images wrap across rows 1 (cols 0..7) and 2 (cols 0..1); cols 2..7 on row 2 empty.
        Assert.Equal(new GridRect(0, 1, 1, 1), layout4.Single(i => i.Entry.Name == "pic-01.png").Bounds);
        Assert.Equal(new GridRect(7, 1, 1, 1), layout4.Single(i => i.Entry.Name == "pic-08.png").Bounds);
        Assert.Equal(new GridRect(0, 2, 1, 1), layout4.Single(i => i.Entry.Name == "pic-09.png").Bounds);
        Assert.Equal(new GridRect(1, 2, 1, 1), layout4.Single(i => i.Entry.Name == "pic-10.png").Bounds);
        Assert.Equal(8, layout4.Count(i => i.Bounds.Row == 1));
        Assert.Equal(2, layout4.Count(i => i.Bounds.Row == 2));

        // Row 3: 2 documents at cols 0..1; Archives group starts at row 4 -> truncated!
        Assert.Equal(new GridRect(0, 3, 1, 1), layout4.Single(i => i.Entry.Name == "doc-01.pdf").Bounds);
        Assert.Equal(new GridRect(1, 3, 1, 1), layout4.Single(i => i.Entry.Name == "doc-02.pdf").Bounds);
        Assert.DoesNotContain(layout4, i => i.Entry.Name == "archive.zip");
        Assert.Equal(15, layout4.Count);

        // Mid-group truncation at displayRows = 2: row 0 = 3 folders, row 1 = first 8 images only.
        var layout2 = FolderGroupRules.LayoutItems(entries, config, displayRows: 2, BaseTime);
        Assert.Equal(11, layout2.Count);
        Assert.Contains(layout2, i => i.Entry.Name == "pic-08.png" && i.Bounds == new GridRect(7, 1, 1, 1));
        Assert.DoesNotContain(layout2, i => i.Entry.Name == "pic-09.png");
    }

    [Fact]
    public void GroupingOrdersLogicalGroupsByGroupKeyAndRespectsGroupDescending()
    {
        var t0 = BaseTime.ToUniversalTime();
        var entries = new[]
        {
            Entry("folder-a", isDirectory: true, modifiedUtc: t0.AddHours(1)),
            Entry("img-old.png", size: 50, modifiedUtc: t0.AddHours(2)),
            Entry("img-new.jpg", size: 80, modifiedUtc: t0.AddHours(9)),
            Entry("doc-newest.pdf", size: 20, modifiedUtc: t0.AddHours(10)),
            Entry("archive-huge.zip", size: 9000, modifiedUtc: t0.AddHours(3)),
        };

        // GroupDescending = false (ascending): Folders -> Images -> Documents -> Archives.
        // Items inside Images still sort by SortBy (ModifiedTime Descending): img-new.jpg before img-old.png.
        var fileTypeAsc = FolderGroupRules.LayoutItems(entries, DefaultConfig() with
        {
            SortBy = FolderGroupSortBy.ModifiedTime,
            SortDescending = true,
            GroupItems = true,
            GroupBy = FolderGroupGrouping.FileType,
            GroupDescending = false,
        }, 4, BaseTime);

        Assert.Equal(0, fileTypeAsc.Single(i => i.Entry.Name == "folder-a").Bounds.Row);
        Assert.Equal(1, fileTypeAsc.Single(i => i.Entry.Name == "img-new.jpg").Bounds.Row);
        Assert.Equal(0, fileTypeAsc.Single(i => i.Entry.Name == "img-new.jpg").Bounds.Column);
        Assert.Equal(1, fileTypeAsc.Single(i => i.Entry.Name == "img-old.png").Bounds.Row);
        Assert.Equal(1, fileTypeAsc.Single(i => i.Entry.Name == "img-old.png").Bounds.Column);
        Assert.Equal(2, fileTypeAsc.Single(i => i.Entry.Name == "doc-newest.pdf").Bounds.Row);
        Assert.Equal(3, fileTypeAsc.Single(i => i.Entry.Name == "archive-huge.zip").Bounds.Row);

        // GroupDescending = true (descending): Archives -> Documents -> Images -> Folders.
        // Items inside Images keep SortBy (ModifiedTime Descending): img-new.jpg still before img-old.png.
        var fileTypeDesc = FolderGroupRules.LayoutItems(entries, DefaultConfig() with
        {
            SortBy = FolderGroupSortBy.ModifiedTime,
            SortDescending = true,
            GroupItems = true,
            GroupBy = FolderGroupGrouping.FileType,
            GroupDescending = true,
        }, 4, BaseTime);

        Assert.Equal(0, fileTypeDesc.Single(i => i.Entry.Name == "archive-huge.zip").Bounds.Row);
        Assert.Equal(1, fileTypeDesc.Single(i => i.Entry.Name == "doc-newest.pdf").Bounds.Row);
        Assert.Equal(2, fileTypeDesc.Single(i => i.Entry.Name == "img-new.jpg").Bounds.Row);
        Assert.Equal(0, fileTypeDesc.Single(i => i.Entry.Name == "img-new.jpg").Bounds.Column);
        Assert.Equal(2, fileTypeDesc.Single(i => i.Entry.Name == "img-old.png").Bounds.Row);
        Assert.Equal(1, fileTypeDesc.Single(i => i.Entry.Name == "img-old.png").Bounds.Column);
        Assert.Equal(3, fileTypeDesc.Single(i => i.Entry.Name == "folder-a").Bounds.Row);

        // FirstLetter descending reverses bucket order (# -> Z -> ... -> A)
        var letterDesc = FolderGroupRules.LayoutItems(
            [Entry("123.txt"), Entry("上海.md"), Entry("apple.txt")],
            DefaultConfig() with
            {
                SortBy = FolderGroupSortBy.Name,
                SortDescending = false,
                GroupItems = true,
                GroupBy = FolderGroupGrouping.FirstLetter,
                GroupDescending = true,
            },
            4, BaseTime);
        Assert.Equal(0, letterDesc.Single(i => i.Entry.Name == "123.txt").Bounds.Row);
        Assert.Equal(1, letterDesc.Single(i => i.Entry.Name == "上海.md").Bounds.Row);
        Assert.Equal(2, letterDesc.Single(i => i.Entry.Name == "apple.txt").Bounds.Row);

        // Extension descending reverses bucket order (no-ext -> .txt -> .cs -> Folders)
        var extDesc = FolderGroupRules.LayoutItems(
            [Entry("Makefile"), Entry("notes.txt"), Entry("Dir", isDirectory: true), Entry("App.CS")],
            DefaultConfig() with
            {
                SortBy = FolderGroupSortBy.Name,
                SortDescending = false,
                GroupItems = true,
                GroupBy = FolderGroupGrouping.Extension,
                GroupDescending = true,
            },
            4, BaseTime);
        Assert.Equal(0, extDesc.Single(i => i.Entry.Name == "Makefile").Bounds.Row);
        Assert.Equal(1, extDesc.Single(i => i.Entry.Name == "notes.txt").Bounds.Row);
        Assert.Equal(2, extDesc.Single(i => i.Entry.Name == "App.CS").Bounds.Row);
        Assert.Equal(3, extDesc.Single(i => i.Entry.Name == "Dir").Bounds.Row);
    }

    [Fact]
    public void AllEightFileTypeCategoriesAndAllFourGroupByModesClassifyDeterministically()
    {
        // All 8 FileType categories
        Assert.Equal(FolderFileTypeCategory.Folders, FolderGroupRules.ClassifyFileType(Entry("Projects", isDirectory: true)));
        Assert.Equal(FolderFileTypeCategory.AppsAndShortcuts, FolderGroupRules.ClassifyFileType(Entry("setup.exe")));
        Assert.Equal(FolderFileTypeCategory.AppsAndShortcuts, FolderGroupRules.ClassifyFileType(Entry("run.ps1")));
        Assert.Equal(FolderFileTypeCategory.Images, FolderGroupRules.ClassifyFileType(Entry("photo.webp")));
        Assert.Equal(FolderFileTypeCategory.Images, FolderGroupRules.ClassifyFileType(Entry("shot.heic")));
        Assert.Equal(FolderFileTypeCategory.Documents, FolderGroupRules.ClassifyFileType(Entry("spec.docx")));
        Assert.Equal(FolderFileTypeCategory.Documents, FolderGroupRules.ClassifyFileType(Entry("book.epub")));
        Assert.Equal(FolderFileTypeCategory.AudioAndVideo, FolderGroupRules.ClassifyFileType(Entry("clip.mkv")));
        Assert.Equal(FolderFileTypeCategory.AudioAndVideo, FolderGroupRules.ClassifyFileType(Entry("track.flac")));
        Assert.Equal(FolderFileTypeCategory.Archives, FolderGroupRules.ClassifyFileType(Entry("backup.7z")));
        Assert.Equal(FolderFileTypeCategory.Archives, FolderGroupRules.ClassifyFileType(Entry("disc.iso")));
        Assert.Equal(FolderFileTypeCategory.CodeAndText, FolderGroupRules.ClassifyFileType(Entry("Program.cs")));
        Assert.Equal(FolderFileTypeCategory.CodeAndText, FolderGroupRules.ClassifyFileType(Entry("readme.md")));
        Assert.Equal(FolderFileTypeCategory.Other, FolderGroupRules.ClassifyFileType(Entry("blob.bin")));
        Assert.Equal(FolderFileTypeCategory.Other, FolderGroupRules.ClassifyFileType(Entry("Makefile")));

        // Raster image detection for direct image tiles in folder groups (excludes directories, .svg, .ico, non-images).
        Assert.True(FolderGroupRules.IsRasterImageFileName("photo.jpg"));
        Assert.True(FolderGroupRules.IsRasterImageFileName("SCREENSHOT.PNG"));
        Assert.True(FolderGroupRules.IsRasterImageFileName("anim.webp"));
        Assert.True(FolderGroupRules.IsRasterImageFileName("shot.heic"));
        Assert.False(FolderGroupRules.IsRasterImageFileName("vector.svg"));
        Assert.False(FolderGroupRules.IsRasterImageFileName("app.ico"));
        Assert.False(FolderGroupRules.IsRasterImageFileName("folder.png", isDirectory: true));
        Assert.False(FolderGroupRules.IsRasterImageFileName("report.pdf"));

        // ModifiedDate buckets (BaseTime is Wed 2026-12-23 +08:00)
        Assert.Equal(FolderModifiedDateBucket.Today,
            FolderGroupRules.ClassifyModifiedDate(new DateTimeOffset(2026, 12, 23, 0, 5, 0, TimeSpan.FromHours(8)).ToUniversalTime(), BaseTime));
        Assert.Equal(FolderModifiedDateBucket.Yesterday,
            FolderGroupRules.ClassifyModifiedDate(new DateTimeOffset(2026, 12, 22, 18, 0, 0, TimeSpan.FromHours(8)).ToUniversalTime(), BaseTime));
        Assert.Equal(FolderModifiedDateBucket.ThisWeek,
            FolderGroupRules.ClassifyModifiedDate(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.FromHours(8)).ToUniversalTime(), BaseTime));
        Assert.Equal(FolderModifiedDateBucket.ThisMonth,
            FolderGroupRules.ClassifyModifiedDate(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(8)).ToUniversalTime(), BaseTime));
        Assert.Equal(FolderModifiedDateBucket.Earlier,
            FolderGroupRules.ClassifyModifiedDate(new DateTimeOffset(2026, 11, 30, 23, 0, 0, TimeSpan.FromHours(8)).ToUniversalTime(), BaseTime));

        // Extension grouping: Folders (row 0) -> .cs (row 1) -> .txt (row 2) -> no-extension (row 3)
        var extLayout = FolderGroupRules.LayoutItems(
            [Entry("Makefile"), Entry("notes.txt"), Entry("Dir", isDirectory: true), Entry("App.CS")],
            DefaultConfig() with { SortBy = FolderGroupSortBy.Name, SortDescending = false, GroupItems = true, GroupBy = FolderGroupGrouping.Extension },
            4, BaseTime);
        Assert.Equal(0, extLayout.Single(i => i.Entry.Name == "Dir").Bounds.Row);
        Assert.Equal(1, extLayout.Single(i => i.Entry.Name == "App.CS").Bounds.Row);
        Assert.Equal(2, extLayout.Single(i => i.Entry.Name == "notes.txt").Bounds.Row);
        Assert.Equal(3, extLayout.Single(i => i.Entry.Name == "Makefile").Bounds.Row);

        // FirstLetter grouping: ASCII, Chinese Pinyin, explicit bucket, and '#' last
        Assert.Equal("B", FolderGroupRules.ResolveFirstLetterBucket("北京.txt"));
        Assert.Equal("S", FolderGroupRules.ResolveFirstLetterBucket("上海"));
        Assert.Equal("#", FolderGroupRules.ResolveFirstLetterBucket("2026-report.pdf"));
        var letterLayout = FolderGroupRules.LayoutItems(
            [Entry("123.txt"), Entry("上海.md"), Entry("apple.txt"), Entry("override.txt", firstLetter: "z")],
            DefaultConfig() with { SortBy = FolderGroupSortBy.Name, SortDescending = false, GroupItems = true, GroupBy = FolderGroupGrouping.FirstLetter },
            4, BaseTime);
        Assert.Equal(0, letterLayout.Single(i => i.Entry.Name == "apple.txt").Bounds.Row);
        Assert.Equal(1, letterLayout.Single(i => i.Entry.Name == "上海.md").Bounds.Row);
        Assert.Equal(2, letterLayout.Single(i => i.Entry.Name == "override.txt").Bounds.Row);
        Assert.Equal(3, letterLayout.Single(i => i.Entry.Name == "123.txt").Bounds.Row);
    }

    [Fact]
    public void PathValidationAndDefaultDisplayTitleHandleRootsAndInvalidPaths()
    {
        Assert.Equal("Desktop", FolderGroupRules.DefaultDisplayTitle(@"C:\Users\Admin\Desktop\"));
        Assert.Equal(@"D:\", FolderGroupRules.DefaultDisplayTitle(@"D:\"));
        Assert.Equal(@"D:\Projects", FolderGroupRules.NormalizeFolderPath(@"D:\Projects\"));
        Assert.True(FolderGroupRules.IsValidFolderPath(@"C:\Windows"));
        Assert.True(FolderGroupRules.IsValidFolderPath(@"\\server\share\docs"));
        Assert.False(FolderGroupRules.IsValidFolderPath(""));
        Assert.False(FolderGroupRules.IsValidFolderPath(@"relative\path"));
        Assert.False(FolderGroupRules.IsValidFolderPath(@"\\.\PhysicalDrive0"));
        Assert.False(FolderGroupRules.IsValidFolderPath(@"C:\" + new string('a', FolderGroupRules.MaxFolderPathLength)));
    }

    [Fact]
    public void LayoutEngineSupportsUnlimitedFolderGroupsRenameAndLockedRules()
    {
        var wall = WallDocument.Empty(2, 12) with
        {
            Lanes = [new WallLane { Groups = [new StartGroup { Id = "g1", Title = "Pinned", Members = [Tile("t1")] }] }, new WallLane { Groups = [] }],
        };

        // Add multiple folder groups (no limit, even sharing the same path). Custom Title is rejected.
        var first = Assert.IsType<WallProposal>(Apply(wall,
            new AddFolderGroupAction(wall.Generation, "folder-1", 0, 1, DefaultConfig(@"D:\Work\"))).Proposal).Document;
        Assert.Equal(WallRejection.InvalidAction, Apply(first,
            new AddFolderGroupAction(first.Generation, "folder-bad", 1, 0, DefaultConfig(@"D:\Work"), Title: "Custom")).Rejection);
        var second = Assert.IsType<WallProposal>(Apply(first,
            new AddFolderGroupAction(first.Generation, "folder-2", 1, 0, DefaultConfig(@"D:\Work"), DisplayRows: 2)).Proposal).Document;
        var third = Assert.IsType<WallProposal>(Apply(second,
            new AddFolderGroupAction(second.Generation, "folder-3", 1, 1, DefaultConfig(@"D:\Media"), DisplayRows: 3)).Proposal).Document;

        var f1 = third.Lanes[0].Groups.Single(g => g.Id == "folder-1");
        Assert.Equal(StartGroupKind.Folder, f1.Kind);
        Assert.Equal(4, f1.AutomaticRows);
        Assert.Equal(4, f1.ReservedRows);
        Assert.Equal(@"D:\Work", f1.Folder!.Path);
        Assert.Null(f1.Title);

        // Folder groups cannot be renamed (always use the local folder name).
        Assert.Equal(WallRejection.InvalidAction, Apply(third, new RenameGroupAction(third.Generation, "folder-1", "My Folder")).Rejection);
        var cleared = third;

        // Ordinary members cannot be added into a Folder group; ConfigureAutomaticGroupAction rejects Folder groups.
        Assert.Equal(WallRejection.InvalidAction, Apply(cleared, new AddMemberAction(cleared.Generation, Tile("t2"), "folder-1")).Rejection);
        Assert.Equal(WallRejection.InvalidAction, Apply(cleared, new ConfigureAutomaticGroupAction(cleared.Generation, "folder-1", 3, MediumCount: 0)).Rejection);

        // Under LayoutLocked: adding, removing, moving, or changing DisplayRows are forbidden;
        // changing path/sort/grouping/filters with unchanged DisplayRows and renaming ARE allowed!
        var locked = cleared with { Settings = cleared.Settings with { LayoutLocked = true } };
        var lockedBefore = WallLayoutEngine.Measure(locked, Metrics);

        Assert.Equal("LAYOUT_LOCKED", Apply(locked, new AddFolderGroupAction(locked.Generation, "folder-4", 1, 2, DefaultConfig(@"D:\Other"))).Detail);
        Assert.Equal("LAYOUT_LOCKED", Apply(locked, new RemoveRecentlyUsedGroupAction(locked.Generation, "folder-1")).Detail);
        Assert.Equal("LAYOUT_LOCKED", Apply(locked, new MoveGroupAction(locked.Generation, "folder-1", 1, 2)).Detail);
        Assert.Equal("LAYOUT_LOCKED", Apply(locked, new ConfigureFolderGroupAction(locked.Generation, "folder-1", 5, DefaultConfig(@"D:\Work"))).Detail);

        var reconfigured = Apply(locked, new ConfigureFolderGroupAction(locked.Generation, "folder-1", 4,
            new FolderGroupConfig
            {
                Path = @"D:\Projects",
                SortBy = FolderGroupSortBy.Name,
                SortDescending = false,
                GroupItems = true,
                GroupBy = FolderGroupGrouping.FirstLetter,
                ShowHidden = true,
                HideSubfolders = true,
            }));
        Assert.True(reconfigured.Success, reconfigured.Detail);
        var updatedFolder = reconfigured.Proposal!.Document.Lanes[0].Groups.Single(g => g.Id == "folder-1");
        Assert.Equal(@"D:\Projects", updatedFolder.Folder!.Path);
        Assert.True(updatedFolder.Folder.GroupItems);
        Assert.Equal(FolderGroupGrouping.FirstLetter, updatedFolder.Folder.GroupBy);
        Assert.Equal(lockedBefore.WallWidth, reconfigured.Proposal.Geometry.WallWidth);
        Assert.Equal(lockedBefore.WallHeight, reconfigured.Proposal.Geometry.WallHeight);
        Assert.Equal(
            lockedBefore.Groups.Select(g => (g.GroupId, g.LaneIndex, g.TitleBounds, g.Bounds)),
            reconfigured.Proposal.Geometry.Groups.Select(g => (g.GroupId, g.LaneIndex, g.TitleBounds, g.Bounds)));

        // WallDropPlan.HasChange recognizes Folder config changes.
        var configAction = new ConfigureFolderGroupAction(locked.Generation, "folder-1", 4, updatedFolder.Folder);
        Assert.True(new WallDropPlan(locked, reconfigured, configAction, false).HasChange);

        // Unlocked removal works cleanly.
        var unlocked = reconfigured.Proposal.Document with { Settings = reconfigured.Proposal.Document.Settings with { LayoutLocked = false } };
        var removed = Assert.IsType<WallProposal>(Apply(unlocked, new RemoveRecentlyUsedGroupAction(unlocked.Generation, "folder-1")).Proposal).Document;
        Assert.DoesNotContain(removed.Lanes.SelectMany(l => l.Groups), g => g.Id == "folder-1");
    }

    [Fact]
    public void WallPackageExportSkipsFolderGroupsAndNeverLeaksLocalPaths()
    {
        var wall = WallDocument.Empty(1, 8) with
        {
            Lanes =
            [
                new WallLane
                {
                    Groups =
                    [
                        new StartGroup { Id = "g1", Title = "Apps", Members = [Tile("t1")] },
                        new StartGroup
                        {
                            Id = "folder-1",
                            Title = "Secret Local Folder",
                            Kind = StartGroupKind.Folder,
                            DisplayRows = 4,
                            ReservedRows = 4,
                            Folder = new FolderGroupConfig { Path = @"C:\Users\SecretUser\PrivateDocs" },
                            Members = [],
                        },
                    ],
                },
            ],
        };

        var exported = WallPackageContent.FromSelection(wall, ["t1"]);

        Assert.Single(exported.Groups);
        Assert.Equal("g1", exported.Groups[0].Id);
        Assert.Equal(["g1"], exported.Lanes[0].GroupIds);
        Assert.False(exported.HasRecentlyUsedGroup);
        Assert.False(exported.HasRecentlyAddedGroup);

        var json = Encoding.UTF8.GetString(WallPackageJson.Serialize(exported));
        Assert.DoesNotContain("PrivateDocs", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretUser", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("folder-1", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WallStoreWritesV5EnvelopeForFolderGroupsRoundTripsAndRejectsV4()
    {
        var files = new InMemoryFileStore();
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "folder-group-store-" + Guid.NewGuid().ToString("N")));
        var links = new FakeLinkFileService(files);
        var store = new WallStore(files, links, root);

        var initial = WallDocument.Empty(1, 8);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);

        var added = Assert.IsType<WallProposal>(Apply(initial, new AddFolderGroupAction(
            initial.Generation,
            "folder-desktop",
            0,
            0,
            new FolderGroupConfig
            {
                Path = @"D:\Desktop",
                SortBy = FolderGroupSortBy.Size,
                SortDescending = false,
                GroupItems = true,
                GroupBy = FolderGroupGrouping.ModifiedDate,
                ShowHidden = true,
                HideSubfolders = false,
            },
            DisplayRows: 5)).Proposal).Document;

        var plan = store.PlanEntries(initial, added, []);
        Assert.NotNull(plan.Request);
        var committed = store.Commit(initial, plan.Request!);
        Assert.Equal(WallCommitStatus.Committed, committed.Status);

        // Verify wall.json envelope is v5.
        var manifest = UserDataSnapshotJson.ReadManifest(files.ReadAllBytes(Path.Combine(root, "state.json")));
        var snapshotDir = Path.Combine(root, "Snapshots", manifest.SnapshotId);
        var wallJsonBytes = files.ReadAllBytes(Path.Combine(snapshotDir, "wall.json"));
        using (var parsed = JsonDocument.Parse(wallJsonBytes))
            Assert.Equal(5, parsed.RootElement.GetProperty("schemaVersion").GetInt32());

        // Round-trip through WallStore.Open().
        var reopened = store.Open();
        Assert.Equal(WallOpenStatus.Loaded, reopened.Status);
        var restored = Assert.Single(reopened.Document!.Lanes[0].Groups);
        Assert.Equal("folder-desktop", restored.Id);
        Assert.Equal(StartGroupKind.Folder, restored.Kind);
        Assert.Null(restored.Title);
        Assert.Equal(5, restored.DisplayRows);
        Assert.Equal(5, restored.ReservedRows);
        Assert.NotNull(restored.Folder);
        Assert.Equal(@"D:\Desktop", restored.Folder!.Path);
        Assert.Equal(FolderGroupSortBy.Size, restored.Folder.SortBy);
        Assert.False(restored.Folder.SortDescending);
        Assert.True(restored.Folder.GroupItems);
        Assert.Equal(FolderGroupGrouping.ModifiedDate, restored.Folder.GroupBy);
        Assert.True(restored.Folder.AutoRows);
        Assert.True(restored.Folder.ShowHidden);
        Assert.False(restored.Folder.HideSubfolders);

        // Craft a v4 wall.json containing a Folder group -> UserDataSnapshotJson.Read must reject it!
        var downgradedNode = JsonNode.Parse(wallJsonBytes)!.AsObject();
        downgradedNode["schemaVersion"] = 4;
        var downgradedWallBytes = Encoding.UTF8.GetBytes(downgradedNode.ToJsonString());
        var settingsBytes = files.ReadAllBytes(Path.Combine(snapshotDir, "settings.json"));
        var recycleBytes = files.ReadAllBytes(Path.Combine(snapshotDir, "recycle-bin.json"));
        var wallDigest = new UserDataFileDigest(downgradedWallBytes.LongLength, UserDataSnapshotJson.Hash(downgradedWallBytes));
        var downgradedId = UserDataSnapshotJson.Hash(Encoding.UTF8.GetBytes(
            $"TileWall.Snapshot/1\n{manifest.Generation}\n{manifest.Settings.Sha256}\n{wallDigest.Sha256}\n{manifest.RecycleBin.Sha256}\n"));
        var downgradedManifest = manifest with { SnapshotId = downgradedId, Wall = wallDigest };

        Assert.Throws<UnsupportedSnapshotStructureException>(() =>
            UserDataSnapshotJson.Read(
                downgradedManifest,
                name => name switch
                {
                    "settings.json" => settingsBytes,
                    "wall.json" => downgradedWallBytes,
                    "recycle-bin.json" => recycleBytes,
                    _ => throw new FileNotFoundException(name),
                },
                _ => string.Empty));
    }

    [Fact]
    public void MeasureRequiredRows_HandlesEmptyFlatGroupedAndMaxClamp()
    {
        var flat = new FolderGroupConfig { Path = @"D:\Test", GroupItems = false, AutoRows = true };
        Assert.Equal(1, FolderGroupRules.MeasureRequiredRows([], flat));

        var eight = Enumerable.Range(1, 8).Select(i => Entry($"a{i}.png")).ToList();
        Assert.Equal(1, FolderGroupRules.MeasureRequiredRows(eight, flat));

        var nine = Enumerable.Range(1, 9).Select(i => Entry($"a{i}.png")).ToList();
        Assert.Equal(2, FolderGroupRules.MeasureRequiredRows(nine, flat));

        var seventy = Enumerable.Range(1, 70).Select(i => Entry($"a{i}.png")).ToList();
        Assert.Equal(AutoGroupRules.MaxRows, FolderGroupRules.MeasureRequiredRows(seventy, flat));

        var grouped = new FolderGroupConfig
        {
            Path = @"D:\Test",
            GroupItems = true,
            GroupBy = FolderGroupGrouping.FileType,
            AutoRows = true,
        };
        // 9 images (2 rows) + 1 document (1 row) + 1 archive (1 row) = 4 rows
        var mixed = Enumerable.Range(1, 9).Select(i => Entry($"img{i}.png"))
            .Append(Entry("readme.pdf"))
            .Append(Entry("pack.zip"))
            .ToList();
        Assert.Equal(4, FolderGroupRules.MeasureRequiredRows(mixed, grouped));

        // 10 distinct extensions -> clamped to 8 rows
        var byExt = grouped with { GroupBy = FolderGroupGrouping.Extension };
        var tenExts = Enumerable.Range(1, 10).Select(i => Entry($"f{i}.ext{i}")).ToList();
        Assert.Equal(AutoGroupRules.MaxRows, FolderGroupRules.MeasureRequiredRows(tenExts, byExt));
    }

    [Fact]
    public void FolderGroupConfig_AutoRowsDefaultsTrueAndRoundTripsFalse()
    {
        var config = new FolderGroupConfig { Path = @"D:\Demo" };
        Assert.True(config.AutoRows);

        var wall = WallDocument.Empty(1, 8);
        var added = Assert.IsType<WallProposal>(Apply(wall, new AddFolderGroupAction(
            wall.Generation, "folder-1", 0, 0, config with { AutoRows = false }, DisplayRows: 3)).Proposal).Document;
        var json = WallJson.Serialize(added);
        var loaded = WallJson.Deserialize(json);
        Assert.False(loaded.Lanes[0].Groups[0].Folder!.AutoRows);
    }
}
