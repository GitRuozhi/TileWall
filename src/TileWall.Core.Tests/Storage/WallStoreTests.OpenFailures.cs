using System.Text;
using TileWall.Core.Storage;
using TileWall.Core.Tests.Fixtures;
using Xunit;

namespace TileWall.Core.Tests.Storage;

public sealed partial class WallStoreTests
{
    [Fact]
    public void UnattributedFilesReportReasonAndSurviveRepeatedOpen()
    {
        var (store, files, _, root) = Harness();
        files.WriteAllBytes(Path.Combine(root, "unrecognized.bin"), [1, 2, 3]);
        var before = files.SnapshotFiles();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = store.Open();
            Assert.Equal(WallOpenBlockReason.UnattributedFiles, result.BlockReason);
            Assert.Null(result.Document);
            AssertSameFileBytes(before, files.SnapshotFiles());
        }
    }

    [Fact]
    public void EmptyTaskbarRecoveryLocksAllowFreshWallInitialization()
    {
        var (store, files, _, root) = Harness();
        var runtime = Path.Combine(root, "Runtime");
        var firstLock = Path.Combine(runtime, "Taskbar-2", "taskbar-recovery.lock");
        var secondLock = Path.Combine(runtime, "Taskbar-12", "taskbar-recovery.lock");
        files.CreateDirectory(runtime);
        files.CreateDirectory(Path.GetDirectoryName(firstLock)!);
        files.CreateDirectory(Path.GetDirectoryName(secondLock)!);
        files.CreateDirectory(Path.Combine(runtime, "Taskbar-3"));
        files.WriteAllBytes(firstLock, []);
        files.WriteAllBytes(secondLock, []);

        Assert.Equal(WallOpenStatus.Fresh, store.Open().Status);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(Wall()).Status);
        Assert.Equal(WallOpenStatus.Loaded, store.Open().Status);
        Assert.Empty(files.ReadAllBytes(firstLock));
        Assert.Empty(files.ReadAllBytes(secondLock));
    }

    [Theory]
    [InlineData("Taskbar-2/taskbar-recovery.json")]
    [InlineData("Taskbar-2/taskbar-recovery.lock", true)]
    [InlineData("Taskbar-2/unknown/taskbar-recovery.lock")]
    [InlineData("Taskbar-02/taskbar-recovery.lock")]
    [InlineData("unrecognized.bin")]
    public void OtherTaskbarRuntimeResidueBlocksInitialization(string relativePath, bool nonempty = false)
    {
        var (store, files, _, root) = Harness();
        var runtime = Path.Combine(root, "Runtime");
        var lockPath = Path.Combine(runtime, "Taskbar-2", "taskbar-recovery.lock");
        files.CreateDirectory(runtime);
        files.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        files.WriteAllBytes(lockPath, []);
        var residue = Path.Combine(runtime, relativePath.Replace('/', Path.DirectorySeparatorChar));
        files.CreateDirectory(Path.GetDirectoryName(residue)!);
        files.WriteAllBytes(residue, nonempty ? [1] : []);
        var before = files.SnapshotFiles();

        Assert.Equal(WallOpenBlockReason.UnattributedFiles, store.Open().BlockReason);
        Assert.Equal(WallOpenStatus.RecoveryBlocked, store.InitializeFresh(Wall()).Status);
        AssertSameFileBytes(before, files.SnapshotFiles());
    }

    [Fact]
    public void ReparseTaskbarRecoveryLockBlocksInitialization()
    {
        var (store, files, _, root) = Harness();
        var runtime = Path.Combine(root, "Runtime");
        var lockPath = Path.Combine(runtime, "Taskbar-2", "taskbar-recovery.lock");
        files.CreateDirectory(runtime);
        files.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        files.WriteAllBytes(lockPath, []);
        files.ReparsePaths.Add(lockPath);

        Assert.Equal(WallOpenBlockReason.UnsafePath, store.Open().BlockReason);
        Assert.Equal(WallOpenStatus.RecoveryBlocked, store.InitializeFresh(Wall()).Status);
        Assert.False(files.Exists(Path.Combine(root, "state.json")));
    }

    private static void EnsureDirectories(InMemoryFileStore files, string root, string directory)
    {
        var current = directory;
        var chain = new Stack<string>();
        while (!string.IsNullOrEmpty(current) && !string.Equals(current, root, StringComparison.Ordinal))
        {
            chain.Push(current);
            current = Path.GetDirectoryName(current);
        }
        while (chain.Count > 0) files.CreateDirectory(chain.Pop());
    }

    [Fact]
    public void StagedStartInterceptionDllAllowsFreshWallInitialization()
    {
        var (store, files, _, root) = Harness();
        var runtime = Path.Combine(root, "Runtime");
        var stagedDll = Path.Combine(runtime, "StartInterception", "0123456789abcdef", "TileWall.StartInterception.dll");
        var emptyHashDir = Path.Combine(runtime, "StartInterception", "fedcba9876543210");
        EnsureDirectories(files, root, Path.GetDirectoryName(stagedDll)!);
        EnsureDirectories(files, root, emptyHashDir);
        files.WriteAllBytes(stagedDll, [0x4D, 0x5A]);

        Assert.Equal(WallOpenStatus.Fresh, store.Open().Status);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(Wall()).Status);
        Assert.Equal(WallOpenStatus.Loaded, store.Open().Status);
    }

    [Theory]
    [InlineData("StartInterception/TileWall.StartInterception.dll")]
    [InlineData("StartInterception/0123456789ABCDEF/TileWall.StartInterception.dll")]
    [InlineData("StartInterception/not-a-hash/TileWall.StartInterception.dll")]
    [InlineData("StartInterception/0123456789abcdef/other.dll")]
    [InlineData("StartInterception/0123456789abcdef/nested/TileWall.StartInterception.dll")]
    public void InvalidStartInterceptionRuntimeResidueBlocksInitialization(string relativePath)
    {
        var (store, files, _, root) = Harness();
        var runtime = Path.Combine(root, "Runtime");
        var residue = Path.Combine(runtime, relativePath.Replace('/', Path.DirectorySeparatorChar));
        EnsureDirectories(files, root, Path.GetDirectoryName(residue)!);
        files.WriteAllBytes(residue, [0x4D, 0x5A]);
        var before = files.SnapshotFiles();

        Assert.Equal(WallOpenBlockReason.UnattributedFiles, store.Open().BlockReason);
        Assert.Equal(WallOpenStatus.RecoveryBlocked, store.InitializeFresh(Wall()).Status);
        AssertSameFileBytes(before, files.SnapshotFiles());
    }

    [Fact]
    public void ReparseStagedStartInterceptionBlocksInitialization()
    {
        var (store, files, _, root) = Harness();
        var stagedDll = Path.Combine(root, "Runtime", "StartInterception", "0123456789abcdef", "TileWall.StartInterception.dll");
        EnsureDirectories(files, root, Path.GetDirectoryName(stagedDll)!);
        files.WriteAllBytes(stagedDll, [0x4D, 0x5A]);
        files.ReparsePaths.Add(stagedDll);

        Assert.Equal(WallOpenBlockReason.UnsafePath, store.Open().BlockReason);
        Assert.Equal(WallOpenStatus.RecoveryBlocked, store.InitializeFresh(Wall()).Status);
        Assert.False(files.Exists(Path.Combine(root, "state.json")));
    }

    [Fact]
    public void InvalidSnapshotReportsStructuredReasonAndPreservesFiles()
    {
        var (store, files, _, root) = Harness();
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(Wall()).Status);
        var manifest = UserDataSnapshotJson.ReadManifest(files.ReadAllBytes(Path.Combine(root, "state.json")));
        files.WriteAllBytes(Path.Combine(root, "Snapshots", manifest.SnapshotId, "wall.json"), Encoding.UTF8.GetBytes("{}"));
        var before = files.SnapshotFiles();

        var result = store.Open();

        Assert.Equal(WallOpenStatus.CorruptBlocked, result.Status);
        Assert.Equal(WallOpenBlockReason.InvalidSnapshot, result.BlockReason);
        Assert.Null(result.Document);
        AssertSameFileBytes(before, files.SnapshotFiles());
    }

    [Fact]
    public void MissingEntryReportsReferencedAssetsWithoutLoadingPartialWall()
    {
        var (store, files, _, root) = Harness();
        var initial = Wall();
        store.InitializeFresh(initial);
        var committed = store.Commit(initial, Plan(store, initial, Wall(Tile("a", "A")) with { Generation = 1 },
            new EntryChange.CreateUrl("a", "https://example.com")));
        files.Delete(EntryPath(root, committed.CommittedDocument!.EnumerateAllMembers().Single().Entry!));
        var before = files.SnapshotFiles();

        var result = store.Open();

        Assert.Equal(WallOpenBlockReason.ReferencedAssets, result.BlockReason);
        Assert.Null(result.Document);
        AssertSameFileBytes(before, files.SnapshotFiles());
    }

    [Fact]
    public void DataFolderEntryValidatesRootAgainAndNeverReturnsAReparseTarget()
    {
        var (store, files, _, root) = Harness();
        Assert.Throws<DirectoryNotFoundException>(() => store.ValidatedDataRoot());
        files.CreateDirectory(root);
        Assert.Equal(root, store.ValidatedDataRoot());
        files.ReparsePaths.Add(root);

        Assert.Throws<IOException>(() => store.ValidatedDataRoot());
        var result = store.Open();
        Assert.Equal(WallOpenBlockReason.UnsafePath, result.BlockReason);
        Assert.Null(result.Document);
    }
}
