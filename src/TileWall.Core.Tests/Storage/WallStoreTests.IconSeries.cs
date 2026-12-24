using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TileWall.Core.Storage;
using TileWall.Core.Tests.Fixtures;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Storage;

public sealed partial class WallStoreTests
{
    private static PreparedAutomaticIconSeries IconSeries()
    {
        var assets = new[] { OriginalImage(), PreparedMediaAsset.FromVerifiedImage(new byte[] { 1, 2, 3 }, ".png"),
            PreparedMediaAsset.FromVerifiedImage(new byte[] { 4, 5, 6 }, ".png") };
        return new(new("native:confirmed", assets.Select((asset, index) =>
            new AutomaticIconFrame(asset.Reference, 32 << index, 32 << index)).ToArray(), 1, 2, 2), assets);
    }

    [Theory]
    [InlineData(MemberResourceOrigin.Local)]
    [InlineData(MemberResourceOrigin.Package)]
    public void ConfirmedSeriesPersistsAllFramesAcrossRetentionAndRestart(MemberResourceOrigin origin)
    {
        var (store, files, links, root) = Harness();
        var initial = Wall(); Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);
        var prepared = IconSeries();
        var tile = Tile("series") with { ResourceOrigin = origin, Images = new() { IconSeries = prepared.Series } };
        var added = store.Commit(initial, new(0, Wall(tile) with { Generation = 1 }, [], prepared.Assets));
        Assert.Equal(WallCommitStatus.Committed, added.Status);
        var current = added.CommittedDocument!;
        var retained = Assert.Single(current.EnumerateAllMembers());
        var saved = store.Commit(current, new(1, current with
        { Generation = 2, Lanes = [new() { Groups = [] }], InactiveMembers = [retained] }, []));
        Assert.Equal(WallCommitStatus.Committed, saved.Status);
        var reopened = new WallStore(files, links, root).Open();
        Assert.Equal(WallOpenStatus.Loaded, reopened.Status);
        var series = Assert.Single(reopened.Document!.InactiveMembers).Images.IconSeries!;
        Assert.Equal(origin, Assert.Single(reopened.Document.InactiveMembers).ResourceOrigin);
        Assert.Equal("native:confirmed", series.Identity); Assert.Equal(1, series.SelectedFrame);
        Assert.Equal(2, series.Columns); Assert.Equal(2, series.Rows);
        Assert.Equal(prepared.Series.Frames.ToArray(), series.Frames.ToArray());
        Assert.All(prepared.Assets, asset => Assert.True(files.Exists(store.ManagedMediaPath(asset.Reference))));
    }

    [Fact]
    public void MissingUnselectedFrameRejectsWholeSeriesAndPublicationFailureRollsBackEveryNewFrame()
    {
        var (store, files, root) = FaultedHarness();
        var initial = Wall(); store.InitializeFresh(initial);
        var prepared = IconSeries();
        var next = Wall(Tile("series") with { Images = new() { IconSeries = prepared.Series } }) with { Generation = 1 };
        Assert.Equal(WallCommitStatus.Rejected,
            store.Commit(initial, new(0, next, [], [prepared.Assets[1]])).Status);
        files.Rules.Add((kind, _, destination) => kind == "move" && destination == Path.Combine(root, "state.json"));
        Assert.Equal(WallCommitStatus.Rejected, store.Commit(initial, new(0, next, [], prepared.Assets)).Status);
        Assert.All(prepared.Assets, asset => Assert.False(files.Exists(store.ManagedMediaPath(asset.Reference))));
        Assert.Equal(0, store.Open().Document!.Generation);
    }

    [Fact]
    public void CorruptUnselectedFrameBlocksReopenInsteadOfReacquiringAnExternalSource()
    {
        var (store, files, _, root) = Harness();
        var initial = Wall(); store.InitializeFresh(initial); var prepared = IconSeries();
        var saved = store.Commit(initial, new(0, Wall(Tile("series") with
            { Images = new() { IconSeries = prepared.Series } }) with { Generation = 1 }, [], prepared.Assets));
        Assert.Equal(WallCommitStatus.Committed, saved.Status);
        var before = files.ReadAllBytes(Path.Combine(root, "state.json"));
        files.WriteAllBytes(store.ManagedMediaPath(prepared.Assets[0].Reference), [9]);
        Assert.Equal(WallOpenStatus.RecoveryBlocked, store.Open().Status);
        Assert.Equal(before, files.ReadAllBytes(Path.Combine(root, "state.json")));
    }

    [Theory]
    [InlineData("single")]
    [InlineData("none")]
    [InlineData("duplicate")]
    [InlineData("selected")]
    public void InvalidSeriesBindingsAndMetadataCannotBePublished(string invalid)
    {
        var (store, _, _, _) = Harness(); var initial = Wall(); store.InitializeFresh(initial);
        var prepared = IconSeries(); var series = prepared.Series;
        var tile = Tile("series") with { Images = new() { IconSeries = series } };
        tile = invalid switch
        {
            "single" => tile with { Images = tile.Images with { Kind = MemberImageSourceKind.Single, Media = prepared.Assets[0].Reference } },
            "none" => tile with { Images = tile.Images with { Kind = MemberImageSourceKind.None } },
            "duplicate" => tile with { Images = tile.Images with { IconSeries = series with { Frames = [series.Frames[0], series.Frames[0]] } } },
            _ => tile with { Images = tile.Images with { IconSeries = series with { SelectedFrame = series.Frames.Count } } },
        };
        var rejected = store.Commit(initial, new(0, Wall(tile) with { Generation = 1 }, [], prepared.Assets));
        Assert.Equal(WallCommitStatus.Rejected, rejected.Status);
        Assert.Contains("AUTOMATIC_ICON_SERIES", string.Join("; ", rejected.Diagnostics));
    }

    [Fact]
    public void FormatThreeSnapshotRetainsHistoricalBytesAndIdentityWithoutANullSeriesField()
    {
        var document = Wall(Tile("legacy"));
        var prepared = UserDataSnapshotJson.Prepare(document);
        var files = prepared.Files.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var settings = JsonNode.Parse(files["settings.json"])!; settings["schemaVersion"] = 3;
        settings["value"]!.AsObject().Remove("redirectTaskbarStartButton");
        settings["value"]!.AsObject().Remove("activateTaskbar");
        files["settings.json"] = Encoding.UTF8.GetBytes(settings.ToJsonString(UserDataSnapshotJson.Options));
        Assert.DoesNotContain("iconSeries", Encoding.UTF8.GetString(files["wall.json"]));
        UserDataFileDigest Digest(string name) => new(files[name].Length, UserDataSnapshotJson.Hash(files[name]));
        var settingsDigest = Digest("settings.json"); var wall = Digest("wall.json"); var recycle = Digest("recycle-bin.json");
        var identity = UserDataSnapshotJson.Hash(Encoding.UTF8.GetBytes($"TileWall.Snapshot/1\n0\n{settingsDigest.Sha256}\n{wall.Sha256}\n{recycle.Sha256}\n"));
        var manifest = new UserDataManifest(3, 0, identity, settingsDigest, wall, recycle);
        var (store, memory, _, root) = Harness();
        InstallFixture(memory, root, new(manifest, JsonSerializer.SerializeToUtf8Bytes(manifest, UserDataSnapshotJson.Options), files));
        var before = memory.SnapshotFiles();
        var reopened = store.Open(); Assert.Equal(WallOpenStatus.Loaded, reopened.Status);
        Assert.Null(Assert.Single(reopened.Document!.EnumerateAllMembers()).Images.IconSeries);
        AssertSameFileBytes(before, memory.SnapshotFiles());
    }

    [Fact]
    public void FormalMediaHasNoFormerImageByteQuota()
    {
        var reference = OriginalImage().Reference with { Length = 512L * 1024 * 1024 };
        Assert.True(PreparedMediaAsset.IsValidReference(reference));
        var prepared = PreparedMediaAsset.FromVerifiedImage(new byte[32 * 1024 * 1024 + 1], ".png");
        Assert.Equal(32 * 1024 * 1024 + 1, prepared.Reference.Length);
    }

    [Fact]
    public void ExportLeaseProtectsAllNativeFramesAndReleasesThemAfterTheDetachedSnapshotIsDisposed()
    {
        var (store, files, _, _) = Harness(); var initial = Wall(); store.InitializeFresh(initial);
        var prepared = IconSeries();
        var first = store.Commit(initial, new(0, Wall(Tile("series") with { Images = new() { IconSeries = prepared.Series } })
            with { Generation = 1 }, [], prepared.Assets)).CommittedDocument!;
        using (var snapshot = store.CapturePackageSnapshot(first, 1, ["series"]))
        {
            Assert.Empty(snapshot.AutomaticImageMembers);
            var removed = store.Commit(first, new(1, Wall() with { Generation = 2 }, [])).CommittedDocument!;
            var latest = store.Commit(removed, new(2, removed with
                { Generation = 3, Settings = removed.Settings with { AlwaysOnTop = false } }, []));
            Assert.Equal(WallCommitStatus.Committed, latest.Status);
            Assert.All(prepared.Assets, asset => Assert.True(files.Exists(store.ManagedMediaPath(asset.Reference))));
            snapshot.CompleteAutomaticImages();
            Assert.True(AutomaticIconSeriesRules.SameSeries(prepared.Series,
                Assert.Single(snapshot.Content.Members).Images.IconSeries));
        }
        Assert.Equal(WallOpenStatus.Loaded, store.Open().Status);
        Assert.All(prepared.Assets, asset => Assert.False(files.Exists(store.ManagedMediaPath(asset.Reference))));
    }

    [Fact]
    public void DualThemeLightFramesUpgradeWallEnvelopeToV5AndPersistAcrossRestartAndGc()
    {
        var (store, files, links, root) = Harness();
        var initial = Wall();
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);

        var darkAsset = PreparedMediaAsset.FromVerifiedImage(new byte[] { 10, 20, 30 }, ".png");
        var lightAsset = PreparedMediaAsset.FromVerifiedImage(new byte[] { 40, 50, 60 }, ".png");
        var series = new AutomaticIconSeries("package:TestApp:role=0:theme=1",
            [new AutomaticIconFrame(darkAsset.Reference, 128, 128)], 0, 2, 2)
        {
            LightFrames = [new AutomaticIconFrame(lightAsset.Reference, 128, 128)],
            LightSelectedFrame = 0,
        };
        var tile = Tile("dual") with { Images = new() { IconSeries = series } };
        var saved = store.Commit(initial, new(0, Wall(tile) with { Generation = 1 }, [], [darkAsset, lightAsset]));
        Assert.Equal(WallCommitStatus.Committed, saved.Status);

        // Verify wall.json envelope was upgraded to version 5.
        var manifest = UserDataSnapshotJson.ReadManifest(files.ReadAllBytes(Path.Combine(root, "state.json")));
        var wallJson = Encoding.UTF8.GetString(files.ReadAllBytes(Path.Combine(root, "Snapshots", manifest.SnapshotId, "wall.json")));
        using (var doc = JsonDocument.Parse(wallJson))
            Assert.Equal(5, doc.RootElement.GetProperty("schemaVersion").GetInt32());

        var reopened = new WallStore(files, links, root).Open();
        Assert.Equal(WallOpenStatus.Loaded, reopened.Status);
        var loadedSeries = Assert.Single(reopened.Document!.EnumerateAllMembers()).Images.IconSeries!;
        Assert.NotNull(loadedSeries.LightFrames);
        Assert.Equal(0, loadedSeries.LightSelectedFrame);
        Assert.Equal(lightAsset.Reference, Assert.Single(loadedSeries.LightFrames!).Media);
        Assert.True(files.Exists(store.ManagedMediaPath(lightAsset.Reference)));
        Assert.Equal(lightAsset.Reference, AutomaticIconSeriesRules.ActiveFrames(loadedSeries, darkTheme: false)[0].Media);
        Assert.Equal(darkAsset.Reference, AutomaticIconSeriesRules.ActiveFrames(loadedSeries, darkTheme: true)[0].Media);
    }

    [Fact]
    public void LightFramesInsideOlderWallEnvelopeV4AreRejectedSafely()
    {
        var darkAsset = PreparedMediaAsset.FromVerifiedImage(new byte[] { 10, 20, 30 }, ".png");
        var lightAsset = PreparedMediaAsset.FromVerifiedImage(new byte[] { 40, 50, 60 }, ".png");
        var series = new AutomaticIconSeries("package:TestApp:role=0:theme=1",
            [new AutomaticIconFrame(darkAsset.Reference, 128, 128)], 0, 2, 2)
        {
            LightFrames = [new AutomaticIconFrame(lightAsset.Reference, 128, 128)],
            LightSelectedFrame = 0,
        };
        var document = Wall(Tile("dual") with { Images = new() { IconSeries = series } });
        var prepared = UserDataSnapshotJson.Prepare(document);
        var files = prepared.Files.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var wallNode = JsonNode.Parse(files["wall.json"])!;
        wallNode["schemaVersion"] = 4;
        files["wall.json"] = Encoding.UTF8.GetBytes(wallNode.ToJsonString(UserDataSnapshotJson.Options));
        UserDataFileDigest Digest(string name) => new(files[name].Length, UserDataSnapshotJson.Hash(files[name]));
        var settingsDigest = Digest("settings.json");
        var wallDigest = Digest("wall.json");
        var recycleDigest = Digest("recycle-bin.json");
        var identity = UserDataSnapshotJson.Hash(Encoding.UTF8.GetBytes(
            $"TileWall.Snapshot/1\n0\n{settingsDigest.Sha256}\n{wallDigest.Sha256}\n{recycleDigest.Sha256}\n"));
        var manifest = new UserDataManifest(UserDataManifest.CurrentFormatVersion, 0, identity,
            settingsDigest, wallDigest, recycleDigest);

        Assert.Throws<UnsupportedSnapshotStructureException>(() =>
            UserDataSnapshotJson.Read(manifest, name => files[name], _ => string.Empty));
    }

    [Fact]
    public void AppearanceVariantsAndModesPersistInV5ProtectGcAndMigrateLegacyFields()
    {
        var (store, files, links, root) = Harness();
        var initial = Wall();
        Assert.Equal(WallOpenStatus.Loaded, store.InitializeFresh(initial).Status);

        var darkAsset = PreparedMediaAsset.FromVerifiedImage(new byte[] { 11, 22, 33 }, ".png");
        var lightAsset = PreparedMediaAsset.FromVerifiedImage(new byte[] { 44, 55, 66 }, ".png");
        var tile = Tile("manual-dual") with
        {
            Visual = new MemberVisual { BackgroundMode = MemberBackgroundMode.Color, BackgroundColor = "#112233" },
            Images = new MemberImageSource
            {
                Kind = MemberImageSourceKind.Single,
                Path = @"C:\icons\dark.png",
                Media = darkAsset.Reference,
                AutoAppearance = false,
                ResponsiveMode = ResponsiveAppearanceMode.LightAndDark,
                IconSource = IconSourcePreference.None,
            }.WithVariant(AppearanceVariantKeys.Light, new AppearanceVariant
            {
                BackgroundColor = "#DDEEFF",
                Path = @"C:\icons\light.png",
                Media = lightAsset.Reference,
            }),
        };
        var saved = store.Commit(initial, new(0, Wall(tile) with { Generation = 1 }, [], [darkAsset, lightAsset]));
        Assert.Equal(WallCommitStatus.Committed, saved.Status);

        var manifest = UserDataSnapshotJson.ReadManifest(files.ReadAllBytes(Path.Combine(root, "state.json")));
        var wallJson = Encoding.UTF8.GetString(files.ReadAllBytes(Path.Combine(root, "Snapshots", manifest.SnapshotId, "wall.json")));
        using (var doc = JsonDocument.Parse(wallJson))
            Assert.Equal(5, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Contains("appearanceVariants", wallJson);
        Assert.Contains("#DDEEFF", wallJson);
        Assert.DoesNotContain("lightMedia", wallJson);

        var reopened = new WallStore(files, links, root).Open();
        Assert.Equal(WallOpenStatus.Loaded, reopened.Status);
        var loaded = Assert.IsType<TileMember>(Assert.Single(reopened.Document!.EnumerateAllMembers()));
        Assert.Equal(ResponsiveAppearanceMode.LightAndDark, loaded.Images.ResponsiveMode);
        Assert.Equal(IconSourcePreference.None, loaded.Images.IconSource);
        Assert.False(loaded.Images.AutoAppearance);
        var lightVariant = loaded.Images.GetVariant(AppearanceVariantKeys.Light);
        Assert.NotNull(lightVariant);
        Assert.Equal("#DDEEFF", lightVariant!.BackgroundColor);
        Assert.Equal(@"C:\icons\light.png", lightVariant.Path);
        Assert.Equal(lightAsset.Reference, lightVariant.Media);
        Assert.True(files.Exists(store.ManagedMediaPath(darkAsset.Reference)));
        Assert.True(files.Exists(store.ManagedMediaPath(lightAsset.Reference)));

        // Clearing light variant garbage-collects the light asset while retaining the dark baseline.
        var cleared = loaded with
        {
            Images = loaded.Images.WithVariant(AppearanceVariantKeys.Light, null) with
            {
                ResponsiveMode = ResponsiveAppearanceMode.None,
            },
        };
        var updated = store.Commit(saved.CommittedDocument!, new(1, Wall(cleared) with { Generation = 2 }, []));
        Assert.Equal(WallCommitStatus.Committed, updated.Status);
        var clean = store.Commit(updated.CommittedDocument!, new(2, updated.CommittedDocument! with
        { Generation = 3, Settings = updated.CommittedDocument!.Settings with { AlwaysOnTop = false } }, []));
        Assert.Equal(WallCommitStatus.Committed, clean.Status);
        Assert.True(files.Exists(store.ManagedMediaPath(darkAsset.Reference)));
        Assert.False(files.Exists(store.ManagedMediaPath(lightAsset.Reference)));

        // Legacy lightPath/lightMedia/responsiveAppearance=false deserialize cleanly into the unified model.
        var legacyJson = $$"""
        {
          "schemaVersion": 6,
          "generation": 1,
          "columns": 1,
          "rows": 4,
          "lanes": [{
            "groups": [{
              "id": "g1",
              "members": [{
                "$kind": "tile",
                "id": "legacy-dual",
                "localBounds": { "column": 0, "row": 0, "width": 2, "height": 2 },
                "images": {
                  "kind": 1,
                  "path": "C:\\icons\\dark.png",
                  "media": { "sha256": "{{darkAsset.Reference.Sha256}}", "extension": ".png", "length": {{darkAsset.Reference.Length}} },
                  "lightPath": "C:\\icons\\light.png",
                  "lightMedia": { "sha256": "{{lightAsset.Reference.Sha256}}", "extension": ".png", "length": {{lightAsset.Reference.Length}} },
                  "responsiveAppearance": false
                }
              }]
            }]
          }]
        }
        """;
        var migrated = WallJson.Deserialize(Encoding.UTF8.GetBytes(legacyJson));
        var migratedMember = Assert.IsType<TileMember>(Assert.Single(migrated.EnumerateAllMembers()));
        Assert.Equal(ResponsiveAppearanceMode.None, migratedMember.Images.ResponsiveMode);
        Assert.Equal(@"C:\icons\light.png", migratedMember.Images.GetVariant(AppearanceVariantKeys.Light)?.Path);
        Assert.Equal(lightAsset.Reference, migratedMember.Images.GetVariant(AppearanceVariantKeys.Light)?.Media);
    }

    [Fact]
    public void AppearanceVariantMissingAssetRejectsAndPublicationFailureRollsBack()
    {
        var (store, files, root) = FaultedHarness();
        var initial = Wall();
        store.InitializeFresh(initial);
        var darkAsset = PreparedMediaAsset.FromVerifiedImage(new byte[] { 12, 23, 34 }, ".png");
        var lightAsset = PreparedMediaAsset.FromVerifiedImage(new byte[] { 45, 56, 67 }, ".png");
        var tile = Tile("manual-fault") with
        {
            Images = new MemberImageSource
            {
                Kind = MemberImageSourceKind.Single,
                Path = @"C:\icons\dark.png",
                Media = darkAsset.Reference,
                ResponsiveMode = ResponsiveAppearanceMode.LightAndDark,
            }.WithVariant(AppearanceVariantKeys.Light, new AppearanceVariant
            {
                Path = @"C:\icons\light.png",
                Media = lightAsset.Reference,
            }),
        };
        var next = Wall(tile) with { Generation = 1 };

        // Missing variant asset rejects commit without writing files.
        Assert.Equal(WallCommitStatus.Rejected, store.Commit(initial, new(0, next, [], [darkAsset])).Status);
        Assert.False(files.Exists(store.ManagedMediaPath(darkAsset.Reference)));

        // Publication fault rolls back both dark and light assets cleanly.
        files.Rules.Add((kind, _, destination) => kind == "move" && destination == Path.Combine(root, "state.json"));
        Assert.Equal(WallCommitStatus.Rejected, store.Commit(initial, new(0, next, [], [darkAsset, lightAsset])).Status);
        Assert.False(files.Exists(store.ManagedMediaPath(darkAsset.Reference)));
        Assert.False(files.Exists(store.ManagedMediaPath(lightAsset.Reference)));
        Assert.Equal(0, store.Open().Document!.Generation);
    }
}
