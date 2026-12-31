using System.Collections.ObjectModel;
using TileWall.Core.Entries;
using TileWall.Core.Wall;
using TileWall.Core.Storage;

namespace TileWall.Core.Exchange;

/// <summary>A committed selection with copied entry bytes and protected immutable original-image handles.</summary>
public sealed class WallPackageSnapshot : IDisposable
{
    private readonly Dictionary<string, Stream> _media;
    private readonly Dictionary<string, WallPackageSnapshotGallery> _galleries;
    private readonly Dictionary<string, string> _sourceEntryHashes;
    private readonly List<string> _observedOriginalPaths = [];
    private bool _disposed;
    private IDisposable? _resourceLease;

    internal WallPackageSnapshot(string dataRoot, long generation, WallPackageContent content,
        IDictionary<string, WallPackageSnapshotEntry> entries, IDictionary<string, Stream> media,
        IEnumerable<string> protectedSourcePaths, IDictionary<string, WallPackageSnapshotGallery>? galleries = null,
        IReadOnlyList<WallMember>? automaticImageMembers = null, IEnumerable<string>? lexicalProtectedSourcePaths = null,
        WallSettings? previewSettings = null, WallSettings? sharedSettings = null, IReadOnlyList<WallMember>? externalGalleryMembers = null,
        bool stripLinks = false, IDictionary<string, string>? sourceEntryHashes = null)
    {
        DataRoot = dataRoot; Generation = generation; Content = WallPackageJson.Freeze(content);
        Entries = new ReadOnlyDictionary<string, WallPackageSnapshotEntry>(entries);
        _sourceEntryHashes = sourceEntryHashes is null ? new(StringComparer.Ordinal) : new(sourceEntryHashes, StringComparer.Ordinal);
        StripLinks = stripLinks;
        _media = new Dictionary<string, Stream>(media, StringComparer.Ordinal);
        ProtectedSourcePaths = protectedSourcePaths.ToArray();
        LexicalProtectedSourcePaths = (lexicalProtectedSourcePaths ?? []).ToArray();
        AutomaticImageMembers = Array.AsReadOnly((automaticImageMembers ?? content.Members
            .Where(member => member.Images.Kind == MemberImageSourceKind.Automatic && member.Images.IconSeries is null)
            .Select(member => member.ToMember()).ToArray()).ToArray());
        AutomaticImagesCompleted = AutomaticImageMembers.Count == 0;
        _galleries = galleries is null ? new(StringComparer.Ordinal) : new(galleries, StringComparer.Ordinal);
        Galleries = new ReadOnlyDictionary<string, WallPackageSnapshotGallery>(_galleries);
        PreviewSettings = previewSettings ?? new();
        SharedSettings = sharedSettings;
        ExternalGalleryMembers = Array.AsReadOnly((externalGalleryMembers ?? []).ToArray());
        ExternalGalleriesCompleted = ExternalGalleryMembers.Count == 0;
    }

    public WallPackageContent Content { get; private set; }
    public bool HasRecentlyUsedGroup => Content.HasRecentlyUsedGroup;
    public long Generation { get; }
    public IReadOnlyList<WallMember> AutomaticImageMembers { get; }
    public IReadOnlyList<WallMember> ExternalGalleryMembers { get; }
    public WallSettings PreviewSettings { get; }
    internal WallSettings? SharedSettings { get; }
    internal ManagedMediaReference? SharedBackground =>
        SharedSettings?.BackgroundMode == WallBackgroundMode.Custom ? SharedSettings.BackgroundMedia : null;
    internal bool StripLinks { get; }
    internal bool AutomaticImagesCompleted { get; private set; }
    internal bool ExternalGalleriesCompleted { get; private set; }
    internal string DataRoot { get; }
    internal IReadOnlyList<string> ProtectedSourcePaths { get; }
    internal IReadOnlyList<string> ObservedOriginalPaths => _observedOriginalPaths;
    internal IReadOnlyList<string> LexicalProtectedSourcePaths { get; }
    internal IReadOnlyDictionary<string, WallPackageSnapshotEntry> Entries { get; }
    internal IReadOnlyDictionary<string, WallPackageSnapshotGallery> Galleries { get; }
    public string? EntrySha256(string memberId)
    {
        EnsureAvailable();
        return Entries.GetValueOrDefault(memberId)?.Sha256 ?? _sourceEntryHashes.GetValueOrDefault(memberId);
    }

    public void ProtectSourcePaths(IEnumerable<string> paths)
    {
        EnsureAvailable();
        _observedOriginalPaths.AddRange(paths);
    }

    public ManagedMediaReference? FirstPreviewGalleryFrame(string galleryId)
    {
        EnsureAvailable();
        return _galleries.TryGetValue(galleryId, out var gallery) ? gallery.Manifest.Files[0].Media : null;
    }

    /// <summary>Read one frozen original at a time. The callback leaves its stream open.</summary>
    public async Task<T?> ReadPreviewMediaAsync<T>(ManagedMediaReference reference, Func<Stream, Task<T?>> read)
        where T : class
    {
        EnsureAvailable();
        if (!_media.TryGetValue(reference.Sha256, out var stream) || stream.Length != reference.Length) return null;
        stream.Position = 0;
        return await read(stream).ConfigureAwait(false);
    }

    /// <summary>Bind verified external album bytes only to the detached export projection.</summary>
    public void CompleteExternalGalleries(IReadOnlyDictionary<string, PreparedManagedGallery?> galleries,
        IEnumerable<string> protectedSourcePaths, CancellationToken token = default)
    {
        EnsureAvailable(); token.ThrowIfCancellationRequested();
        if (ExternalGalleriesCompleted && ExternalGalleryMembers.Count != 0)
            throw new InvalidOperationException("External export galleries have already been completed.");
        if (!ExternalGalleryMembers.Select(member => member.Id).ToHashSet(StringComparer.Ordinal).SetEquals(galleries.Keys))
            throw new InvalidDataException("External gallery selection changed.");

        var additionalMedia = new Dictionary<string, Stream>(StringComparer.Ordinal);
        var additionalGalleries = new Dictionary<string, WallPackageSnapshotGallery>(StringComparer.Ordinal);
        var sources = protectedSourcePaths.ToArray();
        try
        {
            foreach (var prepared in galleries.Values.OfType<PreparedManagedGallery>().DistinctBy(gallery => gallery.Reference))
            {
                token.ThrowIfCancellationRequested();
                if (_galleries.ContainsKey(prepared.Reference.ContentId)) continue;
                additionalGalleries.Add(prepared.Reference.ContentId, new(prepared.Reference, prepared.ManifestBytes));
                foreach (var file in prepared.Files)
                {
                    var reference = file.Asset.Reference;
                    var existing = _media.GetValueOrDefault(reference.Sha256) ?? additionalMedia.GetValueOrDefault(reference.Sha256);
                    if (existing is not null)
                    {
                        if (existing.Length != reference.Length) throw new InvalidDataException("Conflicting gallery original digest.");
                    }
                    else additionalMedia.Add(reference.Sha256, file.Asset.OpenRead());
                }
            }
            var content = Content with
            {
                Members = Content.Members.Select(member => galleries.GetValueOrDefault(member.Id) is { } gallery
                    ? member with { Images = member.Images with { Path = null, GalleryId = gallery.Reference.ContentId } }
                    : member).ToArray(),
                Galleries = Content.Galleries.Concat(additionalGalleries.Values.Select(gallery =>
                    new WallPackageGalleryReference(gallery.Reference.ContentId, gallery.Reference.ManifestSha256)))
                    .OrderBy(gallery => gallery.Id, StringComparer.Ordinal).ToArray(),
            };
            WallPackageJson.ValidateContent(content, token: token);
            WallPackageJson.ValidateGalleryExpansion(content,
                _galleries.Values.Concat(additionalGalleries.Values).Select(gallery => gallery.Manifest), new());
            var frozen = WallPackageJson.Freeze(content);
            token.ThrowIfCancellationRequested();
            foreach (var (key, stream) in additionalMedia) _media.Add(key, stream);
            foreach (var (key, gallery) in additionalGalleries) _galleries.Add(key, gallery);
            ProtectSourcePaths(sources);
            Content = frozen; ExternalGalleriesCompleted = true;
            additionalMedia.Clear();
        }
        finally { foreach (var stream in additionalMedia.Values) stream.Dispose(); }
    }

    /// <summary>Complete only the detached export projection. A null payload records a genuine absent foreground.</summary>
    public void CompleteAutomaticImages(IReadOnlyDictionary<string, PreparedAutomaticIconSeries?>? images = null,
        CancellationToken token = default)
    {
        EnsureAvailable(); token.ThrowIfCancellationRequested();
        if (AutomaticImagesCompleted && AutomaticImageMembers.Count != 0)
            throw new InvalidOperationException("Automatic export images have already been completed.");
        var ids = AutomaticImageMembers.Select(member => member.Id).ToHashSet(StringComparer.Ordinal);
        if (images is not null && !ids.SetEquals(images.Keys)) throw new InvalidDataException("Automatic image selection changed.");
        var additions = new Dictionary<string, MemoryStream>(StringComparer.Ordinal);
        try
        {
            var content = Content with { Members = Content.Members.Select(member =>
            {
                token.ThrowIfCancellationRequested();
                if (!ids.Contains(member.Id)) return member;
                var prepared = images?.GetValueOrDefault(member.Id);
                if (prepared is not null)
                {
                    var allFrames = prepared.Series?.Frames is null ? null
                        : prepared.Series.Frames.Concat(prepared.Series.LightFrames ?? []).ToArray();
                    if (prepared.Series is null || allFrames is null || prepared.Assets is null ||
                        allFrames.Any(frame => frame is null) || prepared.Assets.Any(asset => asset is null) ||
                        !allFrames.Select(frame => frame.Media).ToHashSet().SetEquals(prepared.Assets.Select(asset => asset.Reference)))
                        throw new InvalidDataException("Automatic image preparation has an incomplete frame closure.");
                    foreach (var asset in prepared.Assets)
                    {
                        token.ThrowIfCancellationRequested();
                        if (asset.Reference.Extension != ".png") throw new InvalidDataException("An exported automatic foreground must be PNG.");
                        if (_media.TryGetValue(asset.Reference.Sha256, out var existing) && existing.Length != asset.Reference.Length)
                            throw new InvalidDataException("Conflicting automatic image digest.");
                        if (!_media.ContainsKey(asset.Reference.Sha256) && !additions.ContainsKey(asset.Reference.Sha256))
                            additions.Add(asset.Reference.Sha256, new MemoryStream(asset.CopyBytes(), writable: false));
                    }
                }
                return member with { Images = prepared is null ? new() { Kind = MemberImageSourceKind.None }
                    : new() { Kind = MemberImageSourceKind.Automatic, IconSeries = prepared.Series } };
            }).ToArray() };
            WallPackageJson.ValidateContent(content);
            foreach (var prepared in images?.Values.OfType<PreparedAutomaticIconSeries>() ?? [])
                foreach (var asset in prepared.Assets)
                    WallPackageJson.ValidateSeriesImage(content, asset.Reference, asset.CopyBytes());
            var limits = new WallPackageLimits();
            if (_media.Values.Sum(stream => stream.Length) + additions.Values.Sum(stream => stream.Length) > limits.MaximumExpandedBytes)
                throw new InvalidDataException("Automatic foregrounds exceed the export preparation budget.");
            var frozen = WallPackageJson.Freeze(content);
            token.ThrowIfCancellationRequested();
            foreach (var (key, stream) in additions) _media.Add(key, stream);
            Content = frozen; AutomaticImagesCompleted = true;
            additions.Clear();
        }
        finally { foreach (var stream in additions.Values) stream.Dispose(); }
    }

    /// <summary>Embed bundled light-theme PNG frames into bound automatic series so exported packages stay self-contained.</summary>
    public void AttachBundledLightFrames(
        IReadOnlyDictionary<string, (AutomaticIconFrame Frame, PreparedMediaAsset Asset)> lightFrames,
        CancellationToken token = default)
    {
        EnsureAvailable();
        token.ThrowIfCancellationRequested();
        if (lightFrames.Count == 0) return;
        var additions = new Dictionary<string, MemoryStream>(StringComparer.Ordinal);
        try
        {
            var content = Content with
            {
                Members = Content.Members.Select(member =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!lightFrames.TryGetValue(member.Id, out var entry) ||
                        member.Images.Kind != MemberImageSourceKind.Automatic ||
                        member.Images.IconSeries is not { LightFrames: null } series)
                        return member;
                    var asset = entry.Asset;
                    if (asset.Reference.Extension != ".png")
                        throw new InvalidDataException("An exported automatic foreground must be PNG.");
                    if (_media.TryGetValue(asset.Reference.Sha256, out var existing) && existing.Length != asset.Reference.Length)
                        throw new InvalidDataException("Conflicting automatic image digest.");
                    if (!_media.ContainsKey(asset.Reference.Sha256) && !additions.ContainsKey(asset.Reference.Sha256))
                        additions.Add(asset.Reference.Sha256, new MemoryStream(asset.CopyBytes(), writable: false));
                    return member with
                    {
                        Images = member.Images with
                        {
                            IconSeries = series with
                            {
                                LightFrames = [entry.Frame],
                                LightSelectedFrame = 0,
                            },
                        },
                    };
                }).ToArray(),
            };
            WallPackageJson.ValidateContent(content, token: token);
            foreach (var entry in lightFrames.Values)
                WallPackageJson.ValidateSeriesImage(content, entry.Asset.Reference, entry.Asset.CopyBytes());
            var limits = new WallPackageLimits();
            if (_media.Values.Sum(stream => stream.Length) + additions.Values.Sum(stream => stream.Length) > limits.MaximumExpandedBytes)
                throw new InvalidDataException("Automatic foregrounds exceed the export preparation budget.");
            var frozen = WallPackageJson.Freeze(content);
            token.ThrowIfCancellationRequested();
            foreach (var (key, stream) in additions) _media.Add(key, stream);
            Content = frozen;
            additions.Clear();
        }
        finally { foreach (var stream in additions.Values) stream.Dispose(); }
    }

    /// <summary>Finalize targetless share projection: convert captured automatic icon frames to static image tiles and strip all links/paths.</summary>
    public void FinalizeStrippedLinks(CancellationToken token = default)
    {
        EnsureAvailable();
        token.ThrowIfCancellationRequested();
        if (!StripLinks) return;
        var content = Content with
        {
            Members = Content.Members.Select(member =>
            {
                token.ThrowIfCancellationRequested();
                if (member.Kind is not ("tile" or "puzzle")) return member;
                var images = StripMemberImages(member.Images);
                return member with
                {
                    EntryKind = null,
                    TargetInput = null,
                    SourceShortcutPath = null,
                    TargetDisplayName = null,
                    NotificationsMuted = false,
                    Images = images,
                };
            }).ToArray(),
        };
        WallPackageJson.ValidateContent(content, token: token);
        Content = WallPackageJson.Freeze(content);
    }

    private static WallPackageImageSource StripMemberImages(WallPackageImageSource source)
    {
        if (source.Kind == MemberImageSourceKind.Automatic)
        {
            if (source.IconSeries is not { Frames.Count: > 0 } series)
                return new() { Kind = MemberImageSourceKind.None };
            var primary = series.Frames[series.SelectedFrame].Media;
            ManagedMediaReference? light = series.LightFrames is { Count: > 0 } lf &&
                series.LightSelectedFrame is { } li && li >= 0 && li < lf.Count
                ? lf[li].Media
                : null;
            Dictionary<string, WallPackageAppearanceVariant>? variants = null;
            if (source.AppearanceVariants is { Count: > 0 })
            {
                variants = new Dictionary<string, WallPackageAppearanceVariant>(StringComparer.Ordinal);
                foreach (var (key, variant) in source.AppearanceVariants)
                {
                    if (variant is not null && variant.BackgroundColor is not null)
                        variants[key] = new WallPackageAppearanceVariant { BackgroundColor = variant.BackgroundColor };
                }
            }
            if (light is not null)
            {
                variants ??= new Dictionary<string, WallPackageAppearanceVariant>(StringComparer.Ordinal);
                variants[AppearanceVariantKeys.Light] = variants.TryGetValue(AppearanceVariantKeys.Light, out var existingLight)
                    ? existingLight with { Media = light }
                    : new WallPackageAppearanceVariant { Media = light };
            }
            if (variants is { Count: 0 }) variants = null;
            return new()
            {
                Kind = MemberImageSourceKind.Single,
                Media = primary,
                AutoAppearance = false,
                ResponsiveMode = light is not null ? ResponsiveAppearanceMode.LightAndDark : source.ResponsiveMode,
                IconSource = IconSourcePreference.Auto,
                AppearanceVariants = variants,
            };
        }
        if (source.Kind == MemberImageSourceKind.Folder && source.GalleryId is null)
            return new() { Kind = MemberImageSourceKind.None };
        return source with
        {
            Path = null,
            IconSeries = null,
            AutoAppearance = source.AutoAppearance == true ? false : source.AutoAppearance,
        };
    }

    internal void AttachResourceLease(IDisposable lease)
    {
        EnsureAvailable();
        if (_resourceLease is not null) throw new InvalidOperationException("Resource lease already attached.");
        _resourceLease = lease;
    }

    internal Stream Media(ManagedMediaReference reference)
    {
        EnsureAvailable();
        var stream = _media[reference.Sha256]; stream.Position = 0; return stream;
    }

    internal void EnsureAvailable() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { foreach (var stream in _media.Values) stream.Dispose(); }
        finally { _resourceLease?.Dispose(); _resourceLease = null; }
    }
}

internal sealed class WallPackageSnapshotGallery
{
    private readonly byte[] _manifestBytes;
    internal WallPackageSnapshotGallery(ManagedGalleryReference reference, ReadOnlyMemory<byte> manifestBytes)
    {
        _manifestBytes = manifestBytes.ToArray(); Reference = reference;
        Manifest = PreparedManagedGallery.ReadManifest(_manifestBytes, reference);
    }
    internal ManagedGalleryReference Reference { get; }
    internal ManagedGalleryManifest Manifest { get; }
    internal ReadOnlyMemory<byte> ManifestBytes => _manifestBytes.ToArray();
}

// Formal export observations are distinct from Reader-issued VerifiedPackageEntry.
internal sealed class WallPackageSnapshotEntry
{
    private readonly byte[] _bytes;
    internal WallPackageSnapshotEntry(byte[] bytes, LaunchIdentity identity)
    {
        _bytes = bytes.ToArray(); Identity = identity; Sha256 = WallPackageJson.Hash(_bytes);
    }
    internal LaunchIdentity Identity { get; }
    internal string Sha256 { get; }
    internal int Length => _bytes.Length;
    internal ReadOnlyMemory<byte> Bytes => _bytes;
}
