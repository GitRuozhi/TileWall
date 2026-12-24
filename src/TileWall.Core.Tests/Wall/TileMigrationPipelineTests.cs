using TileWall.Core.Application;
using TileWall.Core.Entries;
using TileWall.Core.Grid;
using TileWall.Core.Imaging;
using TileWall.Core.Storage;
using TileWall.Core.Tests.Fixtures;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Wall;

public sealed class TileMigrationPipelineTests
{
    private const string LegacyFolder = "shell:ControlPanelFolder";
    private const string LegacyClsid = "::{21EC2020-3AEA-1069-A2DD-08002B30309D}";
    private const string LegacyShellClsid = "shell:::{21EC2020-3AEA-1069-A2DD-08002B30309D}";
    private const string LegacyAllItemsCanonical = "::{26EE0668-A00A-44D7-9371-BEB064C98683}\\0";
    private const string ControlPanelHome = ControlPanelHomeMigration.TargetParsingName;

    [Theory]
    [InlineData(LegacyFolder)]
    [InlineData("  SHELL:CONTROLPANELFOLDER  ")]
    [InlineData(LegacyClsid)]
    [InlineData(LegacyShellClsid)]
    [InlineData(LegacyAllItemsCanonical)]
    public void ControlPanelHomeMigrationMatchesLegacyTargetsAndPreservesTileProperties(string legacyTarget)
    {
        var action = new ControlPanelHomeMigration();
        var customBounds = new GridRect(2, 1, 4, 2);
        var customVisual = new MemberVisual
        {
            Title = "My Control Panel",
            TitleMode = MemberTitleMode.Manual,
            BackgroundMode = MemberBackgroundMode.Color,
            BackgroundColor = "#123456",
            BackgroundTransparency = 25,
        };
        var customImages = new MemberImageSource
        {
            Kind = MemberImageSourceKind.Single,
            Path = @"C:\Icons\cp.png",
        };
        var customDisplay = new MemberImageDisplay
        {
            Mode = ImageDisplayMode.Custom,
            CustomScale = 1.25,
        };
        var entry = new ManagedEntryReference("cp", "Objects/cp/My Control Panel.lnk", ManagedEntryKind.Lnk);
        var tile = new TileMember
        {
            Id = "cp",
            LocalBounds = customBounds,
            Visual = customVisual,
            Images = customImages,
            ImageDisplay = customDisplay,
            ResourceOrigin = MemberResourceOrigin.Local,
            UserClaimed = true,
            TargetInput = legacyTarget,
            Entry = entry,
        };

        Assert.True(action.Matches(tile));

        var result = action.Migrate(tile);

        Assert.NotNull(result);
        var migrated = Assert.IsType<TileMember>(result.Member);
        Assert.Equal(ControlPanelHome, migrated.TargetInput);
        Assert.Equal(customBounds, migrated.LocalBounds);
        Assert.Equal(customVisual, migrated.Visual);
        Assert.Equal(customImages, migrated.Images);
        Assert.Equal(customDisplay, migrated.ImageDisplay);
        Assert.Equal(MemberResourceOrigin.Local, migrated.ResourceOrigin);
        Assert.True(migrated.UserClaimed);
        Assert.Equal(entry, migrated.Entry);

        var shellChange = Assert.IsType<EntryChange.CreateShellLink>(result.EntryChange);
        Assert.Equal("cp", shellChange.MemberId);
        Assert.Equal(ControlPanelHome, shellChange.ParsingName);
        Assert.Equal(LaunchIdentityService.ForShell(ControlPanelHome).Key, shellChange.ExpectedIdentityKey);

        // Strictly idempotent once migrated.
        Assert.False(action.Matches(migrated));
        Assert.Null(action.Migrate(migrated));
    }

    [Fact]
    public void ControlPanelHomeMigrationWithoutManagedEntryUpdatesTargetInputOnly()
    {
        var action = new ControlPanelHomeMigration();
        var tile = new TileMember
        {
            Id = "cp-no-entry",
            LocalBounds = new GridRect(0, 0, 2, 2),
            TargetInput = LegacyFolder,
            Entry = null,
        };

        var result = action.Migrate(tile);

        Assert.NotNull(result);
        Assert.Equal(ControlPanelHome, result.Member.TargetInput);
        Assert.Null(result.EntryChange);
    }

    [Fact]
    public void ControlPanelHomeMigrationMatchesViaManagedShellTargetWhenTargetInputIsNull()
    {
        var action = new ControlPanelHomeMigration();
        var tile = new TileMember
        {
            Id = "cp-lnk-only",
            LocalBounds = new GridRect(0, 0, 2, 2),
            TargetInput = null,
            Entry = new ManagedEntryReference("cp-lnk-only", "Objects/cp-lnk-only/Control Panel.lnk", ManagedEntryKind.Lnk),
        };

        Assert.False(action.Matches(tile));
        Assert.True(action.Matches(tile, _ => LegacyClsid));

        var result = action.Migrate(tile, _ => LegacyClsid);
        Assert.NotNull(result);
        Assert.Equal(ControlPanelHome, result.Member.TargetInput);
        Assert.IsType<EntryChange.CreateShellLink>(result.EntryChange);
    }

    [Theory]
    [InlineData(ControlPanelHome)]
    [InlineData("::{26EE0668-A00A-44D7-9371-BEB064C98683}")]
    [InlineData("shell:MyComputerFolder")]
    [InlineData("shell:RecycleBinFolder")]
    [InlineData("::{26EE0668-A00A-44D7-9371-BEB064C98683}\\0\\::{BB06C0E4-D293-4F75-8A90-CB05B6477EEE}")]
    [InlineData(@"C:\Windows\System32\notepad.exe")]
    [InlineData("https://example.com/")]
    public void NonLegacyTargetsAreUntouched(string target)
    {
        var pipeline = TileMigrationPipeline.Default;
        var tile = new TileMember
        {
            Id = "other",
            LocalBounds = new GridRect(0, 0, 2, 2),
            TargetInput = target,
        };
        var clock = new ClockMember
        {
            Id = "clock",
            LocalBounds = new GridRect(2, 0, 2, 2),
        };
        var doc = WallWithMembers(tile, clock);

        Assert.False(pipeline.RequiresMigration(doc));
        var plan = pipeline.Plan(doc);
        Assert.False(plan.HasChanges);
        Assert.Same(doc, plan.Document);
        Assert.Empty(plan.EntryChanges);
        Assert.Empty(plan.AppliedActionIds);
    }

    [Fact]
    public async Task WallSessionOpenInitialAsyncUpgradesAtomicallyOnceAndIsIdempotentOnReopen()
    {
        var files = new InMemoryFileStore();
        var links = new FakeLinkFileService(files);
        var root = Path.Combine(Path.GetTempPath(), "tile-migration-" + Guid.NewGuid().ToString("N"));
        var store = new WallStore(files, links, root);

        var initial = WallDocument.Empty(1, 8);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);

        var cpTile = new TileMember
        {
            Id = "cp",
            LocalBounds = new GridRect(0, 0, 2, 2),
            Visual = new MemberVisual
            {
                Title = "Control Panel Custom",
                TitleMode = MemberTitleMode.Manual,
                BackgroundMode = MemberBackgroundMode.Color,
                BackgroundColor = "#224466",
            },
            TargetInput = LegacyFolder,
        };
        var otherTile = new TileMember
        {
            Id = "other",
            LocalBounds = new GridRect(2, 0, 2, 2),
            Visual = new MemberVisual { Title = "Docs", TitleMode = MemberTitleMode.Manual },
            TargetInput = "https://example.com/",
        };
        var recycledCp = new TileMember
        {
            Id = "recycled-cp",
            LocalBounds = new GridRect(0, 0, 2, 2),
            Visual = new MemberVisual { Title = "Old CP", TitleMode = MemberTitleMode.Manual },
            TargetInput = LegacyClsid,
        };
        var seededDoc = WallWithMembers(cpTile, otherTile) with
        {
            Generation = 1,
            InactiveMembers = [recycledCp],
        };
        var seedPlan = store.PlanEntries(initial, seededDoc,
        [
            new EntryChange.CreateShellLink("cp", LegacyFolder, LaunchIdentityService.ForShell(LegacyFolder).Key),
            new EntryChange.CreateUrl("other", "https://example.com/"),
            new EntryChange.CreateShellLink("recycled-cp", LegacyClsid, LaunchIdentityService.ForShell(LegacyClsid).Key),
        ]);
        Assert.NotNull(seedPlan.Request);
        var seedCommit = store.Commit(initial, seedPlan.Request);
        Assert.Equal(WallCommitStatus.Committed, seedCommit.Status);
        Assert.Equal(1, seedCommit.CommittedDocument!.Generation);

        // First open: upgrades both active and inactive Control Panel tiles in a single atomic commit.
        var session1 = new WallSession(root, files, links);
        var executor = new InlineWallStorageExecutor();
        session1.ConfigureAsyncExecution(executor, action => { action(); return Task.CompletedTask; });

        var open1 = await session1.OpenInitialAsync(1, 8);
        Assert.Equal(WallOpenStatus.Loaded, open1.Status);
        Assert.True(open1.WasUpgraded);
        Assert.Equal(2, session1.Current.Generation);

        var upgradedCp = Assert.IsType<TileMember>(session1.Current.EnumerateAllMembers().Single(m => m.Id == "cp"));
        Assert.Equal(ControlPanelHome, upgradedCp.TargetInput);
        Assert.Equal(new GridRect(0, 0, 2, 2), upgradedCp.LocalBounds);
        Assert.Equal("Control Panel Custom", upgradedCp.Visual.Title);
        Assert.Equal("#224466", upgradedCp.Visual.BackgroundColor);
        Assert.NotNull(upgradedCp.Entry);
        var cpLnkPath = Path.GetFullPath(Path.Combine(root, upgradedCp.Entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Equal(ControlPanelHome, links.StateOf(cpLnkPath).ShellParsingName);

        var untouchedOther = Assert.IsType<TileMember>(session1.Current.EnumerateAllMembers().Single(m => m.Id == "other"));
        Assert.Equal("https://example.com/", untouchedOther.TargetInput);
        Assert.Equal("Docs", untouchedOther.Visual.Title);

        // Verify recycled Control Panel tile was also upgraded in storage.
        var fullStored = store.Open().Document!;
        var upgradedRecycled = Assert.IsType<TileMember>(Assert.Single(fullStored.InactiveMembers));
        Assert.Equal(ControlPanelHome, upgradedRecycled.TargetInput);
        var recycledLnkPath = Path.GetFullPath(Path.Combine(root, upgradedRecycled.Entry!.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Equal(ControlPanelHome, links.StateOf(recycledLnkPath).ShellParsingName);

        // Second open: strictly idempotent, no write, generation unchanged.
        var stateBytesBeforeReopen = files.ReadAllBytes(Path.Combine(root, "state.json"));
        var session2 = new WallSession(root, files, links);
        session2.ConfigureAsyncExecution(executor, action => { action(); return Task.CompletedTask; });

        var open2 = await session2.OpenInitialAsync(1, 8);
        Assert.Equal(WallOpenStatus.Loaded, open2.Status);
        Assert.False(open2.WasUpgraded);
        Assert.Equal(2, session2.Current.Generation);
        Assert.Equal(stateBytesBeforeReopen, files.ReadAllBytes(Path.Combine(root, "state.json")));
    }

    [Fact]
    public async Task WallSessionMigrationFailureRollsBackCleanlyAndSubsequentOpenSucceeds()
    {
        var files = new InMemoryFileStore();
        var links = new FakeLinkFileService(files);
        var root = Path.Combine(Path.GetTempPath(), "tile-migration-rollback-" + Guid.NewGuid().ToString("N"));
        var store = new WallStore(files, links, root);

        var initial = WallDocument.Empty(1, 8);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);

        var cpTile = new TileMember
        {
            Id = "cp",
            LocalBounds = new GridRect(0, 0, 2, 2),
            Visual = new MemberVisual { Title = "Control Panel", TitleMode = MemberTitleMode.Manual },
            TargetInput = LegacyFolder,
        };
        var seededDoc = WallWithMembers(cpTile) with { Generation = 1 };
        var seedPlan = store.PlanEntries(initial, seededDoc,
            [new EntryChange.CreateShellLink("cp", LegacyFolder, LaunchIdentityService.ForShell(LegacyFolder).Key)]);
        var seedCommit = store.Commit(initial, seedPlan.Request!);
        Assert.Equal(WallCommitStatus.Committed, seedCommit.Status);

        var originalStateBytes = files.ReadAllBytes(Path.Combine(root, "state.json"));
        var cpEntryPath = Path.GetFullPath(Path.Combine(root,
            seedCommit.CommittedDocument!.EnumerateAllMembers().Single().Entry!.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var originalLnkBytes = files.ReadAllBytes(cpEntryPath);

        // Inject link creation failure during migration commit.
        links.Fault = LnkFaultPoint.BeforeCreate;
        var executor = new InlineWallStorageExecutor();
        var failingSession = new WallSession(root, files, links);
        failingSession.ConfigureAsyncExecution(executor, action => { action(); return Task.CompletedTask; });

        var failed = await failingSession.OpenInitialAsync(1, 8);
        Assert.Equal(WallOpenStatus.OpenFailed, failed.Status);
        Assert.Equal(originalStateBytes, files.ReadAllBytes(Path.Combine(root, "state.json")));
        Assert.Equal(originalLnkBytes, files.ReadAllBytes(cpEntryPath));

        // Subsequent open succeeds and completes the migration.
        var recoveredSession = new WallSession(root, files, links);
        recoveredSession.ConfigureAsyncExecution(executor, action => { action(); return Task.CompletedTask; });

        var opened = await recoveredSession.OpenInitialAsync(1, 8);
        Assert.Equal(WallOpenStatus.Loaded, opened.Status);
        Assert.True(opened.WasUpgraded);
        Assert.Equal(2, recoveredSession.Current.Generation);
        Assert.Equal(ControlPanelHome, links.StateOf(cpEntryPath).ShellParsingName);
    }

    private static WallDocument WallWithMembers(params WallMember[] members) => new()
    {
        Columns = 1,
        Rows = 8,
        Lanes =
        [
            new WallLane
            {
                Groups =
                [
                    new StartGroup
                    {
                        Id = "g1",
                        Title = "System",
                        Members = members,
                    },
                ],
            },
        ],
    };

    private sealed class InlineWallStorageExecutor : IWallStorageExecutor
    {
        public Task<T> ExecuteAsync<T>(Func<T> work) => Task.FromResult(work());
        public Task ShutdownAsync() => Task.CompletedTask;
    }
}
