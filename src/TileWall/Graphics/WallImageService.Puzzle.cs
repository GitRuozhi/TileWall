using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TileWall.Core.Imaging;
using TileWall.Core.Storage;
using TileWall.Core.Wall;

namespace TileWall.Graphics;

public sealed record PuzzleCandidateResult(IReadOnlyList<string> Paths,
    WallImageStatus Status, string? Diagnostic = null)
{
    public string? SourceVersion { get; init; }
    public IReadOnlySet<string> ChangedPaths { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public bool IsComplete { get; init; } = true;
    public string? DiagnosticDetail { get; init; }
}

public sealed record PuzzleFrameResult(PuzzleFrame? Frame,
    WallImageStatus Status, string? Diagnostic = null)
{
    /// <summary>Whether this result may be reused in the current display session.</summary>
    public bool MemoryCacheAllowed { get; init; } = true;
    /// <summary>Whether dependency facts permit reuse from persistent icon caches.</summary>
    public bool CacheAllowed { get; init; } = true;
}

public sealed record PuzzleFrame(string CanonicalPath, long SourceBytes, DateTime LastWriteUtc,
    PixelSize SourcePixels, PixelSize SharpDecodedPixels, PixelSize BlurDecodedPixels,
    ImageSource Sharp, ImageSource? BlurredUnderfill)
{
    public bool MemoryCacheAllowed { get; init; } = true;
    internal bool IsDarkTheme { get; init; } = true;
    internal string? AutomaticStamp { get; init; }
    internal string? AutomaticPackageTarget { get; init; }
    internal ManagedMediaReference? AutomaticDisplayMedia { get; init; }
    internal PuzzleFrameOriginal? Original { get; init; }
    internal DateTimeOffset MemoryValidUntil { get; init; } = DateTimeOffset.MaxValue;
}

internal sealed record PuzzleFrameOriginal(string Path, string Sha256, ManagedMediaReference? Media);

public enum MemberImagePurpose { Content, Thumbnail }

public sealed record TargetImageSourceResult(MemberImageSource Source, PuzzleCandidateResult? Candidates)
{
    internal string? TargetPath { get; init; }
    internal string? SourceFingerprint { get; init; }
    internal bool? TargetIsDirectory { get; init; }

    public WallMember ApplyTo(WallMember member, bool applyDefaults = true) =>
        MemberPresentationRules.ApplyImageSource(member, Source, applyDefaults);
}

public sealed partial class WallImageService
{
    /// <summary>Infer from readable target contents, using the same candidates as the editor and gallery.</summary>
    public Task<TargetImageSourceResult?> ResolveTargetSourceAsync(string? target, CancellationToken ct = default) =>
        StartImageRequest<TargetImageSourceResult?>(token => ResolveTargetSourceCoreAsync(target, token), ct, null);

    private async Task<TargetImageSourceResult?> ResolveTargetSourceCoreAsync(string? target, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target)) return new(new(), null);
        var normalized = NormalizeImageFilePath(target) ?? target;
        var attributes = await RunDetachableAsync(_ => File.GetAttributes(normalized), ct).ConfigureAwait(false);
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        if (!isDirectory && !Path.GetExtension(normalized).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            if (TryComputeAppExecutionAliasFingerprint(normalized, attributes, out var aliasFingerprint))
            {
                return new(new(), new PuzzleCandidateResult([], WallImageStatus.Missing))
                {
                    TargetPath = target,
                    SourceFingerprint = aliasFingerprint,
                    TargetIsDirectory = false,
                };
            }
            return await RunDetachableWithSlotAsync(token => ResolveSingleFileTargetAsync(normalized, target, token), ct)
                .ConfigureAwait(false);
        }

        var before = await RunDetachableAsync(token => ReadTargetFingerprint(target, token), ct).ConfigureAwait(false);
        var source = new MemberImageSource();
        PuzzleCandidateResult? candidates = null;
        if (before.Directory)
        {
            var proposed = new MemberImageSource { Kind = MemberImageSourceKind.Folder, Path = target };
            // A confirmation checks this source now. Share any in-flight producer,
            // but do not accept an old fallback or wait for the periodic deadline.
            var folder = NormalizeGalleryPath(target);
            lock (_workGate)
                if (folder is not null && _gallerySources.TryGetValue(folder, out var state)) state.Due = DateTimeOffset.MinValue;
            candidates = await EnumerateCandidatesCoreAsync(proposed, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (candidates.Status == WallImageStatus.Cancelled) throw new OperationCanceledException(ct);
            if (!candidates.IsComplete || candidates.Status is WallImageStatus.Fallback or WallImageStatus.Invalid)
                throw new IOException(DescribeCandidateDiagnostic(candidates) ?? "Image source is unavailable.");
            if (candidates.Paths.Count > 0) source = proposed;
        }
        var after = await RunDetachableAsync(token => ReadTargetFingerprint(target, token), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (before != after) throw new IOException("Target changed while its image source was being read.");
        return new(source, candidates) { TargetPath = target, SourceFingerprint = before.Fingerprint, TargetIsDirectory = before.Directory };
    }

    private async Task<TargetImageSourceResult> ResolveSingleFileTargetAsync(string fullPath, string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var lastWriteUtc = File.GetLastWriteTimeUtc(file.SafeFileHandle);
        var length = file.Length;
        using var targetHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => targetHash.AppendData(Encoding.UTF8.GetBytes(value + "\n"));
        Add("file");
        Add(length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add(lastWriteUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (length <= TileWall.Core.Storage.PreparedMediaAsset.MaximumBytes)
        {
            using var contentHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = file.Read(buffer)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                targetHash.AppendData(buffer.AsSpan(0, read));
                contentHash.AppendData(buffer.AsSpan(0, read));
            }
            var sha256 = Convert.ToHexString(contentHash.GetHashAndReset());
            RememberVerifiedFileHash(fullPath, length, lastWriteUtc, sha256);
        }
        var fingerprint = Convert.ToHexString(targetHash.GetHashAndReset());
        file.Position = 0;
        var isImage = await ImageFrameDecoder.ProbeStreamAsync(file, fullPath, length, lastWriteUtc, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var candidates = isImage
            ? new PuzzleCandidateResult([fullPath], WallImageStatus.Loaded)
            : new PuzzleCandidateResult([], WallImageStatus.Missing);
        var source = isImage
            ? new MemberImageSource { Kind = MemberImageSourceKind.Single, Path = target }
            : new MemberImageSource();
        return new(source, candidates) { TargetPath = target, SourceFingerprint = fingerprint, TargetIsDirectory = false };
    }

    private void RememberVerifiedFileHash(string canonicalPath, long length, DateTime lastWriteUtc, string sha256)
    {
        var cacheKey = $"verified-image-content|{canonicalPath}|{length}|{lastWriteUtc.Ticks}";
        lock (_workGate)
        {
            if (_cacheStopping) return;
            if (_verifiedContentHashes.Count >= 2048) _verifiedContentHashes.Clear();
            _verifiedContentHashes[cacheKey] = sha256;
        }
    }

    private bool TryGetVerifiedFileHash(string canonicalPath, long length, DateTime lastWriteUtc, out string sha256)
    {
        var cacheKey = $"verified-image-content|{canonicalPath}|{length}|{lastWriteUtc.Ticks}";
        lock (_workGate)
            return _verifiedContentHashes.TryGetValue(cacheKey, out sha256!);
    }

    public Task<bool> IsTargetSourceCurrentAsync(TargetImageSourceResult result, CancellationToken ct = default) =>
        StartImageRequest(token => IsTargetSourceCurrentCoreAsync(result, token), ct, false);

    private Task<bool> IsTargetSourceCurrentCoreAsync(TargetImageSourceResult result, CancellationToken ct) =>
        RunDetachableWithSlotAsync(token => result.TargetPath is null ||
            ReadTargetFingerprint(result.TargetPath, token).Fingerprint == result.SourceFingerprint, ct);

    private static (bool Directory, string Fingerprint) ReadTargetFingerprint(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var attributes = File.GetAttributes(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\n"));
        var directory = (attributes & FileAttributes.Directory) != 0;
        Add(directory ? "directory" : "file");
        if (directory)
        {
            // Materialize the whole listing: an unreadable/incomplete directory is
            // never an authoritative empty gallery. Only top-level files participate.
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly)
                         .OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ThenBy(value => value, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var info = new FileInfo(file);
                if (!info.Exists) throw new IOException("Target directory changed during enumeration.");
                Add(info.Name); Add(info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Add(info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        else if (TryComputeAppExecutionAliasFingerprint(path, attributes, out var aliasFingerprint))
        {
            return (false, aliasFingerprint);
        }
        else
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var info = new FileInfo(path);
            Add(file.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Add(info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            // Hash possible originals as well as shortcut bytes. Large ordinary
            // files remain valid launch targets without reading their whole contents.
            if (file.Length <= TileWall.Core.Storage.PreparedMediaAsset.MaximumBytes)
            {
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = file.Read(buffer)) != 0) { ct.ThrowIfCancellationRequested(); hash.AppendData(buffer.AsSpan(0, read)); }
            }
        }
        ct.ThrowIfCancellationRequested();
        return (directory, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private const uint IoReparseTagAppExecLink = 0x8000001B;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Win32FindDataW
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string FileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string AlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string fileName, out Win32FindDataW data);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr handle);

    private static bool TryComputeAppExecutionAliasFingerprint(string path, FileAttributes attributes, out string fingerprint)
    {
        fingerprint = string.Empty;
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.ReparsePoint)
            return false;
        var handle = FindFirstFileW(path, out var data);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return false;
        FindClose(handle);
        if (data.Reserved0 != IoReparseTagAppExecLink) return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\n"));
        Add("appexeclink");
        Add(path.ToUpperInvariant());
        Add(data.FileSizeHigh.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add(data.FileSizeLow.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add(data.LastWriteTimeHigh.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add(data.LastWriteTimeLow.ToString(System.Globalization.CultureInfo.InvariantCulture));
        fingerprint = Convert.ToHexString(hash.GetHashAndReset());
        return true;
    }

    public Task<PuzzleCandidateResult> EnumerateMemberCandidatesAsync(
        MemberImageSource source, CancellationToken ct = default) =>
        StartImageRequest(token => EnumerateCandidatesCoreAsync(source, token), ct,
            new PuzzleCandidateResult([], WallImageStatus.Cancelled));

    private async Task<PuzzleCandidateResult> EnumerateCandidatesCoreAsync(
        MemberImageSource source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (ct.IsCancellationRequested)
            return new([], WallImageStatus.Cancelled);
        if (source.Kind is MemberImageSourceKind.Automatic or MemberImageSourceKind.None)
            return new([], WallImageStatus.None);
        if (source.Kind == MemberImageSourceKind.Folder) return await RefreshGalleryRequestAsync(source, ct);

        try
        {
            return await RunDetachableWithSlotAsync(token => EnumerateMemberCandidatesAsyncCore(source, token), ct);
        }
        catch (OperationCanceledException)
        {
            return new([], WallImageStatus.Cancelled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new([], WallImageStatus.Invalid, ex.GetType().Name);
        }
    }

    private async Task<PuzzleCandidateResult> EnumerateMemberCandidatesAsyncCore(MemberImageSource source, CancellationToken ct)
    {
        IEnumerable<string> paths;
        switch (source.Kind)
        {
            case MemberImageSourceKind.Single:
                var single = source.Media is not null ? ManagedMediaPath(source.Media) : source.Path;
                if (source.Media is not null)
                {
                    if (single is null) return new([], WallImageStatus.Invalid, "InvalidManagedMediaReference");
                    _disk!.Guard(single);
                    return File.Exists(single) ? new([source.Path ?? single], WallImageStatus.Loaded) : new([], WallImageStatus.Missing);
                }
                paths = single is not null ? [single] : [];
                break;
            case MemberImageSourceKind.Folder:
                var folder = NormalizeGalleryPath(source.Path);
                if (folder is null || !Directory.Exists(folder))
                    return new([], WallImageStatus.Missing);
                paths = Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly)
                    .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static path => path, StringComparer.Ordinal);
                break;
            default:
                return new([], WallImageStatus.Invalid, "UnknownSourceKind");
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in paths)
        {
            ct.ThrowIfCancellationRequested();
            var path = NormalizeImageFilePath(candidate);
            if (path is null || !File.Exists(path) || !await _decoder.ProbeAsync(path, ct))
                continue;
            if (seen.Add(path)) result.Add(path);
            if (result.Count >= 99) break;
        }
        return result.Count == 0
            ? new([], WallImageStatus.Missing)
            : new(result, WallImageStatus.Loaded);
    }

    internal Task<PuzzleFrameResult> PrepareMemberDisplayFrameAsync(WallMember member, string? entryOrTarget,
        int widthPixels, int heightPixels, string? selectedImage, PreparedAutomaticIconSeries? draftSeries,
        CancellationToken token, bool darkTheme = true) => member.Images.Kind == MemberImageSourceKind.Automatic && draftSeries is not null
        ? LoadPreparedAutomaticIconFrameAsync(member, draftSeries, widthPixels, heightPixels, token, darkTheme)
        : LoadMemberFrameAsync(member, entryOrTarget, widthPixels, heightPixels, selectedImage, token, darkTheme: darkTheme);

    public Task<PuzzleFrameResult> LoadMemberFrameAsync(WallMember member, string? entryOrTarget,
        int widthPixels, int heightPixels, string? previewImagePath = null, CancellationToken ct = default,
        MemberImagePurpose purpose = MemberImagePurpose.Content, bool darkTheme = true) =>
        StartImageRequest(token => LoadMemberFrameCoreAsync(member, entryOrTarget, widthPixels, heightPixels,
            previewImagePath, token, purpose, darkTheme), ct, new PuzzleFrameResult(null, WallImageStatus.Cancelled));

    private async Task<PuzzleFrameResult> LoadMemberFrameCoreAsync(WallMember member, string? entryOrTarget,
        int widthPixels, int heightPixels, string? previewImagePath, CancellationToken ct,
        MemberImagePurpose purpose = MemberImagePurpose.Content, bool darkTheme = true)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (member.Images.Kind == MemberImageSourceKind.None) return new(null, WallImageStatus.None);
        if (member.ResourceOrigin == MemberResourceOrigin.Package &&
            !(member.Images.Kind == MemberImageSourceKind.Single && member.Images.Media is not null ||
              member.Images.Kind == MemberImageSourceKind.Automatic && member.Images.IconSeries is not null ||
              member.Images.Kind == MemberImageSourceKind.Folder))
            return new(null, WallImageStatus.None, "PackageImageSourceUnavailable");
        if (widthPixels < 1 || heightPixels < 1)
            throw new ArgumentOutOfRangeException(nameof(widthPixels));
        if (purpose is not (MemberImagePurpose.Content or MemberImagePurpose.Thumbnail))
            throw new ArgumentOutOfRangeException(nameof(purpose));
        var effectiveDark = darkTheme || !member.Images.IsResponsiveEnabled;
        if (member.Images.Kind == MemberImageSourceKind.Automatic && previewImagePath is null)
        {
            if (member.Images.IconSource == IconSourcePreference.None) return new(null, WallImageStatus.None);
            return await LoadAutomaticFrameCoreAsync(entryOrTarget, widthPixels, heightPixels,
                member.Visual.BackgroundMode == MemberBackgroundMode.Blur, ct, member, purpose: purpose, darkTheme: effectiveDark);
        }
        var thumbnail = purpose == MemberImagePurpose.Thumbnail;
        var edge = thumbnail ? Math.Max(1, Math.Max(widthPixels, heightPixels)) : int.MaxValue;
        if (thumbnail) widthPixels = heightPixels = edge;
        var needsBlur = member.Visual.BackgroundMode == MemberBackgroundMode.Blur;
        var cacheSmallSingle = !thumbnail && member.Images.Kind == MemberImageSourceKind.Single &&
            member.Images.Media is null && widthPixels <= 256 && heightPixels <= 256;
        var budget = new PuzzleDecodeBudget(purpose, widthPixels, heightPixels,
            !thumbnail && member.ImageDisplay.Mode == ImageDisplayMode.Original,
            edge,
            thumbnail ? edge : 512, needsBlur, CacheSharp: cacheSmallSingle)
            { Display = thumbnail ? null : member.ImageDisplay };
        if (member.Images.Kind == MemberImageSourceKind.Single)
        {
            var lightVariant = member.Images.GetVariant(AppearanceVariantKeys.Light);
            var useLight = !effectiveDark && (lightVariant?.Media is not null || !string.IsNullOrWhiteSpace(lightVariant?.Path));
            var activeMedia = useLight ? lightVariant!.Media : member.Images.Media;
            var activePath = useLight ? lightVariant!.Path : member.Images.Path;
            var result = await LoadImageFileFrameAsync(
                activeMedia is { } media ? ManagedMediaPath(media) : previewImagePath ?? activePath,
                budget, ct, activePath, activeMedia?.Sha256, activeMedia);
            return result.Frame is { } frame ? result with { Frame = frame with { IsDarkTheme = effectiveDark } } : result;
        }
        if (member.Images.Kind == MemberImageSourceKind.Folder)
        {
            // An explicitly missing external directory must not keep displaying a cached original.
            // Unknown IO/permission failures retain the gallery's existing fallback policy.
            if (member.Images.ManagedGallery is null &&
                await RunDetachableAsync(token => IsGalleryDirectoryMissing(member.Images.Path, token), ct))
                return new(null, WallImageStatus.Missing, "Gallery.SourceMissing")
                    { MemoryCacheAllowed = false, CacheAllowed = false };
            IDisposable? sourceRead = null;
            try
            {
                var selected = previewImagePath;
                if (selected is null)
                {
                    var candidates = await EnumerateCandidatesCoreAsync(member.Images, ct);
                    selected = candidates.Paths.FirstOrDefault(path =>
                        StringComparer.OrdinalIgnoreCase.Equals(path, member.Carousel?.CurrentImageId)) ?? candidates.Paths.FirstOrDefault();
                }
                // A committed current frame can be prepared without enumerating its
                // gallery (and without selecting or saving a different image).
                if (selected is not null && !StringComparer.OrdinalIgnoreCase.Equals(
                    NormalizeGalleryPath(Path.GetDirectoryName(selected)), NormalizeGalleryPath(member.Images.Path)))
                    return new(null, WallImageStatus.Invalid, "ImageOutsideGallery");
                var selectedPath = selected;
                sourceRead = await RunDetachableAsync(_ => OpenManagedGalleryRead(member.Images, selectedPath), ct,
                    onAbandoned: static read => read?.Dispose());
                var cached = GalleryReadPath(member.Images, selected);
                if (cached.Path is null && selected is not null)
                    return await LoadImageFileFrameAsync(selected, budget, ct, selected);
                if (cached.Path is not null && !File.Exists(cached.Path))
                    await EnsureGalleryOriginalAsync(member.Images, selected, ct);
                return await LoadImageFileFrameAsync(cached.Path, budget, ct, selected, cached.Hash);
            }
            finally
            {
                if (sourceRead is not null) await Task.Run(sourceRead.Dispose);
            }
        }
        if (previewImagePath is not null) return await LoadImageFileFrameAsync(previewImagePath, budget, ct);
        if (widthPixels < 1 || heightPixels < 1)
            throw new ArgumentOutOfRangeException(nameof(widthPixels));
        return await LoadAutomaticFrameCoreAsync(entryOrTarget, widthPixels, heightPixels, needsBlur, ct, member, purpose: purpose, darkTheme: darkTheme);
    }

    private async Task<PuzzleFrameResult> LoadImageFileFrameAsync(
        string? path, PuzzleDecodeBudget budget, CancellationToken ct = default, string? identityPath = null, string? contentHash = null,
        ManagedMediaReference? media = null, string? expectedOriginalHash = null)
    {
        if (ct.IsCancellationRequested)
            return new(null, WallImageStatus.Cancelled);
        if (string.IsNullOrWhiteSpace(path))
            return media is null ? new(null, WallImageStatus.None)
                : new(null, WallImageStatus.Invalid, "InvalidManagedMediaReference");

        try
        {
            var prepared = await RunDetachableWithSlotAsync(token => PreparePuzzleAsync(path, budget, token,
                identityPath, contentHash, media, expectedOriginalHash), ct);
            if (ct.IsCancellationRequested)
                return new(null, WallImageStatus.Cancelled);
            if (prepared.Pair is null)
                return new(null, prepared.Status, prepared.Diagnostic);

            var sharp = prepared.Pair.Sharp;
            var blur = prepared.Pair.BlurSource;
            var sharpSource = MakeBitmap(sharp);
            var blurredSource = blur is null ? null : MakeBitmap(blur);
            if (ct.IsCancellationRequested)
                return new(null, WallImageStatus.Cancelled);
            return new(new PuzzleFrame(sharp.SourcePath, sharp.SourceBytes, sharp.LastWriteUtc,
                new PixelSize(sharp.SourceWidth, sharp.SourceHeight),
                new PixelSize(sharp.Width, sharp.Height), blur is null ? default : new PixelSize(blur.Width, blur.Height),
                sharpSource, blurredSource)
                {
                    Original = prepared.ContentHash is { } hash ? new(path, hash, media) : null,
                }, WallImageStatus.Loaded);
        }
        catch (OperationCanceledException)
        {
            return new(null, WallImageStatus.Cancelled);
        }
        catch (Exception ex) when (expectedOriginalHash is not null && ex is (FileNotFoundException or DirectoryNotFoundException))
        {
            return new(null, WallImageStatus.Missing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or
            ArgumentException or InvalidOperationException or OverflowException)
        {
            return new(null, WallImageStatus.Invalid, ex.GetType().Name);
        }
    }

    private async Task<PuzzlePrepared> PreparePuzzleAsync(string path, PuzzleDecodeBudget budget, CancellationToken ct,
        string? identityPath = null, string? contentHash = null, ManagedMediaReference? media = null,
        string? expectedOriginalHash = null)
    {
        ct.ThrowIfCancellationRequested();
        var canonicalPath = NormalizeImageFilePath(path);
        if (canonicalPath is null)
            return new(WallImageStatus.Invalid, null, "InvalidPath");
        using var ownership = media is null ? null : _formalResourceLease?.Invoke(null, media);
        var verified = media is null ? default : OpenVerifiedMedia(canonicalPath, media);
        using var mediaRead = verified.Lease;
        if (verified.Diagnostic is { } diagnostic)
            return new(WallImageStatus.Invalid, null, diagnostic);
        using var lease = _disk is { } disk && canonicalPath.StartsWith(disk.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? disk.Lease(canonicalPath) : null;
        // A denser projection of an already displayed original must read the
        // exact same bytes, including when the gallery index now points elsewhere.
        using var originalRead = expectedOriginalHash is not null && media is null ? File.OpenRead(canonicalPath) : null;
        if (expectedOriginalHash is not null)
        {
            var verifiedHash = originalRead is null ? media?.Sha256 :
                Convert.ToHexString(await SHA256.HashDataAsync(originalRead, ct).ConfigureAwait(false));
            if (verifiedHash != expectedOriginalHash) return new(WallImageStatus.Invalid, null, "ImageContentChanged");
        }
        var key = PuzzleFingerprint(canonicalPath, budget);
        if (key is not null && TryGetPuzzleCached(key, out var cached) &&
            (expectedOriginalHash is null || cached.ContentHash == expectedOriginalHash))
            return identityPath is not null && cached.Pair is { } cachedPair
                ? cached with { Pair = WithIdentity(cachedPair, identityPath) } : cached;

        using var externalRead = expectedOriginalHash is null && contentHash is null && media is null
            ? File.OpenRead(canonicalPath) : null;
        var protectedRead = originalRead ?? mediaRead ?? externalRead;
        var lastWriteUtc = protectedRead is null ? default : File.GetLastWriteTimeUtc(protectedRead.SafeFileHandle);
        string actualHash;
        if (expectedOriginalHash is not null) actualHash = expectedOriginalHash;
        else if (contentHash is not null) actualHash = contentHash;
        else if (media?.Sha256 is { } mediaSha) actualHash = mediaSha;
        else if (TryGetVerifiedFileHash(canonicalPath, externalRead!.Length, lastWriteUtc, out var knownSha)) actualHash = knownSha;
        else
        {
            actualHash = Convert.ToHexString(await SHA256.HashDataAsync(externalRead!, ct).ConfigureAwait(false));
            RememberVerifiedFileHash(canonicalPath, externalRead.Length, lastWriteUtc, actualHash);
        }
        if (protectedRead is not null)
        {
            protectedRead.Position = 0;
            key = PuzzleCacheKey(canonicalPath, protectedRead.Length, lastWriteUtc, budget);
        }
        ct.ThrowIfCancellationRequested();
        if (contentHash is not null && canonicalPath.Contains(Path.DirectorySeparatorChar + "Galleries" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && FileContentHash(canonicalPath) != contentHash)
        {
            if (_disk is not null && canonicalPath.Contains(Path.DirectorySeparatorChar + "Galleries" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                _disk.Delete(canonicalPath);
            return new(WallImageStatus.Invalid, null, "ImageCacheHashMismatch");
        }
        ct.ThrowIfCancellationRequested();
        var derived = ReadDerived(actualHash, budget, identityPath ?? canonicalPath);
        if ((budget.Purpose == MemberImagePurpose.Thumbnail || budget.CacheSharp) && derived?.Sharp is { } thumbnail && (!budget.NeedsBlur || derived.BlurSource is not null))
        {
            var hit = new PuzzlePrepared(WallImageStatus.Loaded, derived, ContentHash: actualHash);
            if (key is not null) CachePuzzle(key, hit);
            return hit;
        }

        var needsBlur = budget.NeedsBlur && derived?.BlurSource is null;
        var decoded = protectedRead is null
            ? await _decoder.DecodeDisplayPairAsync(canonicalPath, budget.Width, budget.Height, ct,
                budget.PreserveSourceResolution, budget.SharpMaxEdge, budget.BlurMaxEdge, needsBlur, budget.Display)
            : await ImageFrameDecoder.DecodeFrozenDisplayPairAsync(protectedRead, canonicalPath, budget.Width, budget.Height, 1,
                budget.SharpMaxEdge, budget.BlurMaxEdge, needsBlur, budget.Display, ct, lastWriteUtc, budget.PreserveSourceResolution);
        if (decoded.Pair is null)
            return new(decoded.Status switch
            {
                ImageDecodeStatus.Cancelled => WallImageStatus.Cancelled,
                ImageDecodeStatus.MissingFile => WallImageStatus.Missing,
                _ => WallImageStatus.Invalid,
            }, null, decoded.ErrorType ?? decoded.Status.ToString());

        ct.ThrowIfCancellationRequested();
        PuzzleDecodedPair pair = decoded.Pair;
        if (budget.NeedsBlur)
        {
            if (decoded.Pair.BlurSource is null && derived?.BlurSource is null)
                return new(WallImageStatus.Invalid, null, "MissingBlurPlane");
            pair = new PuzzleDecodedPair(decoded.Pair.Sharp, derived?.BlurSource ?? LowResolutionBlur.Apply(decoded.Pair.BlurSource!));
        }
        if (identityPath is not null) pair = WithIdentity(pair, identityPath);
        if (derived is null) QueueSaveDerived(actualHash, budget, pair);
        var result = new PuzzlePrepared(WallImageStatus.Loaded, pair, ContentHash: actualHash);
        var verifiedKey = PuzzleCacheKey(canonicalPath, decoded.Pair.Sharp.SourceBytes, decoded.Pair.Sharp.LastWriteUtc, budget);
        CachePuzzle(verifiedKey, result);
        return result;
    }

    private void QueueSaveDerived(string hash, PuzzleDecodeBudget budget, PuzzleDecodedPair pair)
    {
        if (_disk is null || budget.Purpose != MemberImagePurpose.Thumbnail && !budget.NeedsBlur && !budget.CacheSharp) return;
        lock (_workGate)
        {
            if (_cacheStopping || _disposed) return;
            TrackCacheWork(SaveDerivedAsync(hash, budget, pair, _cacheLifetime.Token));
        }
    }

    private static PuzzleDecodedPair WithIdentity(PuzzleDecodedPair pair, string identity) =>
        new(pair.Sharp with { SourcePath = identity }, pair.BlurSource is { } blur ? blur with { SourcePath = identity } : null);

    private static string PuzzleCacheKey(string canonicalPath, long sourceBytes, DateTime lastWriteUtc,
        PuzzleDecodeBudget budget) =>
        $"puzzle:{budget.Purpose}:{budget.Width}x{budget.Height}:{budget.PreserveSourceResolution}:" +
            $"{budget.SharpMaxEdge}:{budget.BlurMaxEdge}:{budget.NeedsBlur}:{budget.CacheSharp}:" +
            $"{budget.Display?.Mode}:{budget.Display?.CustomScale:R}|{canonicalPath}|{sourceBytes}|{lastWriteUtc.Ticks}";

    private static string? PuzzleFingerprint(string canonicalPath, PuzzleDecodeBudget budget)
    {
        try
        {
            var info = new FileInfo(canonicalPath);
            return info.Exists
                ? PuzzleCacheKey(canonicalPath, info.Length, info.LastWriteTimeUtc, budget)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private bool TryGetPuzzleCached(string key, out PuzzlePrepared prepared)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var node) && node.Value.Value is PuzzlePrepared cached)
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                prepared = cached;
                Interlocked.Increment(ref _displayMemoryHits);
                return true;
            }
        }
        prepared = null!;
        return false;
    }

    private void CachePuzzle(string key, PuzzlePrepared prepared)
    {
        var pair = prepared.Pair!;
        var bytes = pair.Sharp.BgraPremultiplied.Length + (pair.BlurSource?.BgraPremultiplied.Length ?? 0);
        if (bytes > CacheLimitBytes / 2) return;
        CachePrepared(key, prepared, bytes);
    }

    private static ImageSource MakeBitmap(DecodedImageFrame frame)
    {
        var bitmap = new WriteableBitmap(frame.Width, frame.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            var pixels = frame.BgraPremultiplied.Span;
            stream.Write(pixels);
        }
        bitmap.Invalidate();
        return bitmap;
    }

    private sealed record PuzzlePrepared(WallImageStatus Status, PuzzleDecodedPair? Pair,
        string? Diagnostic = null, string? ContentHash = null);

    private readonly record struct PuzzleDecodeBudget(MemberImagePurpose Purpose, int Width, int Height,
        bool PreserveSourceResolution, int SharpMaxEdge, int BlurMaxEdge, bool NeedsBlur, bool CacheSharp = false)
    {
        internal MemberImageDisplay? Display { get; init; }
    }
}
