using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using TileWall.Core.Wall;
using TileWall.Shell.Interop;
using Windows.Graphics.Imaging;

namespace TileWall.Graphics;

public sealed partial class WallImageService
{
    private const long NativeIconLimit = 128L * 1024 * 1024;
    private const long NativePackageMemoryLimit = 64L * 1024 * 1024;
    private const int NativePackageCountLimit = 32;
    private readonly Dictionary<string, NativePackageEntry> _nativePackages = new(StringComparer.Ordinal);
    private readonly LinkedList<NativePackageEntry> _nativePackageLru = new();
    private long _nativePackageBytes;
    private readonly SemaphoreSlim _nativeSlots = new(4, 4);
    private sealed record NativeIconFrame(PeIconFrame Native, byte[] Encoded, Prepared Decoded);
    private sealed record NativeIconPackage(PeIconGroup? Group, IReadOnlyList<NativeIconFrame> Frames,
        bool CacheEmpty, string? ResourcePath = null, string? Key = null, bool Complete = true);
    private sealed class NativePackageEntry(string key)
    {
        internal string Key { get; } = key;
        internal Task<NativeIconPackage> Work = null!;
        internal LinkedListNode<NativePackageEntry>? CacheNode;
        internal long Bytes;
    }
    private sealed record DiskIconFrame(uint ResourceId, uint LanguageId, int Width, int Height, int BitsPerPixel,
        int ColorCount, int Planes, string NativeSha256, string File, string FileSha256);
    private sealed record DiskIconManifest(int Format, string Key, uint GroupId, string? GroupName, uint LanguageId,
        bool Empty, IReadOnlyList<DiskIconFrame> Frames);
    private sealed record DiskIconMapping(int Format, string Dependency, string PackageKey);
    public string? SharedIconDirectory => _disk?.Under("Cache", "Images", "Icons", "Packages");

    public Task<string?> PrewarmPeIconsAsync(string sourcePath, string? targetPath, string? iconPath,
        int? iconIndex, string sourceSha256, string iconsDirectory, CancellationToken ct = default) =>
        StartImageRequest(token => PrewarmImportIconAsync(sourcePath, targetPath, iconPath, iconIndex,
            sourceSha256, token), ct, (string?)null);

    private async Task<string?> PrewarmImportIconAsync(string sourcePath, string? targetPath, string? iconPath,
        int? iconIndex, string sourceSha256, CancellationToken ct)
    {
        try
        {
            if (_disk is null || FileContentHash(sourcePath) != sourceSha256) return null;
            var policy = await Task.Run(() => ShellItemCatalog.IconLocation(sourcePath, 96), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(iconPath))
            {
                if (policy is { CanCache: false } or { CanReadResource: false }) return null;
                if (policy is { CanReadResource: true, Path: not null })
                { iconPath = policy.Path; iconIndex = policy.Index; }
            }
            var target = NormalizePath(targetPath) ?? NormalizePath(iconPath);
            if (target is null) return null;
            var dependency = NativeIconDependency(target, iconPath, iconIndex);
            if (dependency is null) return null;
            var resource = NormalizePath(iconPath) ?? target;
            int? resourceIndex = NormalizePath(iconPath) is null ? null : iconIndex ?? 0;
            var resourceDependency = NativeIconDependency(resource, resourceIndex is null ? null : resource, resourceIndex);
            if (resourceDependency is null) return null;
            var package = await NativePackageAsync(resource, resourceIndex is null ? null : resource, resourceIndex,
                resourceDependency, exactResource: true).WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return FileContentHash(sourcePath) == sourceSha256 &&
                dependency == NativeIconDependency(target, iconPath, iconIndex) ? package.Key : null;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or COMException)
        { return null; }
    }

    public Task<PuzzleFrameResult> LoadCachedIconFrameAsync(string iconsDirectory, string iconKey, int edge,
        CancellationToken ct = default) => LoadCachedIconFrameAsync(iconsDirectory, iconKey, edge, edge, ct);

    public Task<PuzzleFrameResult> LoadCachedIconFrameAsync(string iconsDirectory, string iconKey, int width, int height,
        CancellationToken ct = default) => StartImageRequest(token => LoadCachedIconFrameCoreAsync(iconsDirectory,
            iconKey, width, height, token), ct, new PuzzleFrameResult(null, WallImageStatus.Cancelled));

    private async Task<PuzzleFrameResult> LoadCachedIconFrameCoreAsync(string iconsDirectory, string key,
        int width, int height, CancellationToken ct)
    {
        if (_disk is not { } disk || SharedIconDirectory is not { } root ||
            !string.Equals(Path.GetFullPath(iconsDirectory), root, StringComparison.OrdinalIgnoreCase))
            return new(null, WallImageStatus.Fallback, "IconCacheMissing");
        try
        {
            using var lease = disk.Lease(Path.Combine(root, key));
            var manifest = ReadIconManifest(key);
            if (manifest is null) return new(null, WallImageStatus.Fallback, "IconCacheMissing");
            var group = new PeIconGroup(manifest.GroupId, manifest.GroupName, manifest.LanguageId,
                manifest.Frames.Select(frame => new PeIconFrame(frame.ResourceId, frame.LanguageId, frame.Width,
                    frame.Height, frame.BitsPerPixel, frame.ColorCount, frame.Planes, PeIconFrameFormat.Unknown,
                    ReadOnlyMemory<byte>.Empty, frame.NativeSha256)).ToArray());
            var chosen = PeIconResourceReader.SelectFrame(group, width, height);
            var frame = manifest.Frames.First(item => item.ResourceId == chosen!.ResourceId && item.NativeSha256 == chosen.Sha256);
            var path = Path.Combine(root, key, frame.File);
            var budget = new PuzzleDecodeBudget(MemberImagePurpose.Content, width, height, true, int.MaxValue, 512, false);
            var result = await LoadImageFileFrameAsync(path, budget, ct, "automatic:shared-icon:" + key, frame.FileSha256);
            return result.Frame is { } loaded && (loaded.SourcePixels.Width != frame.Width || loaded.SourcePixels.Height != frame.Height)
                ? new(null, WallImageStatus.Invalid, "IconCacheDimensionsMismatch") : result;
        }
        catch (OperationCanceledException) { return new(null, WallImageStatus.Cancelled); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { return new(null, WallImageStatus.Invalid, ex.GetType().Name); }
    }

    private DiskIconManifest? ReadIconManifest(string key)
    {
        if (_disk is not { } disk || key.Length != 64 || !key.All(Uri.IsHexDigit)) return null;
        try
        {
            var directory = disk.Under("Cache", "Images", "Icons", "Packages", key);
            var manifest = JsonSerializer.Deserialize<DiskIconManifest>(disk.Read(Path.Combine(directory, "manifest.json"), int.MaxValue), CacheJson);
            // Old Empty manifests have no proof of a stable absence. Never import them.
            if (manifest is null || manifest.Format != 3 || manifest.Key != key || manifest.Empty ||
                manifest.Frames is not { Count: > 0 }) return null;
            foreach (var frame in manifest.Frames)
            {
                if (frame is null || frame.Width is < 1 or > 256 || frame.Height is < 1 or > 256 ||
                    frame.NativeSha256 is not { Length: 64 } || !frame.NativeSha256.All(Uri.IsHexDigit) ||
                    frame.FileSha256 is not { Length: 64 } || !frame.FileSha256.All(Uri.IsHexDigit) ||
                    frame.File != frame.NativeSha256 + ".ico" && frame.File != frame.NativeSha256 + ".png") return null;
                var path = Path.Combine(directory, frame.File);
                var bytes = disk.Read(path, int.MaxValue);
                if (Convert.ToHexString(SHA256.HashData(bytes)) != frame.FileSha256) return null;
            }
            return manifest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException) { return null; }
    }

    private async Task<NativeIconPackage?> ReadSharedNativePackageAsync(string dependency, CancellationToken token,
        ImageCandidateTrace? trace = null)
    {
        if (_disk is not { } disk) return null;
        try
        {
            var mapping = JsonSerializer.Deserialize<DiskIconMapping>(disk.Read(disk.Under("Cache", "Images", "Icons", "Mappings",
                ManagedImageCache.Key(dependency) + ".json"), 128 * 1024), CacheJson);
            if (mapping is null || mapping.Format != 3 || mapping.Dependency != dependency ||
                mapping.PackageKey is not { Length: 64 } || !mapping.PackageKey.All(Uri.IsHexDigit)) return null;
            var directory = disk.Under("Cache", "Images", "Icons", "Packages", mapping.PackageKey);
            using var lease = disk.Lease(directory);
            var manifest = ReadIconManifest(mapping.PackageKey);
            if (manifest is null) { disk.DiscardIconPackage(mapping.PackageKey); return null; }
            var native = new List<PeIconFrame>();
            foreach (var item in manifest.Frames)
            {
                token.ThrowIfCancellationRequested();
                PeIconFrame? single;
                if (item.File.EndsWith(".png", StringComparison.Ordinal))
                {
                    var bytes = disk.Read(Path.Combine(directory, item.File), int.MaxValue);
                    if (PeIconResourceReader.DetectFormat(bytes, item.Width, item.Height) != PeIconFrameFormat.Png) return null;
                    single = new(item.ResourceId, item.LanguageId, item.Width, item.Height, item.BitsPerPixel,
                        item.ColorCount, item.Planes, PeIconFrameFormat.Png, bytes, Convert.ToHexString(SHA256.HashData(bytes)));
                }
                else single = ReadExplicitIco(Path.Combine(directory, item.File), 0)?.Frames.SingleOrDefault();
                if (single is null || single.Width != item.Width || single.Height != item.Height || single.Sha256 != item.NativeSha256) return null;
                native.Add(single with { ResourceId = item.ResourceId, LanguageId = item.LanguageId });
            }
            var group = new PeIconGroup(manifest.GroupId, manifest.GroupName, manifest.LanguageId, native);
            IReadOnlyList<NativeIconFrame> frames;
            using (trace?.Measure("native.disk-decode-group")) frames = await DecodeIconGroupAsync(group, token).ConfigureAwait(false);
            return frames.Count == native.Count ? new(group, frames, false, Key: mapping.PackageKey) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException) { return null; }
    }

    private string? PublishSharedNativePackage(NativeIconPackage package, string dependency, CancellationToken token)
    {
        if (_disk is not { } disk || package.Group is null || package.Frames.Count == 0 || !package.Complete) return null;
        var group = package.Group;
        var key = ManagedImageCache.Key("native-resource-v6|" + PeIconResourceReader.ResourceDependencyStamp(package.ResourcePath) + "|" +
            group.ResourceId + "|" + group.ResourceName + "|" + group.LanguageId + "|" +
            string.Join("|", package.Frames.Select(frame => frame.Native.Sha256)));
        var frames = package.Frames.Select(frame => new DiskIconFrame(frame.Native.ResourceId, frame.Native.LanguageId,
            frame.Native.Width, frame.Native.Height, frame.Native.BitsPerPixel, frame.Native.ColorCount, frame.Native.Planes,
            frame.Native.Sha256, frame.Native.Sha256 + (frame.Native.Format == PeIconFrameFormat.Png ? ".png" : ".ico"),
            Convert.ToHexString(SHA256.HashData(frame.Encoded)))).ToArray();
        var manifest = new DiskIconManifest(3, key, group.ResourceId, group.ResourceName, group.LanguageId, false, frames);
        var payload = package.Frames.GroupBy(frame => frame.Native.Sha256, StringComparer.Ordinal)
            .ToDictionary(items => items.Key + (items.First().Native.Format == PeIconFrameFormat.Png ? ".png" : ".ico"),
                items => items.First().Encoded, StringComparer.Ordinal);
        payload.Add("manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest, CacheJson));
        var mapping = JsonSerializer.SerializeToUtf8Bytes(new DiskIconMapping(3, dependency, key), CacheJson);
        try
        {
            if (ReadIconManifest(key) is null) disk.DiscardIconPackage(key);
            return disk.PublishIconPackage(key, payload, ManagedImageCache.Key(dependency), mapping, NativeIconLimit, token) ? key : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return null; }
    }

    private static string? NativeIconDependency(string exe, string? iconPath, int? iconIndex, string? language = null)
    {
        var icon = NormalizePath(iconPath);
        var iconDependency = icon is not null ? PeIconResourceReader.ResourceDependencyStamp(icon)
            : string.IsNullOrWhiteSpace(iconPath) ? "none" : "invalid:" + iconPath;
        var target = string.Equals(icon, NormalizePath(exe), StringComparison.OrdinalIgnoreCase)
            ? iconDependency : PeIconResourceReader.ResourceDependencyStamp(exe);
        if (icon is null && !File.Exists(exe)) return null;
        return "native-icon-v6:" + (language ?? CultureInfo.CurrentUICulture.Name) + ":" + iconIndex + ":" + iconDependency + "|" + target;
    }
    private static PeIconGroup? ReadExplicitIco(string path, int? index)
    {
        // An ICO is one icon group with multiple size/depth frames, not multiple indexed groups.
        if (index is not (null or 0)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length < 22) return null;
            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt16() != 0 || reader.ReadUInt16() != 1) return null;
            var count = reader.ReadUInt16();
            if (count < 1 || stream.Length < 6 + count * 16) return null;
            var entries = new List<(int Width, int Height, int Colors, int Planes, int Bits, uint Bytes, uint Offset)>();
            long total = 0;
            for (var n = 0; n < count; n++)
            {
                var width = reader.ReadByte(); var height = reader.ReadByte(); var colors = reader.ReadByte();
                _ = reader.ReadByte(); var planes = reader.ReadUInt16(); var bits = reader.ReadUInt16();
                var bytes = reader.ReadUInt32(); var offset = reader.ReadUInt32();
                total += bytes;
                if (bytes < 1 ||
                    offset < 6 + count * 16 || (long)offset + bytes > stream.Length) return null;
                entries.Add((width == 0 ? 256 : width, height == 0 ? 256 : height, colors, planes, bits, bytes, offset));
            }
            var frames = new List<PeIconFrame>();
            foreach (var entry in entries)
            {
                stream.Position = entry.Offset;
                var bytes = reader.ReadBytes(checked((int)entry.Bytes));
                if (bytes.Length != entry.Bytes) return null;
                var format = PeIconResourceReader.DetectFormat(bytes, entry.Width, entry.Height);
                if (format == PeIconFrameFormat.Unknown) continue;
                frames.Add(new((uint)frames.Count + 1, 0, entry.Width, entry.Height, entry.Bits, entry.Colors,
                    entry.Planes, format, bytes, Convert.ToHexString(SHA256.HashData(bytes))));
            }
            return frames.Count == 0 ? null : new(0, null, 0, frames);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OverflowException)
        { return null; }
    }

    private static async Task<IReadOnlyList<NativeIconFrame>> DecodeIconGroupAsync(PeIconGroup? group, CancellationToken ct)
    {
        var frames = new List<NativeIconFrame>();
        if (group is not null)
            foreach (var frame in group.Frames)
            {
                ct.ThrowIfCancellationRequested();
                var decoded = await DecodeNativeFrameAsync(frame, group, ct).ConfigureAwait(false);
                if (decoded is not null) frames.Add(decoded);
            }
        return frames;
    }

    private Task<NativeIconPackage> NativePackageAsync(string exe, string? iconPath, int? iconIndex, string dependency,
        bool cacheAllowed = true, bool exactResource = false)
    {
        var producerKey = exactResource ? "exact:" + dependency : dependency;
        lock (_workGate)
        {
            if (_cacheStopping || _disposed)
                return Task.FromCanceled<NativeIconPackage>(new CancellationToken(true));
            // DONTCACHE may still name an independently persisted explicit icon.
            // Parse/decode it through the same bounded producer without touching
            // any reusable native result, mapping, or package.
            if (!cacheAllowed) return TrackCacheWork(ProduceNativePackageAsync(exe, iconPath, iconIndex, dependency, false, exactResource));
            if (_nativePackages.TryGetValue(producerKey, out var existing))
            {
                if (existing.CacheNode is { } node)
                {
                    _nativePackageLru.Remove(node);
                    _nativePackageLru.AddLast(node);
                }
                Interlocked.Increment(ref _nativePackageMemoryHits);
                return existing.Work;
            }
            var entry = new NativePackageEntry(producerKey);
            _nativePackages.Add(producerKey, entry);
            entry.Work = CompleteNativePackageAsync(entry, exe, iconPath, iconIndex, dependency, exactResource);
            return TrackCacheWork(entry.Work);
        }
    }

    private async Task<NativeIconPackage> CompleteNativePackageAsync(NativePackageEntry entry, string exe,
        string? iconPath, int? iconIndex, string dependency, bool exactResource)
    {
        long? retainedBytes = null;
        try
        {
            var package = await ProduceNativePackageAsync(exe, iconPath, iconIndex, dependency, true, exactResource)
                .ConfigureAwait(false);
            if (package.Complete && (package.Frames.Count != 0 || package.CacheEmpty))
                retainedBytes = NativePackageBytes(package);
            return package;
        }
        finally
        {
            lock (_workGate)
            {
                // Keep running producers available to waiters. Only verified,
                // completed results compete for the bounded cache.
                if (_cacheStopping || _disposed || retainedBytes is not { } bytes || bytes > NativePackageMemoryLimit)
                    _nativePackages.Remove(entry.Key);
                else
                {
                    entry.Bytes = bytes;
                    entry.CacheNode = _nativePackageLru.AddLast(entry);
                    _nativePackageBytes += bytes;
                    while (_nativePackageLru.Count > NativePackageCountLimit || _nativePackageBytes > NativePackageMemoryLimit)
                    {
                        var oldest = _nativePackageLru.First!.Value;
                        _nativePackageLru.RemoveFirst();
                        _nativePackages.Remove(oldest.Key);
                        _nativePackageBytes -= oldest.Bytes;
                    }
                }
            }
        }
    }

    private static long NativePackageBytes(NativeIconPackage package)
    {
        var arrays = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        long bytes = 0;
        if (package.Group is { } group)
        {
            foreach (var frame in group.Frames)
                if (MemoryMarshal.TryGetArray(frame.RawData, out var raw) && raw.Array is { } data)
                    arrays.Add(data);
                else bytes += frame.RawData.Length;
        }
        foreach (var frame in package.Frames)
        {
            arrays.Add(frame.Encoded);
            if (frame.Decoded.Pixels is { } pixels) arrays.Add(pixels);
        }
        foreach (var array in arrays) bytes += array.LongLength;
        return bytes;
    }

    private Task<NativeIconPackage> ProduceNativePackageAsync(string exe, string? iconPath, int? iconIndex,
        string dependency, bool cacheAllowed, bool exactResource) => Task.Run(async () =>
    {
        using var trace = ImageCandidateTrace.Start("native-package", iconPath ?? exe, 0, 0);
        using (trace?.Measure("native.slot-wait")) await _nativeSlots.WaitAsync(_cacheLifetime.Token).ConfigureAwait(false);
        try
        {
            var language = CultureInfo.CurrentUICulture.Name;
            NativeIconPackage? shared;
            using (trace?.Measure("native.disk-restore"))
                shared = cacheAllowed ? await ReadSharedNativePackageAsync(dependency, _cacheLifetime.Token, trace).ConfigureAwait(false) : null;
            if (shared is not null && NativeIconDependency(exe, iconPath, iconIndex, language) == dependency)
            { Interlocked.Increment(ref _nativePackageDiskHits); return shared; }
            var reader = cacheAllowed ? _peReader : new PeIconResourceReader();
            var explicitPath = NormalizePath(iconPath);
            var resourcePath = explicitPath;
            PeIconGroup? group = null;
            if (explicitPath is not null)
                using (trace?.Measure("native.resource-read", explicitPath))
                    group = Path.GetExtension(explicitPath).Equals(".ico", StringComparison.OrdinalIgnoreCase)
                        ? ReadExplicitIco(explicitPath, iconIndex)
                        : ReadNativeResource(reader, explicitPath, allowResourceModule: true, targetGroupIndex: iconIndex ?? 0).Catalog?
                            .SelectGroup(explicitPath, iconIndex ?? 0, fallbackToDefault: false);
            IReadOnlyList<NativeIconFrame> frames;
            using (trace?.Measure("native.decode-group")) frames = await DecodeIconGroupAsync(group, _cacheLifetime.Token).ConfigureAwait(false);
            var explicitFailure = explicitPath is not null && frames.Count == 0;
            PeIconReadResult? fallback = null;
            if (frames.Count == 0 && !exactResource)
            {
                resourcePath = exe;
                using (trace?.Measure("native.resource-read", exe))
                { fallback = ReadNativeResource(reader, exe); group = fallback.Catalog?.SelectGroup(); }
                using (trace?.Measure("native.decode-group")) frames = await DecodeIconGroupAsync(group, _cacheLifetime.Token).ConfigureAwait(false);
            }
            else if (frames.Count == 0 && explicitPath is null)
            {
                resourcePath = exe;
                using (trace?.Measure("native.resource-read", exe))
                { fallback = ReadNativeResource(reader, exe, allowResourceModule: true); group = fallback.Catalog?.SelectGroup(); }
                using (trace?.Measure("native.decode-group")) frames = await DecodeIconGroupAsync(group, _cacheLifetime.Token).ConfigureAwait(false);
            }
            _cacheLifetime.Token.ThrowIfCancellationRequested();
            // The parsed resource and its cache identity must describe the same file generation.
            using (trace?.Measure("native.dependency-after"))
                if (NativeIconDependency(exe, iconPath, iconIndex, language) != dependency)
                    return new NativeIconPackage(null, [], false, Complete: false);
            var cacheEmpty = group is null && fallback?.Status is PeIconReadStatus.NoIconGroups or PeIconReadStatus.NotExe or PeIconReadStatus.FileTooLarge;
            var complete = !explicitFailure && (group is null ? cacheEmpty : frames.Count == group.Frames.Count);
            var result = new NativeIconPackage(group, frames, cacheEmpty, resourcePath, Complete: complete);
            trace?.Mark("native.group", $"index={iconIndex} declared={group?.Frames.Count ?? 0} decoded={frames.Count} complete={complete}");
            if (cacheAllowed)
                using (trace?.Measure("native.verify-publish"))
                    if (NativeIconDependency(exe, iconPath, iconIndex, language) == dependency)
                        using (trace?.Measure("native.serialize-publish"))
                            result = result with { Key = PublishSharedNativePackage(result, dependency, _cacheLifetime.Token) };
            return result;
        }
        finally { _nativeSlots.Release(); }
    }, _cacheLifetime.Token);

    // PNG resources are complete images already. Only a DIB needs the ICO
    // directory and icon mask semantics supplied by a single-frame wrapper.
    private static byte[] NativeFrameBytes(PeIconFrame frame)
    {
        if (frame.Format != PeIconFrameFormat.Png) return PeIconResourceReader.WrapSingleFrameIco(frame);
        return MemoryMarshal.TryGetArray(frame.RawData, out var raw) && raw.Array is { } data &&
            raw.Offset == 0 && raw.Count == data.Length ? data : frame.RawData.ToArray();
    }

    private static async Task<NativeIconFrame?> DecodeNativeFrameAsync(PeIconFrame frame, PeIconGroup group, CancellationToken ct)
    {
        try
        {
            // Cancellation must reach the WinRT bridge: checking between frames
            // cannot end a shutdown wait when a codec never signals Completed.
            // Use the same immutable byte-stream adapter as package/image decoding.
            // No asynchronous memory write or attached writer crosses decoder creation.
            var encoded = NativeFrameBytes(frame);
            using var input = new MemoryStream(encoded, writable: false);
            using var stream = input.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);
            Interlocked.Increment(ref _nativeDecodedFrames);
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(ct).ConfigureAwait(false);
            var pixels = data.DetachPixelData();
            if (decoder.PixelWidth != frame.Width || decoder.PixelHeight != frame.Height || pixels.Length != frame.Width * frame.Height * 4)
                return null;
            var visible = false;
            for (var index = 3; index < pixels.Length; index += 4) visible |= pixels[index] != 0;
            if (!visible) return null;
            return new(frame, encoded, new(WallImageStatus.Loaded, pixels, frame.Width, frame.Height,
                $"PE:{group.ResourceId}:{frame.ResourceId}:{frame.Width}x{frame.Height}"));
        }
        catch (Exception ex) when (ex is COMException or IOException or ArgumentException or InvalidOperationException)
        { return null; }
    }
}
