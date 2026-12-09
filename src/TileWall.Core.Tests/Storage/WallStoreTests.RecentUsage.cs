using System.Text;
using System.Text.Json.Nodes;
using TileWall.Core.Exchange;
using TileWall.Core.Storage;
using TileWall.Core.Tests.Fixtures;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Storage;

public sealed partial class WallStoreTests
{
    [Fact]
    public void RecentUsageCommitsWithPinAndRemovesLastObservedIdentityWhenTargetChanges()
    {
        var (store, files, _, _) = Harness();
        var initial = WallDocument.Empty(1, 12);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);
        var now = DateTimeOffset.UtcNow;
        var proposed = Wall(Tile("a"), Tile("b")) with { Generation = 1, Rows = 12 };
        var request = Plan(store, initial, proposed, new EntryChange.CreateUrl("a", "https://example.com"),
            new EntryChange.CreateUrl("b", "https://example.com")) with { RecentUsage = new(now, "a") };

        files.EntryFault = EntryFaultPoint.BeforeEntrySwap;
        Assert.Equal(WallCommitStatus.Rejected, store.Commit(initial, request).Status);
        Assert.Empty(store.Open().Document!.RecentUsage);

        var pin = store.Commit(initial, request);
        Assert.True(pin.Status == WallCommitStatus.Committed, string.Join(Environment.NewLine, pin.Diagnostics));
        var opened = store.Open();
        var pinned = Assert.Single(opened.Document!.RecentUsage);
        Assert.Equal("a", pinned.SourceMemberId);
        Assert.Equal(pinned.Identity, opened.LaunchIdentities["b"]);
        Assert.Equal(now, Assert.Single(pinned.Records));

        var launchedAt = now.AddMinutes(1);
        var launch = store.Commit(opened.Document, new(1, opened.Document with { Generation = 2 }, [])
        {
            RecentUsage = new(launchedAt, Launches: [new("b", pinned.Identity, launchedAt)], ActivityOnly: true),
        });
        Assert.Equal(WallCommitStatus.Committed, launch.Status);
        var launched = Assert.Single(launch.CommittedDocument!.RecentUsage);
        Assert.Equal("b", launched.SourceMemberId);
        Assert.Equal(new[] { now, launchedAt }, launched.Records);

        var current = launch.CommittedDocument;
        var removal = store.Commit(current, new(2, current with
        {
            Generation = 3,
            Lanes = [current.Lanes[0] with { Groups = [current.Lanes[0].Groups[0]] }],
        }, [new EntryChange.Remove("b")]));
        Assert.Equal(WallCommitStatus.Committed, removal.Status);
        Assert.Equal("a", Assert.Single(removal.CommittedDocument!.RecentUsage).SourceMemberId);

        var changedAt = launchedAt.AddMinutes(1);
        current = removal.CommittedDocument;
        var changed = store.Commit(current, new(3, current with { Generation = 4 },
            [new EntryChange.ChangeTarget("a", "https://different.example")])
        {
            RecentUsage = new(changedAt, Launches: [new("a", pinned.Identity, changedAt)]),
        });
        Assert.Equal(WallCommitStatus.Committed, changed.Status);
        Assert.Empty(store.Open().Document!.RecentUsage);
    }

    [Fact]
    public void RecentWallReadsV1AndV2AndWritesV3WithTheSameThreeFileManifest()
    {
        var initial = UserDataSnapshotJson.Prepare(WallDocument.Empty(1, 6));
        var legacy = FutureSnapshot(initial, nodes =>
        {
            nodes["wall.json"]["schemaVersion"] = 1;
            nodes["wall.json"].AsObject().Remove("recentUsage");
            nodes["wall.json"].AsObject().Remove("recentSeeds");
            nodes["settings.json"]["value"]!.AsObject().Remove("autoCheckForUpdates");
        }, addUnknownFields: false);
        var (store, files, _, root) = Harness();
        InstallFixture(files, root, legacy);
        var loaded = store.Open();
        Assert.Equal(WallOpenStatus.Loaded, loaded.Status);
        Assert.True(loaded.Document!.Settings.AutoCheckForUpdates);
        Assert.Empty(loaded.Document.RecentUsage);
        Assert.Empty(loaded.Document.RecentSeeds);

        var off = loaded.Document with { Generation = 1, Settings = loaded.Document.Settings with { AutoCheckForUpdates = false } };
        Assert.Equal(WallCommitStatus.Committed, store.Commit(loaded.Document, new(0, off, [])).Status);
        Assert.False(store.Open().Document!.Settings.AutoCheckForUpdates);
        var primary = files.ReadAllBytes(Path.Combine(root, "state.json"));
        var manifest = UserDataSnapshotJson.ReadManifest(primary);
        Assert.Equal(6, manifest.SchemaVersion);
        Assert.Equal(3, FutureDiskJson(files, root, "wall.json")["schemaVersion"]!.GetValue<int>());
        var directory = Path.Combine(root, "Snapshots", manifest.SnapshotId);
        Assert.Equal(new[] { "recycle-bin.json", "settings.json", "wall.json" },
            files.ListFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        var written = UserDataSnapshotJson.Prepare(off);
        var previous = FutureSnapshot(written, nodes =>
        {
            nodes["wall.json"]["schemaVersion"] = 2;
            nodes["wall.json"].AsObject().Remove("recentSeeds");
        }, addUnknownFields: false);
        InstallFixture(files, root, previous);
        Assert.Empty(store.Open().Document!.RecentSeeds);

        var future = FutureSnapshot(written,
            nodes => nodes["wall.json"]["schemaVersion"] = UserDataSnapshotJson.CurrentWallEnvelopeVersion + 1,
            addUnknownFields: false);
        InstallFixture(files, root, future);
        var material = files.SnapshotFiles();
        Assert.Equal(WallOpenStatus.UnsupportedFormatBlocked, store.Open().Status);
        AssertSameFileBytes(material, files.SnapshotFiles());
    }

    [Fact]
    public void RecentSeedsCommitAndExpireWithTheirLaunchEntries()
    {
        var (store, files, _, root) = Harness();
        var initial = WallDocument.Empty(1, 12);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);
        var terminal = Path.Combine(root, "terminal.exe");
        var editor = Path.Combine(root, "editor.exe");
        files.WriteAllBytes(terminal, [1]);
        files.WriteAllBytes(editor, [1]);
        var now = DateTimeOffset.UtcNow;
        var proposed = Wall(Tile("ordinary") with { Images = new() { Kind = MemberImageSourceKind.None } }) with
        {
            Rows = 12, Generation = 1,
            RecentSeeds = [new(Seed("terminal", terminal), now), new(Seed("editor", editor), now)],
        };
        var request = new WallCommitRequest(0, proposed,
            [new EntryChange.CreateLink("ordinary", terminal),
             new EntryChange.CreateLink("terminal", terminal), new EntryChange.CreateLink("editor", editor)])
        {
            InitializeRecentSeeds = true,
        };
        files.EntryFault = EntryFaultPoint.BeforeEntrySwap;
        Assert.Equal(WallCommitStatus.Rejected, store.Commit(initial, request).Status);
        Assert.Empty(store.Open().Document!.RecentSeeds);

        var commit = store.Commit(initial, request);
        Assert.True(commit.Status == WallCommitStatus.Committed, string.Join(Environment.NewLine, commit.Diagnostics));
        var opened = store.Open();
        var current = opened.Document!;
        Assert.Empty(current.RecentUsage);
        Assert.Equal(new[] { "terminal", "editor" }, current.RecentSeeds.Select(seed => seed.Source.Id));
        Assert.Single(current.EnumerateAllMembers());
        Assert.Empty(current.InactiveMembers);
        using (var package = store.CapturePackageSnapshot(current, 1, ["ordinary"]))
            Assert.Equal("ordinary", Assert.Single(Assert.Single(package.Content.Groups).MemberIds));
        var recent = RecentUsageRules.Project(current, opened.LaunchIdentities, now);
        Assert.Equal(new[] { "ordinary", "editor" }, recent.Select(item => item.Source.Id));
        Assert.True(recent[0].IsMedium);
        Assert.True(recent[1].IsSeed);
        Assert.Equal(WallCommitStatus.Rejected, store.Commit(current, request with { ExpectedGeneration = 1 }).Status);

        var then = now.AddDays(31);
        var cleanup = store.Commit(current, new(1, current with { Generation = 2 }, [])
        {
            RecentUsage = new(then, Launches: [new("editor", opened.LaunchIdentities["editor"], then)],
                CleanExpired: true, ActivityOnly: true),
        });
        Assert.True(cleanup.Status == WallCommitStatus.Committed, string.Join(Environment.NewLine, cleanup.Diagnostics));
        var reopened = store.Open();
        Assert.Equal("editor", Assert.Single(reopened.Document!.RecentSeeds).Source.Id);
        Assert.Equal(then, Assert.Single(Assert.Single(reopened.Document.RecentUsage).Records));
        Assert.False(reopened.LaunchIdentities.ContainsKey("terminal"));
        Assert.True(Assert.Single(RecentUsageRules.Project(reopened.Document, reopened.LaunchIdentities, then)).IsMedium);

        static TileMember Seed(string id, string path) => new()
        {
            Id = id, LocalBounds = new(0, 0, 1, 1), TargetInput = path,
            TargetDisplayName = id, Images = new() { Kind = MemberImageSourceKind.None },
        };
    }

    [Fact]
    public async Task RecentGroupExchangeWritesOnePreviewFlagAndDoesNotImportGroupUsageOrUpdatePreference()
    {
        var (store, _, _, _) = Harness();
        var tile = Tile("a") with { Images = new() { Kind = MemberImageSourceKind.None } };
        var initial = WallDocument.Empty(1, 12);
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);
        var proposed = Wall(tile) with { Rows = 12, Generation = 1, Settings = new() { AutoCheckForUpdates = false } };
        var laidOut = WallLayoutEngine.TryApply(proposed, new AddRecentlyUsedGroupAction(1, "recent"), 1200, 900);
        Assert.True(laidOut.Success);
        var committed = store.Commit(initial, new(0, laidOut.Proposal!.Document with { Generation = 1 },
            [new EntryChange.CreateUrl("a", "https://example.com")]) { RecentUsage = new(DateTimeOffset.UtcNow, "a") });
        Assert.True(committed.Status == WallCommitStatus.Committed, string.Join(Environment.NewLine, committed.Diagnostics));
        using var snapshot = store.CapturePackageSnapshot(committed.CommittedDocument!, 1, ["a"], options: new(IncludeSettings: true));
        Assert.True(snapshot.HasRecentlyUsedGroup);
        Assert.Equal("group0", Assert.Single(snapshot.Content.Groups).Id);
        var serialized = Encoding.UTF8.GetString(WallPackageJson.Serialize(snapshot.Content));
        Assert.Contains("\"hasRecentlyUsedGroup\":true", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("\"recentUsage\"", serialized, StringComparison.Ordinal);
        var path = Path.Combine(Path.GetTempPath(), "recent-exchange-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            var reader = new WallPackageReader((kind, bytes, token) => Task.FromResult(store.ObservePackageEntry(kind, bytes, token)),
                (_, _, _) => Task.FromResult(true));
            var saved = await new WallPackageWriter(reader).WriteAsync(snapshot, path, "1.6.4");
            Assert.True(saved.Status == WallPackageWriteStatus.Saved, saved.Diagnostic);
            var preview = Assert.IsType<WallPackagePreview>((await reader.ReadPreviewAsync(path)).Preview);
            Assert.True(preview.Content.HasRecentlyUsedGroup);
            Assert.DoesNotContain(preview.Content.ToDocument().Lanes[0].Groups, group => group.IsRecentlyUsed);
            using var batch = await reader.OpenImportAsync(preview);
            var recipient = new WallSettings { AutoCheckForUpdates = true };
            Assert.True((await batch.ReadSettingsAsync(recipient)).AutoCheckForUpdates);
        }
        finally { File.Delete(path); }
    }
}
