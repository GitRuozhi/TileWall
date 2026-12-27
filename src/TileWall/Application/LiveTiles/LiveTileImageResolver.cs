using System.Runtime.InteropServices;
using TileWall.Core.Shell;
using Windows.Management.Deployment;

namespace TileWall.ApplicationModel.LiveTiles;

/// <summary>Safely resolves package/AppData image references for Live Tile bindings without remote fetches or path traversal.</summary>
internal static class LiveTileImageResolver
{
    private static readonly string[] AllowedImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp"];
    private static readonly string[] ScaleQualifiers = [".scale-200", ".scale-150", ".scale-125", ".scale-100", ".scale-400"];

    internal static string? TryResolveLocalImagePath(string appIdentity, string? sourceUri)
    {
        if (string.IsNullOrWhiteSpace(sourceUri)) return null;
        var trimmed = sourceUri.Trim();

        // Strictly reject remote URLs and UNC network shares.
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            return null;

        var familyName = MemberContextMenuRules.TryExtractPackageFamilyName(appIdentity);

        if (trimmed.StartsWith("ms-appx://", StringComparison.OrdinalIgnoreCase))
        {
            if (familyName is null) return null;
            var relative = ExtractAppxRelativePath(trimmed);
            if (relative is null) return null;
            var installRoot = TryFindPackageInstallRoot(familyName);
            return installRoot is null ? null : TryResolveUnderRoot(installRoot, relative, tryScaleVariants: true);
        }

        if (trimmed.StartsWith("ms-appdata://", StringComparison.OrdinalIgnoreCase))
        {
            if (familyName is null) return null;
            if (!TryExtractAppDataPath(trimmed, out var folderName, out var relative)) return null;
            var appDataRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Packages", familyName, folderName);
            return TryResolveUnderRoot(appDataRoot, relative, tryScaleVariants: false);
        }

        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri) || !fileUri.IsFile || fileUri.IsUnc)
                return null;
            trimmed = fileUri.LocalPath;
        }

        if (Path.IsPathFullyQualified(trimmed))
        {
            // Only allow local file paths inside the target app's package/AppData roots or user's Windows Notifications/Temp caches.
            if (familyName is not null)
            {
                var installRoot = TryFindPackageInstallRoot(familyName);
                if (installRoot is not null && IsContainedNoReparse(installRoot, trimmed))
                    return IsValidImageFile(trimmed) ? Path.GetFullPath(trimmed) : null;

                var pkgData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Packages", familyName);
                if (IsContainedNoReparse(pkgData, trimmed))
                    return IsValidImageFile(trimmed) ? Path.GetFullPath(trimmed) : null;
            }
            var notificationsRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "Notifications");
            if (IsContainedNoReparse(notificationsRoot, trimmed))
                return IsValidImageFile(trimmed) ? Path.GetFullPath(trimmed) : null;
            return null;
        }

        // Plain relative path inside a packaged app's install root.
        if (familyName is not null)
        {
            var installRoot = TryFindPackageInstallRoot(familyName);
            if (installRoot is not null)
                return TryResolveUnderRoot(installRoot, trimmed, tryScaleVariants: true);
        }
        return null;
    }

    private static string? TryFindPackageInstallRoot(string familyName)
    {
        try
        {
            var matches = new PackageManager().FindPackagesForUser(string.Empty, familyName)
                .Where(p => !p.IsResourcePackage && !p.IsFramework &&
                    string.Equals(p.Id.FamilyName, familyName, StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToArray();
            if (matches.Length != 1) return null;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(matches[0].InstalledLocation.Path));
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? ExtractAppxRelativePath(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return null;
        var path = Uri.UnescapeDataString(parsed.AbsolutePath).TrimStart('/');
        return string.IsNullOrWhiteSpace(path) ? null : path.Replace('/', Path.DirectorySeparatorChar);
    }

    private static bool TryExtractAppDataPath(string uri, out string folderName, out string relative)
    {
        folderName = string.Empty;
        relative = string.Empty;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return false;
        var raw = Uri.UnescapeDataString(parsed.AbsolutePath).TrimStart('/');
        var slash = raw.IndexOf('/');
        if (slash <= 0 || slash >= raw.Length - 1) return false;
        var bucket = raw[..slash].ToLowerInvariant();
        folderName = bucket switch
        {
            "local" => "LocalState",
            "roaming" => "RoamingState",
            "temp" => "TempState",
            "localcache" => "LocalCache",
            _ => string.Empty,
        };
        if (folderName.Length == 0) return false;
        relative = raw[(slash + 1)..].Replace('/', Path.DirectorySeparatorChar);
        return !string.IsNullOrWhiteSpace(relative);
    }

    private static string? TryResolveUnderRoot(string root, string relative, bool tryScaleVariants)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return null;
        var cleaned = relative.Trim().TrimStart('\\', '/');
        if (cleaned.Length == 0 || cleaned.Contains("..", StringComparison.Ordinal)) return null;
        try
        {
            var candidate = Path.GetFullPath(Path.Combine(root, cleaned));
            if (IsContainedNoReparse(root, candidate) && IsValidImageFile(candidate))
                return candidate;

            if (tryScaleVariants)
            {
                var dir = Path.GetDirectoryName(candidate);
                var stem = Path.GetFileNameWithoutExtension(candidate);
                var ext = Path.GetExtension(candidate);
                if (!string.IsNullOrEmpty(dir) && !string.IsNullOrEmpty(stem) && !string.IsNullOrEmpty(ext))
                {
                    foreach (var qualifier in ScaleQualifiers)
                    {
                        var scaled = Path.Combine(dir, stem + qualifier + ext);
                        if (IsContainedNoReparse(root, scaled) && IsValidImageFile(scaled))
                            return scaled;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        return null;
    }

    private static bool IsContainedNoReparse(string root, string candidate)
    {
        try
        {
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var fullCandidate = Path.GetFullPath(candidate);
            if (!fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!File.Exists(fullCandidate)) return false;
            var current = fullCandidate;
            while (current.Length >= fullRoot.Length)
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return false;
                if (string.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase))
                    return true;
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsValidImageFile(string path)
    {
        var ext = Path.GetExtension(path);
        if (!AllowedImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return false;
        try
        {
            var length = new FileInfo(path).Length;
            return length is > 0 and <= 16 * 1024 * 1024;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
