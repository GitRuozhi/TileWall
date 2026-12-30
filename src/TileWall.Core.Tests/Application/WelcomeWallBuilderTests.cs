using TileWall.Core.Application;
using TileWall.Core.Entries;
using TileWall.Core.Grid;
using TileWall.Core.Imaging;
using TileWall.Core.Storage;
using TileWall.Core.Tests.Fixtures;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Application;

public sealed class WelcomeWallBuilderTests
{
    private const string Terminal = "shell:AppsFolder\\Microsoft.WindowsTerminal_8wekyb3d8bbwe!App";
    private const string Weather = "shell:AppsFolder\\Microsoft.BingWeather_8wekyb3d8bbwe!App";
    private static readonly WelcomeWallText Text = new(
        WelcomeWallBuilder.NativeTargetKeys
            .Concat(["Settings", WelcomeWallBuilder.TerminalKey, WelcomeWallBuilder.WeatherKey,
                "GroupWindows", "GroupInternet", "GroupSearch", "GroupToday", "PuzzleAlbum"])
            .ToDictionary(key => key, key => key switch
            {
                WelcomeWallBuilder.TerminalKey => "Windows Terminal",
                WelcomeWallBuilder.WeatherKey => "Weather",
                "GroupWindows" => "Windows",
                "GroupInternet" => "Internet",
                "GroupSearch" => "Search",
                "GroupToday" => "Today",
                "PuzzleAlbum" => "Puzzle Album",
                _ => key,
            }, StringComparer.Ordinal));
    private static readonly WelcomeWallTargets Targets = new(WelcomeWallBuilder.NativeTargetKeys.ToDictionary(key => key,
        key => key is "ThisPC" or "RecycleBin" or "Store" or "Edge"
            ? new WelcomeWallTarget("shell:" + key, LaunchIdentityService.ForShell("shell:" + key).Key)
            : new WelcomeWallTarget(Path.GetFullPath(key)), StringComparer.Ordinal));
    private static readonly string Gallery = Path.GetFullPath("WelcomeWall/Seasons/content-set");
    private static readonly string DataRoot = Path.GetFullPath("WelcomeWall/UserData");
    private static string EntryPath(string root, WallMember member) =>
        Path.Combine(root, member.Entry!.RelativePath.Replace('/', Path.DirectorySeparatorChar));
    private static WallViewportBudget Budget(int columns = 2, int rows = 11)
    {
        var metrics = new WallMetrics();
        return new(metrics.WallWidth(columns), metrics.WallHeight(rows), columns, rows, false);
    }

    [Theory]
    [InlineData(2, 11)]
    [InlineData(1, 18)]
    public void CompleteContentUsesOrdinaryLayoutAndNewIdsWithoutChangingSettings(int columns, int rows)
    {
        var settings = new WallSettings { LanguageMode = WallLanguageMode.English, RunAtLogin = true,
            StayVisibleOnFocusLoss = true, WindowedColumns = 1, WindowedRows = 8, HotKey = "Ctrl+F8" };
        var before = WallDocument.Empty(1, 8) with { Generation = 9, Settings = settings };
        var prepared = WelcomeWallBuilder.Prepare(before, Targets, Text, DataRoot, Gallery, Budget(columns, rows));
        var proposal = Assert.IsType<WallProposal>(prepared.Layout.Proposal);
        Assert.Equal(10, proposal.Document.Generation);
        Assert.Equal(settings with { RecentlyAddedGroupInitialized = true }, proposal.Document.Settings);
        Assert.Empty(WallLayoutEngine.ValidateGeometry(proposal.Document));
        Assert.True(WallViewportPolicy.Validate(proposal, Budget(columns, rows)).Success);
        Assert.Equal(columns, proposal.Document.Columns);
        Assert.Equal(5, proposal.Document.Lanes.Sum(lane => lane.Groups.Count));
        Assert.Equal(15, proposal.Document.EnumerateAllMembers().Count());
        var searchGroup = Assert.Single(proposal.Document.Lanes.SelectMany(lane => lane.Groups), group => group.Title == "Search");
        var search = Assert.IsType<SearchMember>(Assert.Single(searchGroup.Members));
        Assert.Equal(new GridRect(0, 0, 8, 1), search.LocalBounds);
        Assert.Single(proposal.Document.EnumerateAllMembers().OfType<ClockMember>());
        Assert.Single(proposal.Document.EnumerateAllMembers().OfType<CalendarMember>());
        Assert.All(proposal.Document.EnumerateAllMembers(), member => Assert.Equal(ImageRotationInterval.Seconds5, member.RotationInterval));
        var puzzle = Assert.Single(proposal.Document.EnumerateAllMembers().OfType<PuzzleMember>());
        Assert.Equal(Gallery, puzzle.Images.Path);
        Assert.Equal(MemberImageSourceKind.Folder, puzzle.Images.Kind);
        Assert.Equal(ImageRotationInterval.Seconds5, puzzle.RotationInterval);
        Assert.Equal(5, puzzle.Partitions.Count);
        Assert.Equal(new GridRect(0, 3, 4, 3), puzzle.LocalBounds);
        Assert.Equal(DataRoot, puzzle.TargetInput);
        Assert.Equal(ImageDisplayMode.Fill, puzzle.ImageDisplay.Mode);
        Assert.Contains(new EntryChange.CreateLink(puzzle.Id, DataRoot), prepared.EntryChanges);
        Assert.Equal(12, prepared.EntryChanges.Count);
        var again = WelcomeWallBuilder.Prepare(before, Targets, Text, DataRoot, Gallery, Budget(columns, rows));
        Assert.Empty(proposal.Document.EnumerateAllMembers().Select(member => member.Id)
            .Intersect(again.Layout.Proposal!.Document.EnumerateAllMembers().Select(member => member.Id), StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(2, 7)]
    [InlineData(1, 14)]
    public void InsufficientCapacityDoesNotReturnPartialContentOrEntryRemovals(int columns, int rows)
    {
        var before = WallDocument.Empty(1, 8) with
        {
            RecycleBinEnabled = true,
            InactiveMembers = [new TileMember { Id = "retained", LocalBounds = new(0, 0, 1, 1),
                Entry = new("retained", "Objects/retained/entry.url", ManagedEntryKind.Url) }],
        };
        var prepared = WelcomeWallBuilder.Prepare(before, Targets, Text, DataRoot, Gallery, Budget(columns, rows));
        Assert.Null(prepared.Layout.Proposal);
        Assert.Empty(prepared.EntryChanges);
        Assert.Equal("retained", Assert.Single(before.InactiveMembers).Id);
        Assert.Equal(0, before.Generation);
    }

    [Fact]
    public void ExpansionRetainsItsOrdinaryEmptyTailWithoutChangingTheRequestedSetting()
    {
        var before = WallDocument.Empty(1, 8) with { Settings = new() { ExpandColumns = true } };
        var prepared = WelcomeWallBuilder.Prepare(before, Targets, Text, DataRoot, Gallery, Budget(64, 11));
        var proposal = Assert.IsType<WallProposal>(prepared.Layout.Proposal);
        Assert.True(proposal.Document.Settings.ExpandColumns);
        Assert.Equal(before.Settings with { RecentlyAddedGroupInitialized = true }, proposal.Document.Settings);
        Assert.Equal(3, proposal.Document.Columns);
        Assert.Empty(proposal.Document.Lanes[^1].Groups);
        Assert.Empty(WallLayoutEngine.ValidateGeometry(proposal.Document));
    }

    [Fact]
    public void InitializationDropsOldEmptyRowsWhilePreservingSavedWindowPreferences()
    {
        var settings = new WallSettings { WindowedRows = 19, WindowedColumns = 2,
            WindowedViewportWidthDip = 1200, ManualWindowedViewportWidthDip = 1100 };
        var before = WallDocument.Empty(2, 19) with { Generation = 4, Settings = settings };
        var prepared = WelcomeWallBuilder.Prepare(before, Targets, Text, DataRoot, Gallery, Budget(2, 19));
        var proposal = Assert.IsType<WallProposal>(prepared.Layout.Proposal);
        Assert.Equal(11, proposal.Document.Rows);
        Assert.Equal(15, proposal.Document.EnumerateAllMembers().Count());
        Assert.IsType<SearchMember>(Assert.Single(proposal.Document.Lanes[0].Groups[^1].Members));
        Assert.Equal(settings with { RecentlyAddedGroupInitialized = true }, proposal.Document.Settings);
        Assert.Equal(19, proposal.Document.Settings.WindowedRows);
        Assert.Empty(WallLayoutEngine.ValidateGeometry(proposal.Document));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void DefaultGeometryUsesFiveGroupsAndIncludesOptionalTerminalAndWeather(bool terminalRegistered, bool weatherRegistered)
    {
        var terminalIdentity = LaunchIdentityService.ForShell(Terminal).Key;
        var weatherIdentity = LaunchIdentityService.ForShell(Weather).Key;
        var entries = new Dictionary<string, WelcomeWallTarget>(Targets.Items, StringComparer.Ordinal);
        if (terminalRegistered) entries.Add(WelcomeWallBuilder.TerminalKey, new(Terminal, terminalIdentity));
        if (weatherRegistered) entries.Add(WelcomeWallBuilder.WeatherKey, new(Weather, weatherIdentity));

        var prepared = WelcomeWallBuilder.Prepare(WallDocument.Empty(2, 19), new(entries), Text, DataRoot, Gallery, Budget());
        var document = Assert.IsType<WallProposal>(prepared.Layout.Proposal).Document;
        Assert.Equal(new[] { null, "Windows", "Internet", "Search" }, document.Lanes[0].Groups.Select(group => group.Title));
        Assert.Equal(new[] { "Today" }, document.Lanes[1].Groups.Select(group => group.Title));

        var added = document.Lanes[0].Groups[0];
        Assert.Equal(StartGroupKind.RecentlyAdded, added.Kind);
        Assert.Equal(1, added.ReservedRows);
        Assert.Empty(added.Members);

        var windows = document.Lanes[0].Groups[1];
        Assert.Equal(terminalRegistered ? 6 : 5, windows.Members.Count);
        if (terminalRegistered)
        {
            var terminal = Assert.Single(windows.Members, m => m.TargetInput == Terminal);
            Assert.Equal(new GridRect(5, 0, 1, 1), terminal.LocalBounds);
            Assert.Contains(new EntryChange.CreateShellLink(terminal.Id, Terminal, terminalIdentity), prepared.EntryChanges);
        }

        var internet = document.Lanes[0].Groups[2];
        Assert.Equal(6, internet.Members.Count);
        Assert.Equal(new[] { "Bilibili", "YouTube", "GitHub", "Steam" },
            internet.Members.Where(m => m.LocalBounds.Width == 1).Select(m => m.Visual.Title));

        var search = Assert.IsType<SearchMember>(Assert.Single(document.Lanes[0].Groups[3].Members));
        Assert.Equal(new GridRect(0, 0, 8, 1), search.LocalBounds);
        Assert.DoesNotContain(prepared.EntryChanges, change => change.MemberId == search.Id);

        var today = document.Lanes[1].Groups[0];
        Assert.Equal(weatherRegistered ? 4 : 3, today.Members.Count);
        var clock = Assert.Single(today.Members.OfType<ClockMember>());
        Assert.Equal(new GridRect(4, 0, 4, 2), clock.LocalBounds);
        var calendar = Assert.Single(today.Members.OfType<CalendarMember>());
        Assert.Equal(new GridRect(4, 2, 4, 4), calendar.LocalBounds);
        var puzzle = Assert.Single(today.Members.OfType<PuzzleMember>());
        Assert.Equal(new GridRect(0, 3, 4, 3), puzzle.LocalBounds);
        Assert.Equal(5, puzzle.Partitions.Count);
        if (weatherRegistered)
        {
            var weather = Assert.Single(today.Members, m => m.TargetInput == Weather);
            Assert.Equal(new GridRect(0, 0, 4, 2), weather.LocalBounds);
            Assert.Contains(new EntryChange.CreateShellLink(weather.Id, Weather, weatherIdentity), prepared.EntryChanges);
        }
        else
        {
            Assert.DoesNotContain(today.Members, m => m.LocalBounds.Column == 0 && m.LocalBounds.Row == 0);
        }

        var expectedShellLinks = 4 + (terminalRegistered ? 1 : 0) + (weatherRegistered ? 1 : 0);
        Assert.Equal(expectedShellLinks, prepared.EntryChanges.OfType<EntryChange.CreateShellLink>().Count());
    }

    [Fact]
    public void LocalizedGroupTitlesAreAppliedFromWelcomeWallText()
    {
        var localized = new Dictionary<string, string>(Text.Items, StringComparer.Ordinal)
        {
            ["GroupInternet"] = "网络",
            ["GroupSearch"] = "筛选",
            ["GroupToday"] = "今日",
            ["PuzzleAlbum"] = "四季相册",
        };
        var prepared = WelcomeWallBuilder.Prepare(WallDocument.Empty(2, 11), Targets, new(localized), DataRoot, Gallery, Budget());
        var doc = Assert.IsType<WallProposal>(prepared.Layout.Proposal).Document;
        Assert.Equal(new[] { null, "Windows", "网络", "筛选" }, doc.Lanes[0].Groups.Select(g => g.Title));
        Assert.Equal(new[] { "今日" }, doc.Lanes[1].Groups.Select(g => g.Title));
        var puzzle = Assert.Single(doc.EnumerateAllMembers().OfType<PuzzleMember>());
        Assert.Equal("四季相册", puzzle.Visual.Title);
    }

    [Fact]
    public void InvalidGallerySourceIsRejectedBeforeReturningEntryRemovals()
    {
        var before = WallDocument.Empty(1, 8) with
        {
            RecycleBinEnabled = true,
            InactiveMembers = [new TileMember { Id = "old", LocalBounds = new(0, 0, 1, 1),
                Entry = new("old", "Objects/old/entry.url", ManagedEntryKind.Url) }],
        };
        var prepared = WelcomeWallBuilder.Prepare(before, Targets, Text, DataRoot, "relative-gallery", Budget());
        Assert.Null(prepared.Layout.Proposal);
        Assert.Empty(prepared.EntryChanges);
        Assert.Equal("old", Assert.Single(before.InactiveMembers).Id);
    }

    private static (WallStore Store, InMemoryFileStore Files, string Root, WallDocument Before, string ExternalImage)
        ExistingWall()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "welcome-replace-" + Guid.NewGuid().ToString("N")));
        var files = new InMemoryFileStore();
        var store = new WallStore(files, new FakeLinkFileService(files), root);
        var empty = WallDocument.Empty(1, 8);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(empty).Status);
        var oldMedia = PreparedMediaAsset.FromVerifiedImage(new byte[] { 1, 2, 3 }, ".png");
        var external = Path.Combine(root + "-external", "background.png");
        files.WriteAllBytes(external, [1, 2, 3]);
        var original = empty with
        {
            Generation = 1,
            Settings = new() { BackgroundMode = WallBackgroundMode.Custom, BackgroundMedia = oldMedia.Reference,
                BackgroundImagePath = external, LanguageMode = WallLanguageMode.English, ReplaceStartMenu = true,
                RunAtLogin = true, StayVisibleOnFocusLoss = true },
            Lanes = [new WallLane { Groups = [new StartGroup { Id = "old-group", Members =
                [new TileMember { Id = "active", LocalBounds = new(0, 0, 2, 2) }] }] }],
            RecycleBinEnabled = true,
            InactiveMembers = [new TileMember { Id = "retained", LocalBounds = new(0, 0, 2, 2),
                Images = new() { Kind = MemberImageSourceKind.Single, Media = oldMedia.Reference } }],
        };
        var result = store.Commit(empty, new(0, original,
            [new EntryChange.CreateUrl("active", "https://old.example/"),
                new EntryChange.CreateUrl("retained", "https://retained.example/")], [oldMedia]));
        Assert.Equal(WallCommitStatus.Committed, result.Status);
        return (store, files, root, result.CommittedDocument!, external);
    }

    [Fact]
    public void JointReplacementRemovesActiveAndRetainedEntriesButKeepsSettingsBackgroundAndExternalOriginal()
    {
        var (store, files, root, before, external) = ExistingWall();
        var oldEntries = before.EnumerateAllMembers().Select(member => EntryPath(root, member)).ToArray();
        var prepared = WelcomeWallBuilder.Prepare(before, Targets, Text, root, Gallery, Budget());
        Assert.Equal(new[] { "active", "retained" }, prepared.EntryChanges.OfType<EntryChange.Remove>().Select(change => change.MemberId));
        var proposal = Assert.IsType<WallProposal>(prepared.Layout.Proposal);
        var result = store.Commit(before, new(before.Generation, proposal.Document, prepared.EntryChanges));
        Assert.Equal(WallCommitStatus.Committed, result.Status);
        var current = result.CommittedDocument!;
        Assert.Equal(before.Settings with { RecentlyAddedGroupInitialized = true }, current.Settings);
        Assert.Empty(current.InactiveMembers);
        Assert.Equal(15, current.EnumerateAllMembers().Count());
        var puzzle = Assert.Single(current.EnumerateAllMembers().OfType<PuzzleMember>());
        Assert.Equal(root, puzzle.TargetInput);
        Assert.Equal(ManagedEntryKind.Lnk, puzzle.Entry!.Kind);
        Assert.All(current.EnumerateAllMembers().OfType<TileMember>(), member => Assert.NotNull(member.Entry));
        Assert.All(oldEntries, path => Assert.False(files.Exists(path)));
        Assert.Equal(new byte[] { 1, 2, 3 }, files.ReadAllBytes(external));
        Assert.True(files.Exists(store.ManagedMediaPath(before.Settings.BackgroundMedia!)));
        var reopened = store.Open();
        Assert.Equal(WallOpenStatus.Loaded, reopened.Status);
        Assert.Equal(current.Generation, reopened.Document!.Generation);
        Assert.Equal(current.Settings, reopened.Document.Settings);
        Assert.Empty(reopened.Document.InactiveMembers);
    }

    [Theory]
    [InlineData(EntryFaultPoint.BeforeEntrySwap, false)]
    [InlineData(EntryFaultPoint.BeforeEntryBackup, false)]
    [InlineData(EntryFaultPoint.None, true)]
    public void RejectedReplacementRollsBackBothOldEntrySetsAndKeepsSettingsMedia(EntryFaultPoint fault, bool configFailure)
    {
        var (store, files, root, before, external) = ExistingWall();
        var config = files.ReadAllBytes(Path.Combine(root, "state.json"));
        var oldEntries = before.EnumerateAllMembers().ToDictionary(member => EntryPath(root, member),
            member => files.ReadAllBytes(EntryPath(root, member)));
        var prepared = WelcomeWallBuilder.Prepare(before, Targets, Text, root, Gallery, Budget());
        var proposal = Assert.IsType<WallProposal>(prepared.Layout.Proposal);
        files.EntryFault = fault;
        files.InjectedFault = configFailure ? FaultPoint.BeforeMove : FaultPoint.None;
        var result = store.Commit(before, new(before.Generation, proposal.Document, prepared.EntryChanges));
        Assert.Equal(WallCommitStatus.Rejected, result.Status);
        Assert.Equal(config, files.ReadAllBytes(Path.Combine(root, "state.json")));
        Assert.All(oldEntries, entry => Assert.Equal(entry.Value, files.ReadAllBytes(entry.Key)));
        Assert.True(files.Exists(store.ManagedMediaPath(before.Settings.BackgroundMedia!)));
        Assert.Equal(new byte[] { 1, 2, 3 }, files.ReadAllBytes(external));
        files.InjectedFault = FaultPoint.None;
        var reopened = store.Open();
        Assert.Equal(WallOpenStatus.Loaded, reopened.Status);
        Assert.Equal(before.Generation, reopened.Document!.Generation);
        Assert.Equal("retained", Assert.Single(reopened.Document.InactiveMembers).Id);
        Assert.Equal(before.Settings, reopened.Document.Settings);
    }
}
