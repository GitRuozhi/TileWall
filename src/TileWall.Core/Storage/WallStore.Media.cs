using TileWall.Core.Wall;

namespace TileWall.Core.Storage;

public sealed partial class WallStore
{
    public string ManagedMediaPath(ManagedMediaReference media)
    {
        var path = _paths.Media(media);
        _paths.Guard(path);
        return path;
    }

    private static IEnumerable<ManagedMediaReference> MediaReferences(WallDocument document) =>
        document.EnumerateAllMembers().SelectMany(member => ImageMediaReferences(member.Images))
            .Append(document.Settings.BackgroundMedia).OfType<ManagedMediaReference>();

    private static IEnumerable<ManagedMediaReference> ImageMediaReferences(MemberImageSource images) =>
        (images.Media is { } media ? new[] { media } : [])
            .Concat(images.VariantMedia())
            .Concat(images.IconSeries?.Frames?.Where(frame => frame is not null)
                .Select(frame => frame.Media).OfType<ManagedMediaReference>() ?? [])
            .Concat(images.IconSeries?.LightFrames?.Where(frame => frame is not null)
                .Select(frame => frame.Media).OfType<ManagedMediaReference>() ?? []);

    private static Dictionary<string, ManagedMediaReference> MediaById(WallDocument document)
    {
        var result = new Dictionary<string, ManagedMediaReference>(StringComparer.Ordinal);
        foreach (var media in MediaReferences(document))
        {
            if (!PreparedMediaAsset.IsValidReference(media)) throw new InvalidDataException("Invalid formal media reference.");
            if (result.TryGetValue(media.Sha256, out var existing) && existing != media)
                throw new InvalidDataException("Conflicting references for one media digest.");
            result[media.Sha256] = media;
        }
        return result;
    }

    private static IEnumerable<string> ValidateMediaReferences(WallDocument document)
    {
        foreach (var member in document.EnumerateAllMembers())
        {
            if (member.Images.Kind == MemberImageSourceKind.None &&
                (member.Images.Path is not null || member.Images.ManagedGallery is not null ||
                 member.Images.IconSeries is not null || member.Carousel is not null ||
                 member.Images.AppearanceVariants?.Values.Any(v => v?.Path is not null || v?.Media is not null) == true))
                yield return "NONE_IMAGE_SOURCE";
            if (member.ResourceOrigin == MemberResourceOrigin.Package &&
                !(member.Images.Kind == MemberImageSourceKind.None ||
                  member.Images.Kind == MemberImageSourceKind.Single && member.Images.Media is not null ||
                  member.Images.Kind == MemberImageSourceKind.Automatic && member.Images.IconSeries is not null ||
                  member.Images.Kind == MemberImageSourceKind.Folder))
                yield return "PACKAGE_IMAGE_SOURCE";
            if (member.Images.Kind == MemberImageSourceKind.Single && member.Images.Media is null)
                yield return "SINGLE_MEDIA_REQUIRED";
            if (member.Images.Media is not null && (member.Images.Kind != MemberImageSourceKind.Single ||
                !PreparedMediaAsset.IsValidReference(member.Images.Media))) yield return "MEDIA_REFERENCE";
            if (member.Images.AppearanceVariants is { } variants)
            {
                foreach (var variant in variants.Values)
                {
                    if (variant is null) { yield return "MEDIA_REFERENCE"; continue; }
                    if (variant.Media is not null && (member.Images.Kind != MemberImageSourceKind.Single ||
                        !PreparedMediaAsset.IsValidReference(variant.Media))) yield return "MEDIA_REFERENCE";
                    if (variant.Path is not null && member.Images.Kind != MemberImageSourceKind.Single)
                        yield return "MEDIA_REFERENCE";
                }
            }
            if (member.Images.IconSeries is { } series &&
                (member.Images.Kind != MemberImageSourceKind.Automatic ||
                 member.Images.Media is not null ||
                 member.Images.AppearanceVariants?.Values.Any(v => v?.Path is not null || v?.Media is not null) == true ||
                 member.Images.ManagedGallery is not null || member.Images.Path is not null ||
                 member.Carousel is not null || string.IsNullOrWhiteSpace(series.Identity) || series.Columns <= 0 || series.Rows <= 0 ||
                 series.Frames is null || series.Frames.Count == 0 || series.SelectedFrame < 0 || series.SelectedFrame >= series.Frames.Count ||
                 series.Frames.Any(frame => frame is null || frame.Width <= 0 || frame.Height <= 0 ||
                     !PreparedMediaAsset.IsValidReference(frame.Media) || frame.Media.Extension != ".png") ||
                 series.Frames.Select(frame => (frame.Width, frame.Height)).Distinct().Count() != series.Frames.Count ||
                 (series.LightFrames is null && series.LightSelectedFrame is not null) ||
                 (series.LightFrames is { } lightFrames &&
                  (lightFrames.Count == 0 ||
                   series.LightSelectedFrame is not { } lightIndex || lightIndex < 0 || lightIndex >= lightFrames.Count ||
                   lightFrames.Any(frame => frame is null || frame.Width <= 0 || frame.Height <= 0 ||
                       !PreparedMediaAsset.IsValidReference(frame.Media) || frame.Media.Extension != ".png") ||
                   lightFrames.Select(frame => (frame.Width, frame.Height)).Distinct().Count() != lightFrames.Count))))
                yield return "AUTOMATIC_ICON_SERIES";
        }
        if (document.Settings.BackgroundMode == WallBackgroundMode.Custom && document.Settings.BackgroundMedia is null)
            yield return "BACKGROUND_MEDIA_REQUIRED";
        if (document.Settings.BackgroundMedia is { } background && !PreparedMediaAsset.IsValidReference(background))
            yield return "BACKGROUND_MEDIA_REFERENCE";
        var grouped = MediaReferences(document).GroupBy(media => media.Sha256, StringComparer.Ordinal);
        if (grouped.Any(group => group.Distinct().Count() != 1)) yield return "MEDIA_ID_CONFLICT";
    }

    private void CheckMediaReferences(WallDocument document, bool contents = true)
    {
        var items = MediaById(document).Values.ToArray();
        RunParallel(items, media =>
        {
            var path = _paths.Media(media);
            if (contents ? !Verify(path, media.Sha256, media.Length) : !_files.GetPathInfo(path).Exists)
                throw new IOException($"Referenced original media is missing or changed: {media.Sha256}");
        });
    }

    private List<WallJournalMedia> PlanMedia(string commitId, WallDocument current, WallDocument proposed,
        IReadOnlyList<PreparedMediaAsset> prepared)
    {
        var before = MediaById(current);
        var after = MediaById(proposed);
        var supplied = new Dictionary<string, PreparedMediaAsset>(StringComparer.Ordinal);
        foreach (var asset in prepared)
        {
            if (asset is null || !PreparedMediaAsset.IsValidReference(asset.Reference) ||
                !after.TryGetValue(asset.Reference.Sha256, out var referenced) || referenced != asset.Reference)
                throw new InvalidDataException("Prepared media is not referenced by the proposed wall.");
            if (supplied.TryGetValue(asset.Reference.Sha256, out var prior) && prior.Reference != asset.Reference)
                throw new InvalidDataException("Conflicting prepared media.");
            supplied[asset.Reference.Sha256] = asset;
        }
        var all = new Dictionary<string, ManagedMediaReference>(before, StringComparer.Ordinal);
        foreach (var media in after.Values)
        {
            if (all.TryGetValue(media.Sha256, out var existing) && existing != media)
                throw new InvalidDataException("Existing immutable media cannot change its extension or length.");
            all[media.Sha256] = media;
        }
        var ordered = all.Values.OrderBy(media => media.Sha256, StringComparer.Ordinal).ToArray();
        var result = new List<WallJournalMedia>(ordered.Length);
        if (CanParallelRead && ordered.Length > 0)
        {
            var outcomes = new LocalFileVerifyResult[ordered.Length];
            RunParallelIndices(ordered.Length, index =>
            {
                var media = ordered[index];
                outcomes[index] = VerifyLocalFile(_paths.Media(media), media.Sha256, media.Length);
            });
            for (var index = 0; index < ordered.Length; index++)
            {
                var media = ordered[index];
                switch (outcomes[index])
                {
                    case LocalFileVerifyResult.Valid:
                        result.Add(new(media, false, null));
                        break;
                    case LocalFileVerifyResult.Invalid:
                        if (before.ContainsKey(media.Sha256)) throw new CurrentMediaInvalidException(media.Sha256);
                        throw new InvalidDataException("Existing media bytes do not match their digest.");
                    case LocalFileVerifyResult.Missing:
                        if (before.ContainsKey(media.Sha256)) throw new CurrentMediaInvalidException(media.Sha256);
                        if (!supplied.TryGetValue(media.Sha256, out var asset) || asset.Reference != media)
                            throw new InvalidDataException($"Original media has not been prepared: {media.Sha256}");
                        result.Add(new(media, true, MediaStageRelativePath(commitId, media.Sha256)));
                        break;
                }
            }
            return result;
        }
        foreach (var media in ordered)
        {
            var path = _paths.Media(media);
            if (_files.Exists(path))
            {
                if (!Verify(path, media.Sha256, media.Length))
                {
                    if (before.ContainsKey(media.Sha256)) throw new CurrentMediaInvalidException(media.Sha256);
                    throw new InvalidDataException("Existing media bytes do not match their digest.");
                }
                result.Add(new(media, false, null));
            }
            else
            {
                if (before.ContainsKey(media.Sha256)) throw new CurrentMediaInvalidException(media.Sha256);
                if (!supplied.TryGetValue(media.Sha256, out var asset) || asset.Reference != media)
                    throw new InvalidDataException($"Original media has not been prepared: {media.Sha256}");
                result.Add(new(media, true, MediaStageRelativePath(commitId, media.Sha256)));
            }
        }
        return result;
    }

    private void StageMedia(WallJournal journal, IReadOnlyList<PreparedMediaAsset> prepared)
    {
        foreach (var operation in journal.Media.Where(media => media.NewlyInstalled))
        {
            var asset = prepared.First(item => item.Reference == operation.Asset);
            var staged = MediaStagePath(journal.CommitId, operation.Asset.Sha256);
            _files.WriteAllBytes(staged, asset.CopyBytes());
            if (!Verify(staged, operation.Asset.Sha256, operation.Asset.Length))
                throw new IOException("Staged original media differs from prepared bytes.");
        }
    }

    private void InstallMedia(WallJournal journal, WallCommitTimings? timings = null)
    {
        using var mediaInstallTiming = timings?.Measure("store.media.install");
        foreach (var operation in journal.Media.Where(media => media.NewlyInstalled))
        {
            var target = _paths.Media(operation.Asset);
            _files.CreateDirectory(Path.GetDirectoryName(target)!);
            // Content-addressed originals are immutable. A late destination is a conflict,
            // never an invitation to overwrite an asset shared by another snapshot.
            _files.Move(MediaStagePath(journal.CommitId, operation.Asset.Sha256), target, false);
        }
        VerifyJournalMedia(journal);
    }

    private void VerifyJournalMedia(WallJournal journal, HashSet<ManagedMediaReference>? verifiedInAudit = null)
    {
        var items = new List<WallJournalMedia>(journal.Media.Count);
        foreach (var operation in journal.Media)
            if (verifiedInAudit is null || verifiedInAudit.Add(operation.Asset)) items.Add(operation);
        RunParallel(items, operation =>
        {
            if (!Verify(_paths.Media(operation.Asset), operation.Asset.Sha256, operation.Asset.Length))
                throw new IOException($"Journal media is missing or changed: {operation.Asset.Sha256}");
        });
    }

    private static void VerifyMediaCoverage(WallJournal journal, WallDocument snapshot)
    {
        var covered = journal.Media.ToDictionary(media => media.Asset.Sha256, media => media.Asset, StringComparer.Ordinal);
        foreach (var media in MediaById(snapshot).Values)
            if (!covered.TryGetValue(media.Sha256, out var actual) || actual != media)
                throw new IOException("Original media journal coverage is incomplete.");
    }

    private void RollbackMedia(WallJournal journal)
    {
        var installed = journal.Media.Where(media => media.NewlyInstalled).ToArray();
        if (installed.Length == 0) return;
        var proposedPath = _paths.Under("Staging", journal.CommitId, "state.tmp");
        if (!_files.Exists(proposedPath))
            proposedPath = _paths.Under("Recovery", "Entries", journal.CommitId, "new.snapshot.json");
        if (!_files.Exists(proposedPath) || Hash(_files.ReadAllBytes(proposedPath)) != journal.NewHash ||
            !TryReadDocument(proposedPath, out var proposed, out _))
            throw new IOException("New media ownership cannot be verified for rollback.");
        var expected = MediaById(proposed!);
        var protectedIds = ProtectedMediaIds(journal.CommitId);
        foreach (var operation in installed)
        {
            if (!expected.TryGetValue(operation.Asset.Sha256, out var reference) || reference != operation.Asset)
                throw new IOException("New media is not owned by the transaction snapshot.");
            // An unreadable retained snapshot makes deletion unsafe. Leaving a known orphan
            // is preferable to deleting an asset that a current or previous document still owns.
            if (protectedIds is null || protectedIds.Contains(reference.Sha256)) continue;
            // A stage that still exists was never moved into this destination. In particular,
            // do not delete a late file that caused the immutable Move(overwrite:false) to fail.
            if (_files.Exists(MediaStagePath(journal.CommitId, reference.Sha256))) continue;
            var path = _paths.Media(reference);
            if (!_files.Exists(path)) continue;
            if (!Verify(path, reference.Sha256, reference.Length))
                throw new IOException("New media changed before rollback.");
            _files.Delete(path);
            var directory = Path.GetDirectoryName(path)!;
            if (_files.ListFiles(directory).Count == 0 && _files.ListDirectories(directory).Count == 0)
                _files.DeleteDirectory(directory);
        }
    }

    private HashSet<string>? ProtectedMediaIds(string excludedCommitId)
    {
        try
        {
            using var protection = CaptureProtectedResourceSet(excludedCommitId);
            return protection.Complete ? new HashSet<string>(protection.Media, StringComparer.Ordinal) : null;
        }
        catch (Exception ex) when (IsStorageError(ex)) { return null; }
    }

    private string MediaStagePath(string commitId, string sha256) =>
        _paths.Under("Staging", commitId, "media-" + sha256 + ".tmp");

    private static string MediaStageRelativePath(string commitId, string sha256) =>
        $"Staging/{commitId}/media-{sha256}.tmp";

    private sealed record WallJournalMedia(ManagedMediaReference Asset, bool NewlyInstalled, string? StagedPath);

    private sealed class CurrentMediaInvalidException(string id)
        : IOException($"Current original media is missing or changed: {id}") { }
}
