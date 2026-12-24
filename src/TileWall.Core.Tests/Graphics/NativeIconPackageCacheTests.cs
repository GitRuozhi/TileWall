using TileWall.Graphics;
using Xunit;

namespace TileWall.Core.Tests.Graphics;

public sealed class NativeIconPackageCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tilewall-icon-budget-" + Guid.NewGuid().ToString("N"));
    private static readonly string First = new('A', 64);
    private static readonly string Second = new('B', 64);
    private static readonly IReadOnlyDictionary<string, byte[]> Payload = new Dictionary<string, byte[]>
    {
        [new string('C', 64) + ".ico"] = new byte[100],
        ["manifest.json"] = new byte[20],
    };

    [Fact]
    public void ALeasedPackageCannotBeSplitOrEvictedToFitAnotherPackage()
    {
        var cache = new ManagedImageCache(_root);
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[40], 256, default));
        var firstDirectory = cache.Under("Cache", "Images", "Icons", "Packages", First);
        using (cache.Lease(firstDirectory))
        {
            Assert.False(cache.PublishIconPackage(Second, Payload, Second, new byte[40], 256, default));
            Assert.Equal(2, Directory.GetFiles(firstDirectory).Length);
            Assert.False(Directory.Exists(cache.Under("Cache", "Images", "Icons", "Packages", Second)));
        }
        Assert.True(cache.PublishIconPackage(Second, Payload, Second, new byte[40], 256, default));
        Assert.False(Directory.Exists(firstDirectory));
        Assert.Equal(2, Directory.GetFiles(cache.Under("Cache", "Images", "Icons", "Packages", Second)).Length);
        Assert.True(Directory.GetFiles(cache.Under("Cache", "Images", "Icons"), "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length) <= 256);
    }

    [Fact]
    public void ReusingOnePackageOnlyAddsAMappingAndOversizedPackagesNeverStage()
    {
        var cache = new ManagedImageCache(_root);
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[20], 300, default));
        Assert.True(cache.PublishIconPackage(First, Payload, Second, new byte[20], 300, default));
        Assert.Single(Directory.GetDirectories(cache.Under("Cache", "Images", "Icons", "Packages")));
        Assert.False(cache.PublishIconPackage(Second, Payload, Second, new byte[20], 100, default));
        Assert.Empty(Directory.GetDirectories(cache.Under("Cache", "Images", "Icons", "Staging")));
    }

    [Fact]
    public void UnsafePackageNamesAndCancelledPublicationCannotCreateResources()
    {
        var cache = new ManagedImageCache(_root);
        var bad = new Dictionary<string, byte[]>(Payload) { ["../outside.ico"] = [1] };
        Assert.Throws<IOException>(() => cache.PublishIconPackage(First, bad, First, [1], 4096, default));
        Assert.Throws<OperationCanceledException>(() => cache.PublishIconPackage(First, Payload, First, [1], 4096, new(true)));
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void ARebuiltPayloadRepairsABadSameKeyPackageOnlyAfterItsLeaseEnds()
    {
        var cache = new ManagedImageCache(_root);
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[40], 4096, default));
        var directory = cache.Under("Cache", "Images", "Icons", "Packages", First);
        var imagePath = Path.Combine(directory, new string('C', 64) + ".ico");
        File.WriteAllBytes(imagePath, [1, 2, 3]);
        using (cache.Lease(directory))
        {
            Assert.False(cache.PublishIconPackage(First, Payload, First, new byte[40], 4096, default));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(imagePath));
        }
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[40], 4096, default));
        Assert.Equal(Payload[Path.GetFileName(imagePath)], File.ReadAllBytes(imagePath));
        Assert.Equal(2, Directory.GetFiles(directory).Length);
    }

    [Fact]
    public void ReplacingOneMappingAtTheBudgetDoesNotEvictAnUnrelatedOlderMapping()
    {
        var cache = new ManagedImageCache(_root);
        const long limit = 320;
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[40], limit, default));
        Assert.True(cache.PublishIconPackage(Second, Payload, Second, new byte[40], limit, default));
        var firstMap = cache.Under("Cache", "Images", "Icons", "Mappings", First + ".json");
        var secondMap = cache.Under("Cache", "Images", "Icons", "Mappings", Second + ".json");
        File.SetLastAccessTimeUtc(secondMap, DateTime.UtcNow.AddDays(-10));
        File.SetLastAccessTimeUtc(firstMap, DateTime.UtcNow.AddDays(-5));
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[40], limit, default));
        Assert.True(File.Exists(firstMap)); Assert.True(File.Exists(secondMap));
        Assert.Equal(limit, Directory.GetFiles(cache.Under("Cache", "Images", "Icons"), "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length));
    }

    [Fact]
    public void RepeatedColdMissesAndNewPackagesNeedOnlyOneCapacityCensus()
    {
        var cache = new ManagedImageCache(_root);
        for (var index = 0; index < 12; index++)
        {
            var package = ManagedImageCache.Key("package-" + index);
            var mapping = ManagedImageCache.Key("mapping-" + index);
            Assert.Throws<IOException>(() => cache.Read(cache.Under("Cache", "Images", "Icons", "Mappings", mapping + ".json"), 128));
            Assert.Throws<IOException>(() => cache.Read(cache.Under("Cache", "Images", "Icons", "Packages", package, "manifest.json"), 128));
            cache.DiscardIconPackage(package); // Production's ordinary absent-manifest path.
            Assert.True(cache.PublishIconPackage(package, Payload, mapping, new byte[40], 4096, default));
            Assert.Equal((index + 1) * 160L, IconBytes(cache));
        }
        Assert.Equal(1L, cache.IconBudgetCensusCount);
    }

    [Fact]
    public void RebuildingRetainedEmptyPackageDirectoriesNeedsOnlyOneCapacityCensus()
    {
        var cache = new ManagedImageCache(_root);
        var packages = Enumerable.Range(0, 12).Select(index => ManagedImageCache.Key("package-" + index)).ToArray();
        foreach (var key in packages)
        {
            var directory = cache.Under("Cache", "Images", "Icons", "Packages", key);
            cache.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, "manifest.json"), [1]);
        }
        // Match leaf-only cache maintenance: remove files and retain every directory.
        foreach (var path in Directory.GetFiles(cache.Under("Cache", "Images", "Icons"), "*", SearchOption.AllDirectories))
            File.Delete(path);
        for (var index = 0; index < packages.Length; index++)
        {
            var package = packages[index];
            var directory = cache.Under("Cache", "Images", "Icons", "Packages", package);
            Assert.True(Directory.Exists(directory)); Assert.Empty(Directory.GetFileSystemEntries(directory));
            if (index == 1)
                using (cache.Lease(directory))
                {
                    cache.DiscardIconPackage(package);
                    Assert.True(Directory.Exists(directory));
                    Assert.False(cache.PublishIconPackage(package, Payload, package, new byte[40], 4096, default));
                    Assert.Equal(1L, cache.IconBudgetCensusCount);
                }
            if (index % 2 == 0) cache.DiscardIconPackage(package);
            Assert.True(cache.PublishIconPackage(package, Payload, package, new byte[40], 4096, default));
            Assert.Equal((index + 1) * 160L, IconBytes(cache));
        }
        Assert.Equal(1L, cache.IconBudgetCensusCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingAccountedPackageFilesStillRequireAFreshCapacityCensus(bool discardFirst)
    {
        var cache = new ManagedImageCache(_root);
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[40], 4096, default));
        var directory = cache.Under("Cache", "Images", "Icons", "Packages", First);
        foreach (var path in Directory.GetFiles(directory)) File.Delete(path);
        Assert.True(Directory.Exists(directory));
        if (discardFirst) cache.DiscardIconPackage(First);
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[40], 4096, default));
        Assert.Equal(160L, IconBytes(cache));
        Assert.Equal(2L, cache.IconBudgetCensusCount);
        Assert.True(cache.PublishIconPackage(Second, Payload, Second, new byte[40], 4096, default));
        Assert.Equal(320L, IconBytes(cache));
        Assert.Equal(2L, cache.IconBudgetCensusCount);
    }

    [Fact]
    public void MappingGrowthAndShrinkAreChargedAsNetBytes()
    {
        var cache = new ManagedImageCache(_root);
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[20], 512, default));
        Assert.True(cache.PublishIconPackage(First, Payload, Second, new byte[20], 512, default));
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[120], 512, default));
        Assert.Equal(260L, IconBytes(cache));
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[20], 512, default));
        Assert.Equal(160L, IconBytes(cache));
        Assert.Equal(1L, cache.IconBudgetCensusCount);
        using (cache.Lease(cache.Under("Cache", "Images", "Icons", "Packages", First)))
            Assert.True(cache.PublishIconPackage(Second, Payload, ManagedImageCache.Key("third-map"), new byte[40], 320, default));
        Assert.Equal(320L, IconBytes(cache));
        Assert.True(File.Exists(cache.Under("Cache", "Images", "Icons", "Mappings", First + ".json")));
        Assert.True(File.Exists(cache.Under("Cache", "Images", "Icons", "Mappings", Second + ".json")));
    }

    [Fact]
    public void AFailedMappingPublishRecountsTheAlreadyMovedPackage()
    {
        var cache = new ManagedImageCache(_root);
        var blockedMapping = cache.Under("Cache", "Images", "Icons", "Mappings", First + ".json");
        cache.CreateDirectory(blockedMapping); // A real filesystem failure after the package move.
        var failure = Record.Exception(() => cache.PublishIconPackage(First, Payload, First, new byte[40], 256, default));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        var orphan = cache.Under("Cache", "Images", "Icons", "Packages", First);
        Assert.True(Directory.Exists(orphan));
        Assert.Equal(120L, IconBytes(cache));
        Directory.Delete(blockedMapping);
        Assert.True(cache.PublishIconPackage(Second, Payload, Second, new byte[40], 256, default));
        Assert.False(Directory.Exists(orphan));
        Assert.Equal(160L, IconBytes(cache));
        Assert.True(cache.IconBudgetCensusCount > 1);
    }

    [Fact]
    public void NearCapacityRecountsForeignBytesAndStillProtectsLeasedPackages()
    {
        var cache = new ManagedImageCache(_root);
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[40], 512, default));
        var foreign = cache.Under("Cache", "Images", "Icons", "foreign.bin");
        File.WriteAllBytes(foreign, new byte[100]);
        Assert.True(cache.PublishIconPackage(Second, Payload, Second, new byte[40], 512, default));
        var firstDirectory = cache.Under("Cache", "Images", "Icons", "Packages", First);
        File.SetLastAccessTimeUtc(cache.Under("Cache", "Images", "Icons", "Mappings", First + ".json"), DateTime.UtcNow.AddDays(-10));
        Directory.SetLastAccessTimeUtc(firstDirectory, DateTime.UtcNow.AddDays(-9));
        var leased = cache.Under("Cache", "Images", "Icons", "Packages", Second);
        var third = ManagedImageCache.Key("third");
        var thirdMapping = ManagedImageCache.Key("third-map");
        using (cache.Lease(leased))
            Assert.True(cache.PublishIconPackage(third, Payload, thirdMapping, new byte[40], 512, default));
        foreach (var (name, expected) in Payload)
        {
            Assert.Equal(expected, File.ReadAllBytes(Path.Combine(leased, name)));
            Assert.Equal(expected, File.ReadAllBytes(cache.Under("Cache", "Images", "Icons", "Packages", third, name)));
        }
        Assert.Equal(new byte[40], File.ReadAllBytes(cache.Under("Cache", "Images", "Icons", "Mappings", thirdMapping + ".json")));
        Assert.Equal(new byte[100], File.ReadAllBytes(foreign));
        Assert.True(IconBytes(cache) <= 512);
        // A mapping can free sufficient capacity without evicting its package.
        // Directory enumeration itself can also refresh directory access times.
        Assert.True(IconBytes(cache) < 580);
        Assert.True(cache.IconBudgetCensusCount > 1);
    }

    [Fact]
    public async Task GenericIconWritesInvalidateCapacityAccounting()
    {
        var cache = new ManagedImageCache(_root);
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[40], 512, default));
        var staged = await cache.StageAsync(new byte[200], default);
        var extra = cache.Under("Cache", "Images", "Icons", "extra.pixels");
        cache.Publish(staged, extra);
        Assert.True(cache.PublishIconPackage(Second, Payload, Second, new byte[40], 512, default));
        Assert.True(IconBytes(cache) <= 512);
        var afterPublish = cache.IconBudgetCensusCount;
        cache.Delete(extra);
        Assert.True(cache.PublishIconPackage(Second, Payload, ManagedImageCache.Key("another-map"), new byte[1], 512, default));
        Assert.True(cache.IconBudgetCensusCount > afterPublish);
    }

    [Fact]
    public void CapacityAccountingNeverAuthorizesChangedFileContents()
    {
        var cache = new ManagedImageCache(_root);
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[40], 4096, default));
        var directory = cache.Under("Cache", "Images", "Icons", "Packages", First);
        var image = Path.Combine(directory, new string('C', 64) + ".ico");
        File.WriteAllBytes(image, new byte[200]);
        Assert.Throws<IOException>(() => cache.Read(image, 100));
        using (cache.Lease(directory))
            Assert.False(cache.PublishIconPackage(First, Payload, First, new byte[40], 4096, default));
        Assert.True(cache.PublishIconPackage(First, Payload, First, new byte[40], 4096, default));
        Assert.Equal(Payload[Path.GetFileName(image)], cache.Read(image, 100));
        Assert.Equal(160L, IconBytes(cache));
    }

    [Fact]
    public void EvictionLeavesHeadroomSoSubsequentPublishesAvoidRepeatedCensuses()
    {
        var cache = new ManagedImageCache(_root);
        const long limit = 2L * 1024 * 1024;
        var frameBytes = new byte[128 * 1024];
        var manifest = System.Text.Encoding.UTF8.GetBytes("{\"Format\":3}");
        for (var index = 0; index < 15; index++)
        {
            var key = ManagedImageCache.Key("headroom-pkg-" + index);
            var mapKey = ManagedImageCache.Key("headroom-map-" + index);
            var payload = new Dictionary<string, byte[]>
            {
                [new string('C', 64) + ".png"] = frameBytes,
                ["manifest.json"] = manifest,
            };
            var mapping = System.Text.Encoding.UTF8.GetBytes($"{{\"Format\":3,\"PackageKey\":\"{key}\"}}");
            Assert.True(cache.PublishIconPackage(key, payload, mapKey, mapping, limit, default));
            Directory.SetLastAccessTimeUtc(cache.Under("Cache", "Images", "Icons", "Packages", key), DateTime.UtcNow.AddMinutes(-20 + index));
        }

        // Cross into the near-capacity zone to trigger proactive headroom eviction.
        var triggerKey = ManagedImageCache.Key("headroom-trigger");
        var triggerMap = ManagedImageCache.Key("headroom-trigger-map");
        var triggerPayload = new Dictionary<string, byte[]>
        {
            [new string('C', 64) + ".png"] = frameBytes,
            ["manifest.json"] = manifest,
        };
        Assert.True(cache.PublishIconPackage(triggerKey, triggerPayload, triggerMap,
            System.Text.Encoding.UTF8.GetBytes($"{{\"Format\":3,\"PackageKey\":\"{triggerKey}\"}}"), limit, default));
        var censusesAfterEviction = cache.IconBudgetCensusCount;

        // Next small publishes must hit the in-memory fast path with zero additional disk censuses.
        var smallPayload = new Dictionary<string, byte[]>
        {
            [new string('D', 64) + ".png"] = new byte[8 * 1024],
            ["manifest.json"] = manifest,
        };
        for (var index = 0; index < 8; index++)
        {
            var key = ManagedImageCache.Key("fast-pkg-" + index);
            var mapKey = ManagedImageCache.Key("fast-map-" + index);
            Assert.True(cache.PublishIconPackage(key, smallPayload, mapKey,
                System.Text.Encoding.UTF8.GetBytes($"{{\"Format\":3,\"PackageKey\":\"{key}\"}}"), limit, default));
        }
        Assert.Equal(censusesAfterEviction, cache.IconBudgetCensusCount);
        Assert.True(IconBytes(cache) <= limit);
    }

    [Fact]
    public void OrphanPackagesAreEvictedBeforeLiveJsonMappings()
    {
        var cache = new ManagedImageCache(_root);
        const long limit = 2L * 1024 * 1024;
        var manifest = System.Text.Encoding.UTF8.GetBytes("{\"Format\":3}");

        // Publish one live package + JSON mapping with an old LastAccessTimeUtc.
        var liveKey = ManagedImageCache.Key("live-pkg");
        var liveMapKey = ManagedImageCache.Key("live-map");
        var livePayload = new Dictionary<string, byte[]>
        {
            [new string('A', 64) + ".png"] = new byte[64 * 1024],
            ["manifest.json"] = manifest,
        };
        Assert.True(cache.PublishIconPackage(liveKey, livePayload, liveMapKey,
            System.Text.Encoding.UTF8.GetBytes($"{{\"Format\":3,\"PackageKey\":\"{liveKey}\"}}"), limit, default));
        var liveMapPath = cache.Under("Cache", "Images", "Icons", "Mappings", liveMapKey + ".json");
        var livePkgDir = cache.Under("Cache", "Images", "Icons", "Packages", liveKey);
        File.SetLastAccessTimeUtc(liveMapPath, DateTime.UtcNow.AddDays(-30));
        Directory.SetLastAccessTimeUtc(livePkgDir, DateTime.UtcNow.AddDays(-29));

        // Seed unreferenced orphan packages with NEWER timestamps that push usage into the near-capacity zone.
        var orphanDirs = new List<string>();
        for (var index = 0; index < 15; index++)
        {
            var orphanKey = ManagedImageCache.Key("orphan-pkg-" + index);
            var orphanDir = cache.Under("Cache", "Images", "Icons", "Packages", orphanKey);
            Directory.CreateDirectory(orphanDir);
            File.WriteAllBytes(Path.Combine(orphanDir, new string('E', 64) + ".png"), new byte[128 * 1024]);
            File.WriteAllBytes(Path.Combine(orphanDir, "manifest.json"), manifest);
            Directory.SetLastAccessTimeUtc(orphanDir, DateTime.UtcNow);
            orphanDirs.Add(orphanDir);
        }

        // Reopen cache (simulating app restart with an orphan-filled disk cache):
        // first publish runs census + cleanup, sweeping orphans while the live mapping and package survive.
        var reopened = new ManagedImageCache(_root);
        var nextKey = ManagedImageCache.Key("next-pkg");
        var nextMapKey = ManagedImageCache.Key("next-map");
        Assert.True(reopened.PublishIconPackage(nextKey, livePayload, nextMapKey,
            System.Text.Encoding.UTF8.GetBytes($"{{\"Format\":3,\"PackageKey\":\"{nextKey}\"}}"), limit, default));

        Assert.True(File.Exists(liveMapPath));
        Assert.True(Directory.Exists(livePkgDir));
        Assert.All(orphanDirs, dir => Assert.False(Directory.Exists(dir)));
        Assert.True(IconBytes(reopened) < limit / 2);
    }

    private static long IconBytes(ManagedImageCache cache) => Directory.GetFiles(cache.Under("Cache", "Images", "Icons"),
        "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length);

    public void Dispose()
    {
        var expected = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(_root).StartsWith(expected, StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid test root.");
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
