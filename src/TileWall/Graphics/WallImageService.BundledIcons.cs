using System.Security.Cryptography;
using TileWall.Core.Imaging;
using TileWall.Core.Storage;
using TileWall.Shell.Interop;

namespace TileWall.Graphics;

internal enum BundledFallbackIcon { File, Folder, Website, Unknown }

public sealed partial class WallImageService
{
    private static readonly IReadOnlyDictionary<BundledFallbackIcon, (string File, string Sha256)> GenericFallbackAssets =
        new Dictionary<BundledFallbackIcon, (string File, string Sha256)>
        {
            [BundledFallbackIcon.File] = ("file.png", "0B366279FA3DBCEA09E6444E33110BB8F2AE5037CDF293ABD533145418412EAB"),
            [BundledFallbackIcon.Folder] = ("folder.png", "21139101E15ED2A87DAD01E25F4186E64B9CBD471F842131BAF4180FC998BCDE"),
            [BundledFallbackIcon.Website] = ("website.png", "2192C1E7251597CC7308B26A03430380A0C6EE8B239FD6D28433FE566FEBE1BF"),
            [BundledFallbackIcon.Unknown] = ("unknown.png", "D87C8050F7F1A1B9CF9B706577BB198EC67369241767D6BF0EDD7C8B6BC5B109"),
        };

    private static readonly IReadOnlyDictionary<BundledFallbackIcon, (string File, string Sha256)> GenericLightFallbackAssets =
        new Dictionary<BundledFallbackIcon, (string File, string Sha256)>
        {
            [BundledFallbackIcon.File] = ("file-light.png", "FE093A28C67FDAF2AD16D6D30E7435F9AD27BCAEECE88B161C2B7B1C89C05DE4"),
            [BundledFallbackIcon.Folder] = ("folder-light.png", "938493034814975D6F1FD749ABA5919C2A4B1F9BDFFDF3B92248D42CA855C154"),
            [BundledFallbackIcon.Website] = ("website-light.png", "16271D2193B4F20593D5B6526F1BDF2FF749140B5478985365768DB56A7239C9"),
            [BundledFallbackIcon.Unknown] = ("unknown-light.png", "1B93446B86B29CA35884CCAF0564342D37B54DB7016E1D307B8479DEF9A9373F"),
        };

    internal bool HasBundledLightVariant(string? seriesIdentity) =>
        TryResolveBundledLightAsset(seriesIdentity, out _, out _, out _, out _, out _, out _);

    internal bool TryResolveBundledLightAsset(string? seriesIdentity, out string area, out string file,
        out string identity, out string expectedSha256, out int? sourceWidth, out int? sourceHeight)
    {
        area = file = identity = expectedSha256 = string.Empty;
        sourceWidth = sourceHeight = null;
        if (string.IsNullOrWhiteSpace(seriesIdentity)) return false;

        if (seriesIdentity.StartsWith("website:", StringComparison.Ordinal))
        {
            var host = seriesIdentity["website:".Length..];
            if (!WebsiteIconCatalog.TryGetByHost(host, out var match) || match.Light is not { } light)
                return false;
            if (light.Sha256.Length != 64 || !light.Sha256.All(Uri.IsHexDigit) || light.Width < 1 || light.Height < 1)
                return false;
            area = "Websites";
            file = light.RelativePath;
            identity = "website-light:" + match.Id;
            expectedSha256 = light.Sha256;
            sourceWidth = light.Width;
            sourceHeight = light.Height;
            return true;
        }

        if (seriesIdentity.StartsWith("system:", StringComparison.Ordinal))
        {
            var target = seriesIdentity["system:".Length..];
            if (!SystemIconCatalog.TryGet(target, null, out var asset))
            {
                var path = NormalizePath(target);
                if (path is null || !SystemIconCatalog.TryGet(path, SystemIconHostPaths(), out asset))
                    if (!SystemIconCatalog.TryGetById(target, out asset)) return false;
            }
            if (asset.LightRelativePath is not { } lightFile || asset.LightSha256 is not { } lightSha ||
                lightSha.Length != 64 || !lightSha.All(Uri.IsHexDigit) || asset.Width < 1 || asset.Height < 1)
                return false;
            area = "System";
            file = lightFile;
            identity = "system-light:" + asset.Id;
            expectedSha256 = lightSha;
            sourceWidth = asset.Width;
            sourceHeight = asset.Height;
            return true;
        }

        if (seriesIdentity.StartsWith("generic:", StringComparison.Ordinal))
        {
            var name = seriesIdentity["generic:".Length..];
            if (!Enum.TryParse<BundledFallbackIcon>(name, ignoreCase: true, out var kind) ||
                !GenericLightFallbackAssets.TryGetValue(kind, out var asset))
                return false;
            area = "Generic";
            file = asset.File;
            identity = "placeholder-light-" + kind.ToString().ToLowerInvariant();
            expectedSha256 = asset.Sha256;
            sourceWidth = 512;
            sourceHeight = 512;
            return true;
        }

        return false;
    }

    internal async Task<PreparedMediaAsset?> TryPrepareBundledLightMediaAssetAsync(string? seriesIdentity,
        CancellationToken ct)
    {
        if (!TryResolveBundledLightAsset(seriesIdentity, out var area, out var file, out _, out var expectedSha256,
                out var sourceWidth, out var sourceHeight))
            return null;
        try
        {
            var assetRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "FallbackIcons"));
            var path = Path.GetFullPath(Path.Combine(assetRoot, area, file));
            if (!path.StartsWith(assetRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(path))
                return null;
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (bytes.Length is < 1 || bytes.Length > TileWall.Core.Storage.PreparedMediaAsset.MaximumBytes ||
                !StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expectedSha256))
                return null;
            return TileWall.Core.Storage.PreparedMediaAsset.FromVerifiedImage(bytes, ".png");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Loads a generic first-party placeholder through the shared decoder and derived cache.</summary>
    private Task<Prepared?> TryPrepareBundledFallbackAsync(BundledFallbackIcon icon, int width, int height,
        CancellationToken ct)
    {
        if (!GenericFallbackAssets.TryGetValue(icon, out var asset)) return Task.FromResult<Prepared?>(null);
        return TryPrepareBundledFileAsync("Generic", asset.File, "placeholder-" + icon.ToString().ToLowerInvariant(),
            asset.Sha256, width, height, ct);
    }

    /// <summary>Prepares a verified offline website logo using the shared puzzle decoder and cache.</summary>
    private async Task<Prepared?> TryPrepareBundledWebsiteAsync(Uri uri, int width, int height,
        CancellationToken ct)
    {
        if (!WebsiteIconCatalog.TryGet(uri, out var match)) return null;
        var asset = match.Default;
        if (asset.Sha256.Length != 64 || !asset.Sha256.All(Uri.IsHexDigit) ||
            asset.Width < 1 || asset.Height < 1)
            return UnavailableWebsiteIcon(match.Id);

        ct.ThrowIfCancellationRequested();
        return await TryPrepareBundledFileAsync("Websites", asset.RelativePath, "website:" + match.Id,
            asset.Sha256, width, height, ct, asset.Width, asset.Height).ConfigureAwait(false)
            ?? UnavailableWebsiteIcon(match.Id);
    }

    private static Prepared UnavailableWebsiteIcon(string id) =>
        new(WallImageStatus.Fallback, null, 0, 0, "BundledWebsiteUnavailable:" + id) { CacheAllowed = false };

    private async Task<Prepared?> TryPrepareBundledSystemAsync(string? target, int width, int height,
        CancellationToken ct)
    {
        if (!SystemIconCatalog.TryGet(target, null, out var asset))
        {
            var path = NormalizePath(target);
            if (path is null || !SystemIconCatalog.TryGet(path, SystemIconHostPaths(), out asset)) return null;
        }
        if (asset.Sha256.Length != 64 || !asset.Sha256.All(Uri.IsHexDigit) ||
            asset.Width < 1 || asset.Height < 1)
            return new Prepared(WallImageStatus.Fallback, null, 0, 0, "BundledSystemUnavailable:" + asset.Id) { CacheAllowed = false };
        var prepared = await TryPrepareBundledFileAsync("System", asset.RelativePath, "system:" + asset.Id,
            asset.Sha256, width, height, ct, asset.Width, asset.Height).ConfigureAwait(false);
        // The native failure may be temporary even while this bundled image is
        // valid. Keep decoded asset reuse, but retry native on the next request.
        return (prepared ?? new Prepared(WallImageStatus.Fallback, null, 0, 0,
            "BundledSystemUnavailable:" + asset.Id)) with { CacheAllowed = false };
    }

    private static SystemIconPaths SystemIconHostPaths() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        new Dictionary<string, string?>
        {
            ["desktop"] = KnownFolderPaths.Desktop, ["documents"] = KnownFolderPaths.Documents,
            ["downloads"] = KnownFolderPaths.Downloads,
            ["profile"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ["pictures"] = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            ["music"] = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            ["videos"] = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            ["fonts"] = Environment.GetFolderPath(Environment.SpecialFolder.Fonts),
            ["startup"] = Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            ["tools"] = Environment.GetFolderPath(Environment.SpecialFolder.AdminTools),
        });

    private async Task<Prepared?> TryPrepareBundledFileAsync(string area, string file, string identity,
        string expectedSha256, int width, int height, CancellationToken ct, int? sourceWidth = null, int? sourceHeight = null)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var assetRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "FallbackIcons"));
            var path = Path.GetFullPath(Path.Combine(assetRoot, area, file));
            if (!path.StartsWith(assetRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(path))
                return null;
            // The manifest's digest is authoritative. A length/mtime memo must
            // not retain a bad digest after a repaired bundled file, and this
            // read lease keeps verification and decoding on the same payload.
            using var original = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (original.Length is < 1 || original.Length > TileWall.Core.Storage.PreparedMediaAsset.MaximumBytes ||
                !StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(SHA256.HashData(original)), expectedSha256))
                return null;

            var budget = new PuzzleDecodeBudget(MemberImagePurpose.Content, width, height, true, int.MaxValue, 512, false);
            var cacheIdentity = identity.StartsWith("website:", StringComparison.Ordinal) || identity.StartsWith("website-light:", StringComparison.Ordinal)
                ? "website-icon:" + identity + ":" + WebsiteIconCatalog.VersionStamp
                : identity.StartsWith("system:", StringComparison.Ordinal) || identity.StartsWith("system-light:", StringComparison.Ordinal)
                    ? "system-icon:" + identity + ":" + SystemIconCatalog.VersionStamp
                    : "fallback-icon:" + identity;
            var decoded = await PreparePuzzleAsync(path, budget, ct,
                identityPath: cacheIdentity, contentHash: expectedSha256).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (decoded.Pair?.Sharp is not { } sharp) return null;
            if (sourceWidth is not null && sharp.SourceWidth != sourceWidth ||
                sourceHeight is not null && sharp.SourceHeight != sourceHeight ||
                !BundledPixelsVisible(sharp.BgraPremultiplied.Span)) return null;

            var dimensions = sourceWidth is null || sourceHeight is null
                ? $"{sharp.SourceWidth}x{sharp.SourceHeight}"
                : $"{sourceWidth.Value}x{sourceHeight.Value}";
            return new(WallImageStatus.Fallback, sharp.BgraPremultiplied.ToArray(), sharp.Width, sharp.Height,
                $"BundledIcon:{identity}:{dimensions}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    private static bool BundledPixelsVisible(ReadOnlySpan<byte> pixels)
    {
        for (var index = 3; index < pixels.Length; index += 4)
            if (pixels[index] != 0) return true;
        return false;
    }
}
