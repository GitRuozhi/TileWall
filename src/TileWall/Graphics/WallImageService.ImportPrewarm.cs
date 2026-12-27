using System.Runtime.InteropServices;
using System.Text.Json;

namespace TileWall.Graphics;

public sealed partial class WallImageService
{
    internal Task<bool> PrewarmImportSourceIconAsync(string source, int edge, CancellationToken ct) =>
        StartImageRequest(token => RunDetachableAsync(async inner =>
        {
            try
            {
                inner.ThrowIfCancellationRequested();
                var packageTarget = VerifiedPackageIconTarget(source, member: null);
                var snapshot = AutomaticSourceStamp(source, packageTarget);
                if (!snapshot.CacheAllowed || snapshot.Stamp is null) return false;
                var key = AutomaticPixelKey(snapshot.Stamp, edge, edge);
                if (TryGetCached(key, out _) || HasAutomaticPixelPackage(key, snapshot.Stamp)) return true;
                var prepared = await PrepareAutomaticSharedAsync(source, edge, edge, snapshot, inner).ConfigureAwait(false);
                return prepared.Pixels is not null && AutomaticSourceStamp(source, packageTarget) == snapshot &&
                    VerifiedPackageIconTarget(source, member: null) == packageTarget;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or
                ArgumentException or InvalidOperationException or NotSupportedException) { return false; }
        }, token), ct, false);

    private bool HasAutomaticPixelPackage(string key, string stamp)
    {
        if (_disk is not { } disk) return false;
        var mappingPath = disk.Under("Cache", "Images", "Icons", "Mappings", key + ".json");
        if (!File.Exists(mappingPath)) return false;
        try
        {
            var map = JsonSerializer.Deserialize<AutomaticDiskMapping>(disk.Read(mappingPath, 128 * 1024), CacheJson);
            if (map is not { Format: 6, PackageKey.Length: 64, PixelsSha256.Length: 64 } || map.Stamp != stamp ||
                !map.PackageKey.All(Uri.IsHexDigit) || !map.PixelsSha256.All(Uri.IsHexDigit)) return false;
            var directory = disk.Under("Cache", "Images", "Icons", "Packages", map.PackageKey);
            var path = Path.Combine(directory, map.PixelsSha256 + ".pixels");
            disk.Guard(path);
            return File.Exists(path) && File.Exists(Path.Combine(directory, "manifest.json"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return false; }
    }

    private static string AutomaticPixelKey(string? stamp, int width, int height, bool darkTheme = true) =>
        ManagedImageCache.Key(darkTheme
            ? $"automatic-v9|{stamp}|{width}x{height}|BGRA8-premultiplied"
            : $"automatic-v9|{stamp}|{width}x{height}|light|BGRA8-premultiplied");
}
