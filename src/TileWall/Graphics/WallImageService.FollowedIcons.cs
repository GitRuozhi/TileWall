using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TileWall.Core.Entries;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Shell.Interop;

namespace TileWall.Graphics;

public sealed partial class WallImageService
{
    internal static IEnumerable<string> IconDependencyPaths(FollowedIconSource source)
    {
        if (source.Kind == FollowedIconKind.Package) yield break;
        yield return source.Source;
        if (source.Resource is { } resource) yield return resource;
        if (source.BackingFiles is { } files)
            foreach (var path in files.Split('\n', StringSplitOptions.RemoveEmptyEntries)) yield return path;
    }

    internal static string? ObserveFollowedIcon(FollowedIconSource source)
    {
        try
        {
            if (source.Kind == FollowedIconKind.Package)
            {
                var registration = PackageRegistrationStamp(source.Source);
                return registration is null or "package-registration-unavailable"
                    ? null : ObservationHash(registration + "|theme-dual-v2");
            }
            var paths = IconDependencyPaths(source).Distinct(StringComparer.OrdinalIgnoreCase);
            var stamps = paths.Select(PeIconResourceReader.ResourceFileStamp);
            return ObservationHash(string.Join("\n", stamps.Prepend(CultureInfo.CurrentUICulture.Name)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }

    private static string ObservationHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool IsFollowObservationCurrent(FollowedIconSource source) =>
        source.Observation is { } observed && ObserveFollowedIcon(source) == observed;

    private bool ConfirmFollowedIconDependencies(FollowedIconSource observed)
    {
        if (!IsFollowObservationCurrent(observed)) return false;
        var rechecked = ResolveFollowedIconSource(observed);
        return rechecked == observed && IsFollowObservationCurrent(observed);
    }

    internal string? ResolvePreferredShortcutIconSource(WallMember member, string? entryOrTarget)
    {
        var entry = NormalizePath(entryOrTarget);
        var source = NormalizePath(member.SourceShortcutPath);
        if (entry is null || source is null ||
            string.Equals(entry, source, StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith(@"\\", StringComparison.Ordinal) ||
            !IsShortcut(entry) || !IsShortcut(source) ||
            !string.Equals(Path.GetExtension(entry), Path.GetExtension(source), StringComparison.OrdinalIgnoreCase))
            return entryOrTarget;
        try
        {
            if (!File.Exists(entry) || !File.Exists(source)) return entryOrTarget;
            _ = PeIconResourceReader.ResourceFileStamp(source);
            if (Path.GetExtension(entry).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                var managed = _links.Read(entry);
                var live = _links.Read(source);
                if (string.IsNullOrWhiteSpace(managed.TargetPath) || string.IsNullOrWhiteSpace(live.TargetPath))
                    return entryOrTarget;
                if (!string.Equals(NormalizePath(managed.TargetPath), NormalizePath(live.TargetPath), StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(managed.Arguments ?? string.Empty, live.Arguments ?? string.Empty, StringComparison.Ordinal))
                    return entryOrTarget;
                return source;
            }
            if (Path.GetExtension(entry).Equals(".url", StringComparison.OrdinalIgnoreCase))
            {
                var managedUrl = UrlShortcut.ReadUrlLine(File.ReadAllBytes(entry));
                var liveUrl = UrlShortcut.ReadUrlLine(File.ReadAllBytes(source));
                if (!string.IsNullOrWhiteSpace(managedUrl) &&
                    string.Equals(managedUrl, liveUrl, StringComparison.OrdinalIgnoreCase))
                    return source;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or COMException or NotSupportedException or InvalidDataException)
        { }
        return entryOrTarget;
    }

    private FollowedIconSource? VerifySelectedFollowedSource(WallMember member, string? entry,
        FollowedIconSource? selected)
    {
        if (selected is null) return null;
        try
        {
            if (selected.Kind == FollowedIconKind.Resource && NormalizePath(entry) is { } entryPath &&
                IsShortcut(entryPath))
            {
                var shortcut = NormalizePath(member.SourceShortcutPath) is { } original && IsShortcut(original) &&
                    string.Equals(entryPath, original, StringComparison.OrdinalIgnoreCase) ? original : entryPath;
                var declaration = ReadFollowedShortcut(shortcut);
                if (string.Equals(declaration.Path, selected.Resource, StringComparison.OrdinalIgnoreCase) &&
                    declaration.Index == selected.ResourceIndex)
                {
                    // Follow the external original only when its current declaration independently
                    // matches the authorized managed copy. Otherwise keep the actual selected file.
                    if (NormalizePath(member.SourceShortcutPath) is { } source && IsShortcut(source) &&
                        !string.Equals(source, shortcut, StringComparison.OrdinalIgnoreCase) &&
                        ReadFollowedShortcut(source) == declaration) shortcut = source;
                    selected = selected with { Kind = FollowedIconKind.Shortcut, Source = shortcut };
                }
            }
            return ResolveFollowedIconSource(selected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or COMException or NotSupportedException)
        { return null; }
    }

    private static bool IsShortcut(string path) => Path.GetExtension(path).ToUpperInvariant() is ".LNK" or ".URL";

    private (string? Path, int? Index) ReadFollowedShortcut(string path)
    {
        var stamp = PeIconResourceReader.ResourceFileStamp(path);
        if (new FileInfo(path).Length is < 1 or > EntryObservation.MaximumBytes)
            throw new IOException("Invalid icon shortcut size.");
        (string? Path, int? Index) descriptor;
        if (Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase))
            descriptor = ReadUrlIconLocation(path);
        else
        {
            var fields = _links.Read(path);
            descriptor = (NormalizePath(fields.IconPath), fields.IconIndex);
        }
        if (PeIconResourceReader.ResourceFileStamp(path) != stamp)
            throw new IOException("Icon shortcut changed while reading its declaration.");
        return (NormalizePath(descriptor.Path), descriptor.Index ?? 0);
    }

    private FollowedIconSource? ResolveFollowedIconSource(FollowedIconSource source)
    {
        if (source.Kind != FollowedIconKind.Package)
        {
            var path = NormalizePath(source.Source);
            if (path is null || path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var shortcut = source.Kind == FollowedIconKind.Shortcut;
            if (shortcut && !IsShortcut(path) || source.Kind == FollowedIconKind.Executable &&
                !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return null;
            var (resource, index) = shortcut ? ReadFollowedShortcut(path) : (path, source.ResourceIndex);
            if (resource is null || resource.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            source = source with
            {
                Source = path,
                Resource = resource,
                ResourceIndex = index,
                BackingFiles = string.Join("\n", PeIconResourceReader.ResourceBackingFiles(resource)),
            };
        }
        return ObserveFollowedIcon(source) is { } stamp ? source with { Observation = stamp } : null;
    }

    internal Task<PreparedAutomaticIconSeries?> RefreshFollowedIconSeriesAsync(WallMember member,
        FollowedIconSource source, int width, int height, CancellationToken token) =>
        StartImageRequest<PreparedAutomaticIconSeries?>(ct =>
            RunDetachableAsync(inner => PrepareFollowedIconAsync(member, source, width, height, inner), ct), token, null);

    internal Task<PreparedAutomaticIconSeries?> RefreshLegacyPackageDualThemeAsync(WallMember member,
        string? managedEntryPath, int width, int height, CancellationToken token) =>
        StartImageRequest<PreparedAutomaticIconSeries?>(ct => RunDetachableAsync(async inner =>
        {
            var target = ResolveLegacyPackageIconTarget(member, managedEntryPath);
            if (target is null) return null;
            var source = new FollowedIconSource(FollowedIconKind.Package, target);
            return await PrepareFollowedIconAsync(member, source, width, height, inner).ConfigureAwait(false);
        }, ct), token, null);

    private string? ResolveLegacyPackageIconTarget(WallMember member, string? managedEntryPath)
    {
        if (member.ResourceOrigin == MemberResourceOrigin.Package) return null;
        if (VerifiedPackageIconTarget(managedEntryPath, member) is { } verified)
            return verified;
        if (member.TargetInput is { } input &&
            input.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase) &&
            PackagedAppIdentity(input) is not null)
            return input;
        if (member.Images.IconSeries?.Identity is { } id && id.StartsWith("package:", StringComparison.Ordinal))
        {
            var rest = id["package:".Length..];
            var colon = rest.IndexOf(':');
            var appId = colon > 0 ? rest[..colon] : rest;
            if (PackagedAppIdentity(appId) is { } parsed)
                return "shell:AppsFolder\\" + parsed.AppId;
        }
        if (member.TargetInput is { } uriInput &&
            Uri.TryCreate(uriInput, UriKind.Absolute, out var uri) &&
            !uri.IsFile && uri.Scheme is not ("http" or "https"))
        {
            var facts = ProtocolAssociationReader(uri.Scheme);
            if (facts.AppUserModelId is { } protocolAppId && PackagedAppIdentity(protocolAppId) is { } parsedProtocol)
                return "shell:AppsFolder\\" + parsedProtocol.AppId;
        }
        return null;
    }

    private async Task<PreparedAutomaticIconSeries?> PrepareFollowedIconAsync(WallMember member,
        FollowedIconSource source, int width, int height, CancellationToken token)
    {
        if (ResolveFollowedIconSource(source) is not { } observed) return null;
        var resourcePrefix = observed.Kind switch
        {
            FollowedIconKind.Shortcut => "shortcut-resource:",
            FollowedIconKind.Executable => "exe-resource:",
            _ => "shell-resource:",
        };
        var selected = observed.Kind == FollowedIconKind.Package
            ? SelectIconSeries(await CollectPackagedIconSeriesAsync(observed.Source, 0, token).ConfigureAwait(false), width, height)
            : await ReadFollowedResourceAsync(observed.Resource!, observed.ResourceIndex, width, height, token, resourcePrefix).ConfigureAwait(false);
        if (selected is null || !IsFollowObservationCurrent(observed)) return null;
        var prepared = await FreezeAutomaticIconSeriesAsync(member, selected, width, height, token).ConfigureAwait(false);
        return ConfirmFollowedIconDependencies(observed) ? prepared with
        {
            FollowedIcon = observed,
            SourceStillCurrent = () => IsFollowObservationCurrent(observed),
        } : null;
    }

    private async Task<IconCandidateSeries?> ReadFollowedResourceAsync(string path, int? index, int width, int height,
        CancellationToken token, string identityPrefix = "resource:")
    {
        var iconPath = index is null ? null : path;
        var dependency = NativeIconDependency(path, iconPath, index);
        if (dependency is null) return null;
        var package = await NativePackageAsync(path, iconPath, index, dependency, exactResource: true)
            .WaitAsync(token).ConfigureAwait(false);
        if (package.Group is not { } group || package.Frames.Count == 0 ||
            NativeIconDependency(path, iconPath, index) != dependency) return null;
        return SelectIconSeries([new IconCandidateSeries(
            $"{identityPrefix}{path}:{group.ResourceId}:{group.ResourceName}:{group.LanguageId}", 0,
            package.Frames.OrderByDescending(frame => frame.Native.BitsPerPixel).Select(frame => frame.Decoded).ToArray())],
            width, height);
    }

    internal Task<PreparedAutomaticIconSeries?> PrepareSystemRecycleBinIconAsync(bool full, CancellationToken token) =>
        StartImageRequest<PreparedAutomaticIconSeries?>(ct => RunDetachableAsync(async inner =>
        {
            var location = ProtocolIconLocation(new(null, null, null, SystemRecycleBin.StateIcon(full)));
            var selected = location?.Path is { } path
                ? await ReadFollowedResourceAsync(path, location.Index, 128, 128, inner, "shell-resource:").ConfigureAwait(false) : null;
            if (selected is null)
            {
                var frames = ShellIconPixels.ReadSeries(SystemRecycleBin.ParsingName)
                    .Select(frame => new Prepared(WallImageStatus.Loaded, frame.Pixels, frame.Width, frame.Height, "RecycleBin"))
                    .ToArray();
                selected = SelectIconSeries([new IconCandidateSeries("shell:recycle-bin:" + full, 0, frames)], 128, 128);
            }
            return selected is null ? null : await FreezeAutomaticIconSeriesAsync(
                new TileMember { Id = "system-recycle-bin", LocalBounds = new(0, 0, 1, 1) }, selected, 128, 128, inner)
                .ConfigureAwait(false);
        }, ct), token, null);
}
