using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using TileWall.Core.Storage;
using TileWall.Core.Imaging;
using TileWall.Core.Wall;
using TileWall.Shell.Interop;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace TileWall.Graphics;

public sealed partial class WallImageService
{
    private sealed record IconCandidateSeries(string Identity, int Priority, IReadOnlyList<Prepared> Frames,
        int Theme = 0, int Role = 0, bool CheckComposition = true, IReadOnlyList<Prepared>? LightFrames = null,
        IconSourcePreference SourceKind = IconSourcePreference.Auto)
    {
        public FollowedIconSource? Followed { get; init; }
    }

    internal static IconSourcePreference ClassifyAutomaticIconSource(AutomaticIconSeries? series, FollowedIconSource? followed)
    {
        if (followed?.Kind == FollowedIconKind.Executable) return IconSourcePreference.Executable;
        if (series is null) return IconSourcePreference.None;
        var id = series.Identity;
        if (id.StartsWith("shortcut-resource:", StringComparison.Ordinal)) return IconSourcePreference.Shortcut;
        if (id.StartsWith("package:", StringComparison.Ordinal) ||
            id.StartsWith("protocol-logo:", StringComparison.Ordinal) ||
            id.StartsWith("browser-logo:", StringComparison.Ordinal))
            return IconSourcePreference.Package;
        if (id.StartsWith("exe-resource:", StringComparison.Ordinal)) return IconSourcePreference.Executable;
        if (id.StartsWith("shell-factory:", StringComparison.Ordinal) ||
            id.StartsWith("shell-list:", StringComparison.Ordinal) ||
            id.StartsWith("shell-extract:", StringComparison.Ordinal) ||
            id.StartsWith("shell-resource:", StringComparison.Ordinal) ||
            id.StartsWith("mmc:", StringComparison.Ordinal) ||
            id.Equals("web-association", StringComparison.Ordinal))
            return IconSourcePreference.Shell;
        if (id.StartsWith("website:", StringComparison.Ordinal) ||
            id.StartsWith("system:", StringComparison.Ordinal) ||
            id.StartsWith("generic:", StringComparison.Ordinal))
            return IconSourcePreference.Bundled;
        if (id.StartsWith("resource:", StringComparison.Ordinal))
        {
            if (followed?.Kind == FollowedIconKind.Shortcut) return IconSourcePreference.Shortcut;
            if (id.Contains(".exe:", StringComparison.OrdinalIgnoreCase)) return IconSourcePreference.Executable;
            if (id.Contains(".ico:", StringComparison.OrdinalIgnoreCase)) return IconSourcePreference.Shortcut;
            return IconSourcePreference.Shell;
        }
        return IconSourcePreference.Shell;
    }

    internal static bool HasBundledLightVariantStatic(string? seriesIdentity)
    {
        if (string.IsNullOrWhiteSpace(seriesIdentity)) return false;
        if (seriesIdentity.StartsWith("website:", StringComparison.Ordinal))
        {
            var host = seriesIdentity["website:".Length..];
            return WebsiteIconCatalog.TryGetByHost(host, out var match) &&
                   match.Light is { Width: >= 1, Height: >= 1 } light &&
                   light.Sha256.Length == 64 && light.Sha256.All(Uri.IsHexDigit);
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
            return asset.LightRelativePath is not null &&
                   asset.LightSha256 is { Length: 64 } lightSha &&
                   lightSha.All(Uri.IsHexDigit) && asset.Width >= 1 && asset.Height >= 1;
        }
        if (seriesIdentity.StartsWith("generic:", StringComparison.Ordinal))
        {
            var name = seriesIdentity["generic:".Length..];
            return Enum.TryParse<BundledFallbackIcon>(name, ignoreCase: true, out var kind) &&
                   GenericLightFallbackAssets.ContainsKey(kind);
        }
        return false;
    }

    /// <summary>Inspect which concrete icon source kinds can produce an admitted icon for this target.</summary>
    public Task<IReadOnlySet<IconSourcePreference>> InspectAvailableIconSourcesAsync(WallMember member, string? entryOrTarget,
        int width, int height, CancellationToken ct = default) =>
        StartImageRequest<IReadOnlySet<IconSourcePreference>>(token => RunDetachableAsync(async inner =>
        {
            var available = new HashSet<IconSourcePreference>();
            if (member.ResourceOrigin == MemberResourceOrigin.Package || string.IsNullOrWhiteSpace(entryOrTarget))
                return (IReadOnlySet<IconSourcePreference>)available;
            var effectiveSource = ResolvePreferredShortcutIconSource(member, entryOrTarget);
            var target = VerifiedPackageIconTarget(effectiveSource, member);
            var candidates = await CollectIconSeriesCoreAsync(effectiveSource, Math.Max(1, width), Math.Max(1, height),
                target, followLinked: true, inner, exhaustive: true).ConfigureAwait(false);
            foreach (var group in candidates.GroupBy(candidate => candidate.SourceKind))
            {
                if (group.Key == IconSourcePreference.Auto) continue;
                if (SelectIconSeries(group.ToList(), Math.Max(1, width), Math.Max(1, height)) is not null)
                    available.Add(group.Key);
            }
            return (IReadOnlySet<IconSourcePreference>)available;
        }, token), ct, new HashSet<IconSourcePreference>());

    /// <summary>Freeze one selected image and every usable native resolution. No formal writes.</summary>
    public Task<PreparedAutomaticIconSeries?> PrepareAutomaticIconSeriesAsync(WallMember member, string? entryOrTarget,
        int width, int height, CancellationToken ct = default, int? initialFitPercent = null,
        bool measureEdgeFit = false) => StartImageRequest<PreparedAutomaticIconSeries?>(token =>
        RunDetachableAsync(async inner =>
        {
            if (member.ResourceOrigin == MemberResourceOrigin.Package || member.Images.Kind != MemberImageSourceKind.Automatic ||
                member.Images.IconSeries is not null || member.Images.IconSource == IconSourcePreference.None) return null;
            if (member.Images.FollowedIcon is { } followed &&
                (member.Images.IconSource is IconSourcePreference.Auto or IconSourcePreference.Executable))
                return await PrepareFollowedIconAsync(member, followed, width, height, inner).ConfigureAwait(false);

            var effectiveSource = ResolvePreferredShortcutIconSource(member, entryOrTarget);
            // Stage 1: ResolveSource (stamp + collect + initial selection)
            var fitScale = (initialFitPercent ?? 100) / 100d;
            var requestedWidth = initialFitPercent is null ? width : (int)Math.Clamp(Math.Ceiling(width * fitScale), 1, 4096);
            var requestedHeight = initialFitPercent is null ? height : (int)Math.Clamp(Math.Ceiling(height * fitScale), 1, 4096);
            using var trace = ImageCandidateTrace.Start("automatic-series", effectiveSource, requestedWidth, requestedHeight);
            var resolved = await ResolveAutomaticSourceAsync(member, effectiveSource, requestedWidth, requestedHeight, trace, inner)
                .ConfigureAwait(false);
            if (resolved is null) return null;

            // Stage 2: ResolveSizingAndEdgeFit (re-select multi-frame or re-acquire dynamic single-frame before freezing)
            var sized = await ResolveSizingAndEdgeFitAsync(resolved.Value, effectiveSource, width, height,
                requestedWidth, requestedHeight, measureEdgeFit && initialFitPercent is null or 100, trace, inner)
                .ConfigureAwait(false);

            // Stage 3: Freeze (verify source stamp once, encode PNGs once, clamp edge-fit to 1:1 sharpness)
            inner.ThrowIfCancellationRequested();
            using (trace?.Measure("after"))
                if (resolved.Value.Before != AutomaticSourceStamp(effectiveSource, resolved.Value.Target) ||
                    resolved.Value.Target != VerifiedPackageIconTarget(effectiveSource, member))
                    throw new IOException("Icon source changed while preparing its series.");

            var follow = VerifySelectedFollowedSource(member, effectiveSource, sized.Selected.Followed);
            var prepared = await FreezeAutomaticIconSeriesAsync(member, sized.Selected, requestedWidth, requestedHeight, inner)
                .ConfigureAwait(false);
            if (follow is not null && (resolved.Value.Before != AutomaticSourceStamp(effectiveSource, resolved.Value.Target) ||
                resolved.Value.Target != VerifiedPackageIconTarget(effectiveSource, member) || !IsFollowObservationCurrent(follow)))
                throw new IOException("Icon source changed while preparing its series.");

            double? clampedEdgeFit = null;
            if (sized.EdgeFitScale is { } rawScale)
            {
                if (sized.Selected.LightFrames is { Count: > 0 } lightFrames &&
                    MeasureAutomaticIconScale(lightFrames[^1], width, height) is { } lightScale)
                    rawScale = Math.Min(rawScale, lightScale);
                var (_, display) = AutomaticIconSeriesRules.ApplyEdgeFitDefaults(prepared.Series, width, height, rawScale);
                if (display.Mode == ImageDisplayMode.Custom && display.CustomScale >= 1.1)
                    clampedEdgeFit = display.CustomScale;
            }
            return prepared with
            {
                FollowedIcon = follow,
                SourceStillCurrent = follow is null ? null : () => IsFollowObservationCurrent(follow),
                EdgeFitScale = clampedEdgeFit,
            };
        }, token), ct, null);

    private readonly record struct ResolvedAutomaticSource(
        string? Target,
        AutomaticSourceSnapshot Before,
        List<IconCandidateSeries> Candidates,
        IconCandidateSeries Selected);

    private async Task<ResolvedAutomaticSource?> ResolveAutomaticSourceAsync(WallMember member, string? entryOrTarget,
        int requestedWidth, int requestedHeight, ImageCandidateTrace? trace, CancellationToken token)
    {
        string? target;
        AutomaticSourceSnapshot before;
        using (trace?.Measure("before"))
        {
            target = VerifiedPackageIconTarget(entryOrTarget, member);
            before = AutomaticSourceStamp(entryOrTarget, target);
        }
        List<IconCandidateSeries> candidates;
        var preferredSource = member.Images.IconSource;
        using (trace?.Measure("collect"))
            candidates = preferredSource == IconSourcePreference.Auto
                ? await CollectIconSeriesAsync(entryOrTarget, requestedWidth, requestedHeight, target, true, token)
                    .ConfigureAwait(false)
                : (await CollectIconSeriesCoreAsync(entryOrTarget, requestedWidth, requestedHeight, target, true, token, exhaustive: true)
                    .ConfigureAwait(false))
                    .Where(candidate => candidate.SourceKind == preferredSource)
                    .ToList();
        var selected = SelectIconSeries(candidates, requestedWidth, requestedHeight);
        return selected is null ? null : new ResolvedAutomaticSource(target, before, candidates, selected);
    }

    private async Task<(IconCandidateSeries Selected, double? EdgeFitScale)> ResolveSizingAndEdgeFitAsync(
        ResolvedAutomaticSource resolved, string? entryOrTarget, int width, int height,
        int requestedWidth, int requestedHeight, bool measureEdgeFit, ImageCandidateTrace? trace, CancellationToken token)
    {
        var selected = resolved.Selected;
        if (!measureEdgeFit) return (selected, null);

        var edgeFitScale = MeasureAutomaticIconScale(selected.Frames[^1], width, height);
        if (edgeFitScale is not { } scale || scale < 1.1) return (selected, edgeFitScale);

        var largest = selected.Frames[^1];
        var scaledDemand = ImageDecodeSizing.DisplayDemand(largest.Width, largest.Height, width, height,
            new MemberImageDisplay { Mode = ImageDisplayMode.Custom, CustomScale = scale });
        if (largest.Width >= scaledDemand.Width && largest.Height >= scaledDemand.Height)
            return (selected, edgeFitScale);

        // 2a: Multi-frame sibling candidate re-selection (e.g. MSIX Role 1 300/600px over Role 0 128px).
        var reselected = SelectIconSeries(resolved.Candidates, scaledDemand.Width, scaledDemand.Height);
        if (reselected is not null && reselected.Identity != selected.Identity &&
            reselected.Priority == selected.Priority && reselected.Theme == selected.Theme &&
            reselected.Frames[^1].Width >= largest.Width && reselected.Frames[^1].Height >= largest.Height)
        {
            selected = reselected;
            largest = selected.Frames[^1];
            edgeFitScale = MeasureAutomaticIconScale(largest, width, height);
            if (edgeFitScale is not { } nextScale || nextScale < 1.1) return (selected, edgeFitScale);
            scaledDemand = ImageDecodeSizing.DisplayDemand(largest.Width, largest.Height, width, height,
                new MemberImageDisplay { Mode = ImageDisplayMode.Custom, CustomScale = nextScale });
            if (largest.Width >= scaledDemand.Width && largest.Height >= scaledDemand.Height)
                return (selected, edgeFitScale);
        }

        // 2b: Dynamic single-frame re-acquisition at scaled physical demand (no hardcoded 256px ceiling).
        if (IsDynamicSingleFrameIdentity(selected.Identity))
        {
            var reacquireWidth = Math.Clamp(Math.Max(requestedWidth, scaledDemand.Width), 1, 4096);
            var reacquireHeight = Math.Clamp(Math.Max(requestedHeight, scaledDemand.Height), 1, 4096);
            if (reacquireWidth > requestedWidth || reacquireHeight > requestedHeight)
            {
                using (trace?.Measure("reacquire-edgefit"))
                {
                    var expanded = await CollectIconSeriesAsync(entryOrTarget, reacquireWidth, reacquireHeight,
                        resolved.Target, true, token).ConfigureAwait(false);
                    var higher = SelectIconSeries(expanded, reacquireWidth, reacquireHeight);
                    if (higher is not null && higher.Priority <= selected.Priority &&
                        (long)higher.Frames[^1].Width * higher.Frames[^1].Height > (long)largest.Width * largest.Height)
                    {
                        selected = higher;
                        edgeFitScale = MeasureAutomaticIconScale(selected.Frames[^1], width, height);
                    }
                }
            }
        }

        return (selected, edgeFitScale);
    }

    private static bool IsDynamicSingleFrameIdentity(string identity) =>
        identity.StartsWith("shell-factory:", StringComparison.Ordinal) ||
        identity.StartsWith("shell-extract:", StringComparison.Ordinal) ||
        identity.StartsWith("mmc:", StringComparison.Ordinal) ||
        identity.StartsWith("protocol-logo:", StringComparison.Ordinal) ||
        identity.StartsWith("browser-logo:", StringComparison.Ordinal);

    private static async Task<PreparedAutomaticIconSeries> FreezeAutomaticIconSeriesAsync(WallMember member,
        IconCandidateSeries selected, int width, int height, CancellationToken token)
    {
        var assets = new List<PreparedMediaAsset>();
        var assetBySha = new Dictionary<string, PreparedMediaAsset>(StringComparer.Ordinal);
        var frames = new List<AutomaticIconFrame>();
        foreach (var frame in selected.Frames)
        {
            token.ThrowIfCancellationRequested();
            var asset = await EncodeIconFrameAsync(frame, token).ConfigureAwait(false);
            if (assetBySha.TryAdd(asset.Reference.Sha256, asset)) assets.Add(asset);
            frames.Add(new(asset.Reference, frame.Width, frame.Height));
        }
        IReadOnlyList<AutomaticIconFrame>? lightFrames = null;
        int? lightSelectedFrame = null;
        if (selected.LightFrames is { Count: > 0 } rawLight)
        {
            var encodedLight = new List<AutomaticIconFrame>(rawLight.Count);
            foreach (var frame in rawLight)
            {
                token.ThrowIfCancellationRequested();
                var asset = await EncodeIconFrameAsync(frame, token).ConfigureAwait(false);
                if (assetBySha.TryAdd(asset.Reference.Sha256, asset)) assets.Add(asset);
                encodedLight.Add(new(asset.Reference, frame.Width, frame.Height));
            }
            var identical = encodedLight.Count == frames.Count &&
                !encodedLight.Where((f, i) => f.Width != frames[i].Width || f.Height != frames[i].Height || f.Media != frames[i].Media).Any();
            if (!identical)
            {
                lightFrames = encodedLight.AsReadOnly();
                lightSelectedFrame = AutomaticIconSeriesRules.SelectFrame(lightFrames, width, height);
            }
        }
        var series = new AutomaticIconSeries(selected.Identity, frames.AsReadOnly(), 0,
            member.LocalBounds.Width, member.LocalBounds.Height)
        {
            LightFrames = lightFrames,
            LightSelectedFrame = lightSelectedFrame,
        };
        series = series with { SelectedFrame = AutomaticIconSeriesRules.SelectFrame(series, width, height) };
        return new(series, assets.AsReadOnly());
    }

    private static double? MeasureAutomaticIconScale(Prepared frame, int width, int height)
    {
        if (IconCompositionRules.MeasureEdgeFit(frame.Pixels!, frame.Width, frame.Height) is not { } edge) return null;
        var fill = MemberImageGeometry.Calculate(width, height, frame.Width, frame.Height, 1, new MemberImageDisplay()).Scale;
        var limit = edge.TargetCoverage * Math.Min(width / (frame.Width * edge.WidthFraction),
            height / (frame.Height * edge.HeightFraction)) / fill;
        var steps = Math.Floor(Math.Min(limit, MemberImageGeometry.MaximumCustomScale) * 10);
        return steps >= 11 ? steps / 10 : null;
    }

    internal static WallMember ApplyPreparedAutomaticIcon(WallMember member, PreparedAutomaticIconSeries prepared,
        int width, int height, bool applyDefaults = true, int fitPercent = 100)
    {
        member = member with { Images = member.Images with { FollowedIcon = prepared.FollowedIcon } };
        if (applyDefaults && fitPercent == 100 && prepared.EdgeFitScale is { } scale)
        {
            var (series, display) = AutomaticIconSeriesRules.ApplyEdgeFitDefaults(prepared.Series, width, height, scale);
            return member with
            {
                Images = member.Images with { IconSeries = series },
                ImageDisplay = display,
            };
        }
        return MemberPresentationRules.ApplyAutomaticImageDefaults(member, prepared.Series, width, height, applyDefaults, fitPercent);
    }

    public Task<PuzzleFrameResult> LoadPreparedAutomaticIconFrameAsync(WallMember member,
        PreparedAutomaticIconSeries prepared, int width, int height, CancellationToken ct = default, bool darkTheme = true) =>
        StartImageRequest(async token =>
        {
            if (member.ResourceOrigin == MemberResourceOrigin.Package) return new(null, WallImageStatus.None);
            var effectiveDark = darkTheme || !member.Images.IsResponsiveEnabled;
            var series = member.Images.IconSeries ?? prepared.Series;
            if (!effectiveDark && member.ResourceOrigin == MemberResourceOrigin.Local && series.LightFrames is null &&
                TryResolveBundledLightAsset(series.Identity, out _, out _, out _, out _, out _, out _))
            {
                var bundled = await LoadBundledLightAutomaticFrameAsync(member, series, width, height, token,
                    nativePlane: false, purpose: MemberImagePurpose.Content).ConfigureAwait(false);
                if (bundled is not null) return bundled;
            }
            var frames = AutomaticIconSeriesRules.ActiveFrames(series, effectiveDark);
            var selectedRefIndex = AutomaticIconSeriesRules.ActiveSelectedFrame(series, effectiveDark);
            var request = ImageDecodeSizing.ForSeries(series, width, height, member.ImageDisplay, effectiveDark);
            var selected = frames[request.FrameIndex];
            var asset = prepared.Assets.FirstOrDefault(item => item.Reference == selected.Media);
            if (asset is null) return new(null, WallImageStatus.Invalid, "IconSeriesFrameUnavailable");
            var result = await LoadPackageFrameCoreAsync(asset, request.Width, request.Height,
                member.Visual.BackgroundMode == MemberBackgroundMode.Blur, token);
            var reference = frames[selectedRefIndex];
            return result.Frame is { } frame ? result with { Frame = frame with
                { SourcePixels = new(reference.Width, reference.Height), AutomaticDisplayMedia = selected.Media, IsDarkTheme = effectiveDark } } : result;
        }, ct, new PuzzleFrameResult(null, WallImageStatus.Cancelled));

    private async Task<PuzzleFrameResult?> LoadBundledLightAutomaticFrameAsync(WallMember member,
        AutomaticIconSeries series, int width, int height, CancellationToken token, bool nativePlane,
        MemberImagePurpose purpose)
    {
        if (!TryResolveBundledLightAsset(series.Identity, out var area, out var file, out var lightIdentity,
                out var expectedSha256, out var sourceWidth, out var sourceHeight))
            return null;
        var assetRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "FallbackIcons"));
        var path = Path.GetFullPath(Path.Combine(assetRoot, area, file));
        if (!path.StartsWith(assetRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(path))
            return null;
        var reference = series.Frames[series.SelectedFrame];
        var demand = nativePlane
            ? (Width: sourceWidth ?? reference.Width, Height: sourceHeight ?? reference.Height)
            : ImageDecodeSizing.ForDisplay(sourceWidth ?? reference.Width, sourceHeight ?? reference.Height,
                width, height, member.ImageDisplay);
        var budget = new PuzzleDecodeBudget(purpose, demand.Width, demand.Height,
            nativePlane, int.MaxValue, 512, !nativePlane && member.Visual.BackgroundMode == MemberBackgroundMode.Blur,
            CacheSharp: !nativePlane);
        var cacheIdentity = lightIdentity.StartsWith("website-light:", StringComparison.Ordinal)
            ? "website-icon:" + lightIdentity + ":" + WebsiteIconCatalog.VersionStamp
            : lightIdentity.StartsWith("system-light:", StringComparison.Ordinal)
                ? "system-icon:" + lightIdentity + ":" + SystemIconCatalog.VersionStamp
                : "fallback-icon:" + lightIdentity;
        var (prepared, length) = await RunDetachableWithSlotAsync(async ct =>
        {
            long verifiedLength;
            using (var original = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                verifiedLength = original.Length;
                if (verifiedLength is < 1 || verifiedLength > PreparedMediaAsset.MaximumBytes ||
                    !StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original)), expectedSha256))
                    return (Prepared: (PuzzlePrepared?)null, Length: 0L);
            }
            var decoded = await PreparePuzzleAsync(path, budget, ct, cacheIdentity, expectedSha256).ConfigureAwait(false);
            return (Prepared: (PuzzlePrepared?)decoded, Length: verifiedLength);
        }, token);
        token.ThrowIfCancellationRequested();
        if (prepared?.Pair is not { } pair) return null;
        var sharp = pair.Sharp; var blur = pair.BlurSource;
        if (sourceWidth is not null && sharp.SourceWidth != sourceWidth ||
            sourceHeight is not null && sharp.SourceHeight != sourceHeight ||
            !BundledPixelsVisible(sharp.BgraPremultiplied.Span))
            return null;
        var lightRef = new ManagedMediaReference(expectedSha256.ToUpperInvariant(), ".png", length);
        return new(new PuzzleFrame(sharp.SourcePath, sharp.SourceBytes, sharp.LastWriteUtc,
            new(reference.Width, reference.Height), new(sharp.Width, sharp.Height),
            blur is null ? default : new(blur.Width, blur.Height), MakeBitmap(sharp), blur is null ? null : MakeBitmap(blur))
            { AutomaticDisplayMedia = lightRef, IsDarkTheme = false },
            WallImageStatus.Loaded);
    }

    private async Task<PuzzleFrameResult> LoadSavedAutomaticIconFrameAsync(WallMember member, int width, int height,
        CancellationToken token, bool nativePlane = false, MemberImagePurpose purpose = MemberImagePurpose.Content,
        bool darkTheme = true)
    {
        try
        {
            var series = member.Images.IconSeries!;
            if (!darkTheme && member.ResourceOrigin == MemberResourceOrigin.Local && series.LightFrames is null &&
                TryResolveBundledLightAsset(series.Identity, out _, out _, out _, out _, out _, out _))
            {
                var bundled = await LoadBundledLightAutomaticFrameAsync(member, series, width, height, token,
                    nativePlane, purpose);
                if (bundled is not null) return bundled;
            }
            var prepared = await LoadSavedAutomaticIconPixelsAsync(member, width, height, token, nativePlane, purpose, darkTheme);
            token.ThrowIfCancellationRequested();
            if (prepared.Pair is not { } pair) return new(null, prepared.Status, prepared.Diagnostic);
            var sharp = pair.Sharp; var blur = pair.BlurSource;
            var frames = AutomaticIconSeriesRules.ActiveFrames(series, darkTheme);
            var refIndex = AutomaticIconSeriesRules.ActiveSelectedFrame(series, darkTheme);
            var reference = frames[refIndex];
            var displayed = frames[nativePlane ? refIndex :
                AutomaticIconSeriesRules.SelectForDisplay(series, width, height, member.ImageDisplay, darkTheme)];
            return new(new PuzzleFrame(sharp.SourcePath, sharp.SourceBytes, sharp.LastWriteUtc,
                new(reference.Width, reference.Height), new(sharp.Width, sharp.Height),
                blur is null ? default : new(blur.Width, blur.Height), MakeBitmap(sharp), blur is null ? null : MakeBitmap(blur))
                { AutomaticDisplayMedia = displayed.Media, IsDarkTheme = darkTheme },
                WallImageStatus.Loaded);
        }
        catch (OperationCanceledException) { return new(null, WallImageStatus.Cancelled); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or
            ArgumentException or InvalidOperationException or OverflowException)
        { return new(null, WallImageStatus.Invalid, ex.GetType().Name); }
    }

    // Display and native export share the same verified formal frame. Keeping
    // this boundary in pixels prevents an export from encoding a display bitmap.
    private async Task<PuzzlePrepared> LoadSavedAutomaticIconPixelsAsync(WallMember member, int width, int height,
        CancellationToken token, bool nativePlane, MemberImagePurpose purpose, bool darkTheme = true)
    {
        var series = member.Images.IconSeries!;
        var frames = AutomaticIconSeriesRules.ActiveFrames(series, darkTheme);
        var refIndex = AutomaticIconSeriesRules.ActiveSelectedFrame(series, darkTheme);
        var request = ImageDecodeSizing.ForSeries(series, width, height, member.ImageDisplay, darkTheme);
        var frame = frames[nativePlane ? refIndex : request.FrameIndex];
        var size = nativePlane ? (frame.Width, frame.Height) : (request.Width, request.Height);
        var budget = new PuzzleDecodeBudget(purpose, size.Item1, size.Item2,
            nativePlane, int.MaxValue, 512, !nativePlane && member.Visual.BackgroundMode == MemberBackgroundMode.Blur,
            CacheSharp: !nativePlane);
        var path = ManagedMediaPath(frame.Media);
        if (path is null) return new(WallImageStatus.Invalid, null, "InvalidManagedMediaReference");
        return await RunDetachableWithSlotAsync(ct => PreparePuzzleAsync(path, budget, ct,
            "automatic-series:" + series.Identity + (darkTheme ? "" : ":light"), frame.Media.Sha256, frame.Media), token);
    }

    private static async Task<PreparedMediaAsset> EncodeIconFrameAsync(Prepared frame, CancellationToken token)
    {
        using var trace = ImageCandidateTrace.Start("icon-png-encode", frame.Diagnostic, frame.Width, frame.Height);
        trace?.Mark("context", $"thread={Environment.CurrentManagedThreadId} apartment={Thread.CurrentThread.GetApartmentState()}");
        InMemoryRandomAccessStream stream;
        using (trace?.Measure("png.create-stream")) stream = new InMemoryRandomAccessStream();
        try
        {
            BitmapEncoder encoder;
            using (trace?.Measure("png.create-encoder"))
                encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(token).ConfigureAwait(false);
            using (trace?.Measure("png.set-pixels"))
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    checked((uint)frame.Width), checked((uint)frame.Height), 96, 96, frame.Pixels!);
            using (trace?.Measure("png.flush")) await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
            Stream input;
            using (trace?.Measure("png.open-read"))
            {
                stream.Seek(0);
                input = stream.AsStreamForRead();
            }
            try
            {
                byte[] bytes;
                using (trace?.Measure("png.read"))
                {
                    bytes = new byte[checked((int)stream.Size)];
                    await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                }
                using (trace?.Measure("png.verify-asset")) return PreparedMediaAsset.FromVerifiedImage(bytes, ".png");
            }
            finally { using (trace?.Measure("png.dispose-input")) input.Dispose(); }
        }
        finally { using (trace?.Measure("png.dispose-stream")) stream.Dispose(); }
    }

    private static IconCandidateSeries? SelectIconSeries(IEnumerable<IconCandidateSeries> candidates, int width, int height)
        => SelectIconSeriesObserved(candidates, width, height, null);

    private static IconCandidateSeries? SelectIconSeriesObserved(IEnumerable<IconCandidateSeries> candidates,
        int width, int height, ImageCandidateTrace? trace)
    {
        // Admission is shared by final selection and each proven collection
        // boundary; neither path may accept a merely nonempty pixel buffer.
        var admitted = new List<IconCandidateSeries>();
        using (trace?.Measure("pixel-admission"))
        foreach (var candidate in candidates)
        {
            var frames = AdmitCandidateFrames(candidate.Frames, candidate.CheckComposition);
            if (frames.Length == 0) continue;
            Prepared[]? lightFrames = null;
            if (candidate.LightFrames is { Count: > 0 } rawLight)
            {
                var admittedLight = AdmitCandidateFrames(rawLight, candidate.CheckComposition);
                if (admittedLight.Length > 0 && !SamePixelFrames(frames, admittedLight))
                    lightFrames = admittedLight;
            }
            // This detached candidate owns the already admitted native planes.
            // Later selection in the same collection must not rescan their pixels.
            admitted.Add(candidate with { Frames = frames, LightFrames = lightFrames, CheckComposition = false });
        }
        using (trace?.Measure("select-order"))
            return admitted.OrderBy(candidate => candidate.Priority).ThenBy(candidate => candidate.Theme)
                .ThenBy(candidate => candidate.Frames.Any(frame => frame.Width >= width && frame.Height >= height) ? 0 : 1)
                .ThenBy(candidate => candidate.Role).ThenBy(candidate => candidate.Identity, StringComparer.Ordinal).FirstOrDefault();

        static Prepared[] AdmitCandidateFrames(IReadOnlyList<Prepared> raw, bool checkComposition)
        {
            var frames = raw.Where(frame => frame.Pixels is not null &&
                    (!checkComposition || IconCompositionRules.Accept(frame.Pixels, frame.Width, frame.Height)))
                .GroupBy(frame => (frame.Width, frame.Height)).Select(group => group.First())
                .OrderBy(frame => (long)frame.Width * frame.Height).ToArray();
            if (frames.Length == 0) return frames;
            var anchor = frames[^1];
            // A one-pixel native rounding difference is allowed, not a change
            // of orientation or image aspect. Never mix unrelated PE groups.
            return frames.Where(frame => Math.Abs((long)frame.Width * anchor.Height - (long)frame.Height * anchor.Width)
                <= Math.Max(anchor.Width, anchor.Height)).ToArray();
        }

        static bool SamePixelFrames(Prepared[] left, Prepared[] right)
        {
            if (left.Length != right.Length) return false;
            for (var i = 0; i < left.Length; i++)
                if (left[i].Width != right[i].Width || left[i].Height != right[i].Height ||
                    !left[i].Pixels.AsSpan().SequenceEqual(right[i].Pixels))
                    return false;
            return true;
        }
    }

    private Task<List<IconCandidateSeries>> CollectIconSeriesAsync(string? source, int width, int height,
        string? verifiedPackage, bool followLinked, CancellationToken token) =>
        CollectIconSeriesCoreAsync(source, width, height, verifiedPackage, followLinked, token, exhaustive: false);

    // The exhaustive path is retained for physical-source regression comparison.
    // Production only omits sources whose minimum priority is already defeated.
    private async Task<List<IconCandidateSeries>> CollectIconSeriesCoreAsync(string? source, int width, int height,
        string? verifiedPackage, bool followLinked, CancellationToken token, bool exhaustive)
    {
        var result = new List<IconCandidateSeries>();
        if (string.IsNullOrWhiteSpace(source)) return result;
        using var trace = ImageCandidateTrace.Start("collect", source, width, height);
        var entry = NormalizePath(source);
        var extension = entry is null || Directory.Exists(entry) ? string.Empty : Path.GetExtension(entry);
        string? target = entry ?? source, explicitIcon = null;
        int? explicitIndex = null;
        var nativeLink = false;
        if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var fields = _links.Read(entry!);
            target = string.IsNullOrWhiteSpace(fields.ShellParsingName) ? fields.TargetPath : fields.ShellParsingName;
            explicitIcon = fields.IconPath; explicitIndex = fields.IconIndex; nativeLink = fields.HasIdList;
        }
        else if (extension.Equals(".url", StringComparison.OrdinalIgnoreCase))
        {
            (explicitIcon, explicitIndex) = ReadUrlIconLocation(entry!);
            target = TileWall.Core.Entries.UrlShortcut.ReadUrlLine(File.ReadAllBytes(entry!));
        }
        var targetFile = NormalizePath(target);
        var mmcTarget = targetFile is not null && IsMmcConsolePath(targetFile);
        var uri = targetFile is null && Uri.TryCreate(target, UriKind.Absolute, out var parsed) && !parsed.IsFile ? parsed : null;
        var web = uri?.Scheme is "http" or "https";
        // Only a .url shortcut that explicitly declares an IconFile not directly
        // loaded at priority 0 may probe per-instance Shell icons before bundled websites.
        var webAllowsShellInstance = web && extension.Equals(".url", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(explicitIcon);
        var shellIdentity = uri is not null && !web && !extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ? target! : source;
        var appsParsingName = AppsFolderIconParsingName(shellIdentity);
        // A URI registered as an AppsFolder instance can have its own factory/
        // IExtractIcon artwork while its generic system-list slot is a document.
        // Only the newly added virtual list path is ineligible for that input.
        var namespaceListAllowed = !IsAppsFolderIconSource(shellIdentity) ||
            appsParsingName is not null && !IsUriIconInstance(appsParsingName);
        var edge = Math.Max(width, height);
        token.ThrowIfCancellationRequested();
        if (NormalizePath(explicitIcon) is { } explicitFile)
            await AddPeAsync(explicitFile, explicitIndex ?? 0, 0, sourceKind: IconSourcePreference.Shortcut);
        if (CanStopBefore(web ? (webAllowsShellInstance ? 50 : 100) : 100)) return result;

        // A link's descriptive parsing name cannot replace verification of its
        // actual native target. Direct AppsFolder inputs keep their own identity.
        var packageTarget = verifiedPackage ?? (source.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase)
            && PackagedAppIdentity(source) is not null ? source : null);
        if (packageTarget is not null)
            using (trace?.Measure("package.native", packageTarget))
                result.AddRange((await CollectPackagedIconSeriesAsync(packageTarget, 100, token).ConfigureAwait(false))
                    .Select(item => item with { SourceKind = IconSourcePreference.Package }));
        if (targetFile is not null && Path.GetExtension(targetFile).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            await AddPeAsync(targetFile, null, 100, sourceKind: IconSourcePreference.Executable);
        if (mmcTarget)
        {
            var mmc = ReadMmcIconSource(targetFile!);
            if (mmc.Declaration is { } declaration)
            {
                await AddPeAsync(declaration.Path, declaration.Index, 100, sourceKind: IconSourcePreference.Executable);
                await Attempt(async () =>
                {
                    var native = TryPrepareMmcNativeIcon(declaration, width, height, token);
                    if (native is not null) AddSingle(native, "mmc:" + declaration.Path + ":" + declaration.Index, 110, sourceKind: IconSourcePreference.Shell);
                    await Task.CompletedTask;
                });
            }
        }
        if (uri is not null && !web)
        {
            var facts = ProtocolAssociationReader(uri.Scheme);
            var location = ProtocolIconLocation(facts);
            if (location?.Path is { } protocolFile) await AddPeAsync(protocolFile, location.Index, 100, sourceKind: IconSourcePreference.Executable);
            if (facts.AppUserModelId is { } appId)
                result.AddRange((await CollectPackagedIconSeriesAsync(appId, 110, token).ConfigureAwait(false))
                    .Select(item => item with { SourceKind = IconSourcePreference.Package }));
            if (CanStopBefore(120)) return result;
            await Attempt(async () =>
            {
                using (trace?.Measure("protocol.logo", uri.Scheme))
                    AddSingle(await PrepareRegisteredProtocolAppIconAsync(uri.Scheme, width, height, token, facts),
                        "protocol-logo:" + uri.Scheme + ":" + facts.AppUserModelId, 120, sourceKind: IconSourcePreference.Package);
            });
            if (NormalizePath(facts.Executable) is { } exe) await AddPeAsync(exe, null, 130, sourceKind: IconSourcePreference.Executable);
        }
        // MMC ExtractIcon remains priority 130 even though it is called after
        // the ordinary Shell factory/list (300/310). Web Shell starts at 50 only for .url with explicit IconFile.
        if (CanStopBefore(web ? (webAllowsShellInstance ? 50 : 100) : mmcTarget ? 130 : 140)) return result;
        ShellItemCatalog.IconResourceLocation? locationFacts = null;
        if (!web || webAllowsShellInstance)
            await Attempt(async () => { locationFacts = ShellItemCatalog.IconLocation(shellIdentity, edge); await Task.CompletedTask; });
        // Only the handler's own opaque location is restricted by these flags.
        // A shortcut's separately persisted IconLocation remains an authority.
        if (!web && locationFacts is { CanReadResource: true, Path: not null } approved)
            await AddPeAsync(approved.Path, approved.Index, 140, approved.CanCache, sourceKind: IconSourcePreference.Shell);
        if (CanStopBefore(web ? (webAllowsShellInstance ? 50 : 100) : mmcTarget ? 130 : 300)) return result;

        var shellCacheAllowed = locationFacts?.CanCache != false;
        var shellPriority = web ? 50 : 300;
        if (!web || webAllowsShellInstance && locationFacts is { Flags: var flags } && (flags & 2) != 0)
        {
            using (trace?.Measure("shell.factory", shellIdentity)) await Attempt(async () =>
            {
                Interlocked.Increment(ref _shellIconReads);
                if (ShellItemCatalog.Icon(shellIdentity, edge) is { } frame)
                    AddSingle(new(WallImageStatus.Loaded, frame.Pixels, frame.Width, frame.Height, "ShellImageFactory")
                        { CacheAllowed = shellCacheAllowed, MemoryCacheAllowed = shellCacheAllowed },
                        "shell-factory:" + shellIdentity, shellPriority, sourceKind: IconSourcePreference.Shell);
                await Task.CompletedTask;
            });
            if (CanStopBefore(mmcTarget ? 130 : shellPriority + 10)) return result;
            if (ShellIconPixels.IsNamespace(shellIdentity) && namespaceListAllowed || entry is not null && (File.Exists(entry) || Directory.Exists(entry)) ||
                targetFile is not null && (File.Exists(targetFile) || Directory.Exists(targetFile)))
                using (trace?.Measure("shell.list", shellIdentity)) await Attempt(async () =>
                {
                    Interlocked.Increment(ref _shellIconReads);
                    var path = ShellIconPixels.IsNamespace(shellIdentity) ? shellIdentity :
                        entry is not null && (File.Exists(entry) || Directory.Exists(entry)) ? entry : targetFile!;
                    var frames = ShellIconPixels.ReadSeries(path).Select(frame => new Prepared(WallImageStatus.Fallback,
                        frame.Pixels, frame.Width, frame.Height, "ClassicShell")
                        { CacheAllowed = shellCacheAllowed, MemoryCacheAllowed = shellCacheAllowed }).ToArray();
                    result.Add(new("shell-list:" + path, shellPriority + 10, frames, SourceKind: IconSourcePreference.Shell));
                    await Task.CompletedTask;
                });
            if (CanStopBefore(mmcTarget ? 130 : shellPriority + 20)) return result;
            using (trace?.Measure("shell.extract", shellIdentity)) await Attempt(async () =>
            {
                Interlocked.Increment(ref _shellIconReads);
                if (ShellItemCatalog.ExtractIcon(shellIdentity, edge, ShellIconPixels.ReadIcon) is { } frame)
                    AddSingle(new(WallImageStatus.Loaded, frame.Pixels, frame.Width, frame.Height, "ShellExtractIcon")
                        { CacheAllowed = shellCacheAllowed, MemoryCacheAllowed = shellCacheAllowed },
                        // An MSC handler resolves the console's own icon. The
                        // system image list can instead return a document plane
                        // for a private slot, without a reliable generic marker.
                        "shell-extract:" + shellIdentity, mmcTarget ? 130 : shellPriority + 20, sourceKind: IconSourcePreference.Shell);
                await Task.CompletedTask;
            });
        }
        if (CanStopBefore(web ? 100 : followLinked ? 400 : 800)) return result;
        if (followLinked)
            using (trace?.Measure("linked", source)) await Attempt(async () =>
            {
                var linked = LinkedAutomaticIconTarget(source, nativeLink);
                // A direct target's native sources were already collected.
                if (linked is null || string.Equals(linked, targetFile, StringComparison.OrdinalIgnoreCase)) return;
                var related = await CollectIconSeriesCoreAsync(linked, width, height,
                    VerifiedPackageIconTarget(linked, null), false, token, exhaustive).ConfigureAwait(false);
                result.AddRange(related.Select(item => item with { Priority = item.Priority + 400 }));
            });
        if (CanStopBefore(web ? 100 : 800)) return result;
        if (web && uri is not null)
        {
            await Attempt(async () => AddSingle(await TryPrepareBundledWebsiteAsync(uri, width, height, token), "website:" + uri.Host, 100, composition: false, sourceKind: IconSourcePreference.Bundled));
            if (CanStopBefore(200)) return result;
            var browser = ProtocolAssociationReader(uri.Scheme);
            if (ProtocolIconLocation(browser)?.Path is { } icon) await AddPeAsync(icon, ProtocolIconLocation(browser)!.Index, 200, sourceKind: IconSourcePreference.Executable);
            if (CanStopBefore(210)) return result;
            if (browser.AppUserModelId is { } appId)
                result.AddRange((await CollectPackagedIconSeriesAsync(appId, 210, token).ConfigureAwait(false))
                    .Select(item => item with { SourceKind = IconSourcePreference.Package }));
            if (CanStopBefore(220)) return result;
            await Attempt(async () => AddSingle(await PrepareRegisteredProtocolAppIconAsync(uri.Scheme, width, height, token, browser),
                "browser-logo:" + browser.AppUserModelId, 220, sourceKind: IconSourcePreference.Package));
            if (CanStopBefore(230)) return result;
            if (NormalizePath(browser.Executable) is { } exe) await AddPeAsync(exe, null, 230, sourceKind: IconSourcePreference.Executable);
            if (CanStopBefore(400)) return result;
            await Attempt(async () =>
            {
                var frames = ShellIconPixels.ReadSeries(".url", association: true).Select(frame =>
                    new Prepared(WallImageStatus.Fallback, frame.Pixels, frame.Width, frame.Height, "WebAssociation")).ToArray();
                result.Add(new("web-association", 400, frames, SourceKind: IconSourcePreference.Shell)); await Task.CompletedTask;
            });
        }
        if (CanStopBefore(800)) return result;
        await Attempt(async () => AddSingle(await TryPrepareBundledSystemAsync(target, width, height, token), "system:" + target, 800, composition: false, sourceKind: IconSourcePreference.Bundled));
        if (CanStopBefore(900)) return result;
        var generic = web ? BundledFallbackIcon.Website : targetFile is not null && Directory.Exists(targetFile)
            ? BundledFallbackIcon.Folder : targetFile is not null && File.Exists(targetFile) ? BundledFallbackIcon.File : BundledFallbackIcon.Unknown;
        await Attempt(async () => AddSingle(await TryPrepareBundledFallbackAsync(generic, width, height, token), "generic:" + generic, 900, false, sourceKind: IconSourcePreference.Bundled));
        return result;

        bool CanStopBefore(int minimumRemainingPriority)
        {
            token.ThrowIfCancellationRequested();
            if (exhaustive) return false;
            // Keep admission local to this collection. Native/package caches
            // retain their original candidates, and exhaustive collection still
            // reaches the same final admission rules without any early pruning.
            for (var index = result.Count - 1; index >= 0; index--)
            {
                if (!result[index].CheckComposition) continue;
                var admitted = SelectIconSeriesObserved([result[index]], width, height, trace);
                if (admitted is null) result.RemoveAt(index);
                else result[index] = admitted;
            }
            // Priority is the first sort key, before theme, adequacy, role and
            // identity. Strict inequality preserves every same-level competitor.
            var best = SelectIconSeriesObserved(result, width, height, trace);
            if (best is null || best.Priority >= minimumRemainingPriority) return false;
            trace?.Mark("lower-priority-omitted", $"best={best.Priority} remainingMin={minimumRemainingPriority} identity={best.Identity}");
            return true;
        }

        void AddSingle(Prepared? frame, string identity, int priority, bool composition = true, IconSourcePreference sourceKind = IconSourcePreference.Shell)
        { if (frame?.Pixels is not null) result.Add(new(identity, priority, new[] { frame }, CheckComposition: composition, SourceKind: sourceKind)); }

        async Task AddPeAsync(string path, int? index, int priority, bool cacheAllowed = true, IconSourcePreference sourceKind = IconSourcePreference.Executable)
        {
            using var resourceTrace = trace?.Measure("pe", path + ":" + index);
            await Attempt(async () =>
            {
                var dependency = NativeIconDependency(path, index is null ? null : path, index);
                if (dependency is null) return;
                var package = await NativePackageAsync(path, index is null ? null : path, index, dependency,
                    cacheAllowed, exactResource: true).WaitAsync(token).ConfigureAwait(false);
                var group = package.Group;
                var frames = package.Frames;
                if (group is not null && frames.Count != 0 &&
                    dependency == NativeIconDependency(path, index is null ? null : path, index))
                {
                    var identityPrefix = sourceKind switch
                    {
                        IconSourcePreference.Shortcut => "shortcut-resource:",
                        IconSourcePreference.Executable => "exe-resource:",
                        IconSourcePreference.Shell => "shell-resource:",
                        _ => "resource:",
                    };
                    result.Add(new IconCandidateSeries(identityPrefix + path + ":" + group.ResourceId + ":" + group.ResourceName + ":" + group.LanguageId,
                        priority, frames.OrderByDescending(frame => frame.Native.BitsPerPixel).Select(frame => frame.Decoded with
                        { CacheAllowed = cacheAllowed, MemoryCacheAllowed = cacheAllowed }).ToArray(), SourceKind: sourceKind)
                    {
                        Followed = cacheAllowed ? new(FollowedIconKind.Resource, path) { Resource = path, ResourceIndex = index } : null,
                    });
                }
            });
        }
        async Task Attempt(Func<Task> action)
        {
            token.ThrowIfCancellationRequested();
            try { await action().ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException or
                InvalidOperationException or OverflowException or NotSupportedException) { }
        }
    }
}
