using System.IO.Compression;
using System.Security.Cryptography;
using TileWall.Core.Configuration;

namespace TileWall.Core.Exchange;

public sealed partial class WallPackageWriter
{
    private const string PreviewPath = "preview.jpg";

    public static async Task<WallPackageExportDestination> InspectDestinationAsync(string destination,
        CancellationToken token = default, WallPackageReader? reader = null)
    {
        var zipPath = NormalizeDestination(destination);
        var jpegPath = Path.ChangeExtension(zipPath, ".jpg");
        var zipHash = await DestinationHashAsync(zipPath, null, null, token).ConfigureAwait(false);
        var jpegHash = await DestinationHashAsync(jpegPath, null, null, token).ConfigureAwait(false);
        if (jpegHash is not null)
        {
            if (zipHash is null || reader is null)
                throw new IOException("Choose another name. The existing JPG could not be verified as an export companion: " + jpegPath);
            try
            {
                var oldJpeg = await ReadSharePreviewAsync(zipPath, null, null, zipHash, new(), token).ConfigureAwait(false);
                if (WallPackageJson.Hash(oldJpeg) != jpegHash ||
                    !await MatchesBytesAsync(jpegPath, oldJpeg, null, null, token).ConfigureAwait(false))
                    throw new InvalidDataException("The existing JPG differs from the preview in the ZIP.");
                await reader.VerifyPreviewJpegAsync(oldJpeg, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                UnauthorizedAccessException or System.Text.Json.JsonException or OverflowException)
            {
                throw new IOException("Choose another name. The existing JPG could not be verified as an export companion: " +
                    jpegPath + ". " + ex.Message, ex);
            }
        }
        return new(zipPath, jpegPath, zipHash, jpegHash);
    }

    private static async Task<byte[]> ReadSharePreviewAsync(string path, string? dataRoot, IReadOnlySet<string>? protectedSources,
        string expectedHash, WallPackageLimits limits, CancellationToken token)
    {
        GuardDestination(path, dataRoot, protectedSources);
        using var file = new LocalFileStore().OpenReadProtected(path);
        WallPackageZip.Preflight(file, limits, token);
        var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        if (actualHash != expectedHash) throw new IOException("The export ZIP changed during preview validation.");
        file.Position = 0;
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        var entries = WallPackageZip.ReadEntries(zip, limits);
        if (!entries.TryGetValue("manifest.json", out var manifestEntry) || manifestEntry.FullName != "manifest.json" ||
            !entries.TryGetValue(PreviewPath, out var preview) || preview.FullName != PreviewPath)
            throw new InvalidDataException("The ZIP contains no identifiable share preview.");
        var manifest = WallPackageJson.DeserializeManifest(
            await WallPackageZip.ReadAsync(manifestEntry, limits.MaximumManifestBytes, token).ConfigureAwait(false), out var legacy);
        if (legacy || manifest.FormatId != WallPackageManifest.CurrentFormatId || string.IsNullOrWhiteSpace(manifest.AppVersion) ||
            !WallPackageJson.ValidHash(manifest.ContentFingerprint) ||
            manifest.Files is null || !manifest.Files.Any(item => item is { Path: "wall.json", Purpose: "wall" }) ||
            !entries.TryGetValue("wall.json", out var wall) || wall.FullName != "wall.json")
            throw new InvalidDataException("The ZIP contains no identifiable TileWall export manifest.");
        return await WallPackageZip.ReadAsync(preview, limits.MaximumFileBytes, token).ConfigureAwait(false);
    }

    private static async Task<bool> MatchesBytesAsync(string path, ReadOnlyMemory<byte> bytes, string? dataRoot,
        IReadOnlySet<string>? protectedSources, CancellationToken token)
    {
        GuardDestination(path, dataRoot, protectedSources);
        using var file = new LocalFileStore().OpenReadProtected(path);
        if (file.Length != bytes.Length) return false;
        var buffer = new byte[Math.Min(64 * 1024, bytes.Length)];
        for (var position = 0; position < bytes.Length;)
        {
            var count = Math.Min(buffer.Length, bytes.Length - position);
            await file.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            if (!buffer.AsSpan(0, count).SequenceEqual(bytes.Span.Slice(position, count))) return false;
            position += count;
        }
        return true;
    }

    private async Task<WallPackageWriteResult> PublishPairAsync(PairOutput jpeg, PairOutput zip, string dataRoot,
        IReadOnlySet<string> protectedSources, string fingerprint, CancellationToken token)
    {
        Task<string?> Hash(string path, CancellationToken cancellation = default) =>
            DestinationHashAsync(path, dataRoot, protectedSources, cancellation);
        void Guard(string path) => GuardDestination(path, dataRoot, protectedSources);

        async Task CheckDestinationUnchanged(PairOutput output, CancellationToken cancellation = default)
        {
            if (await Hash(output.Destination, cancellation).ConfigureAwait(false) != output.OriginalHash)
                throw new IOException("Export target changed after confirmation: " + output.Destination);
        }
        string ReserveRecoveryPath(PairOutput output)
        {
            var path = Path.Combine(Path.GetDirectoryName(output.Destination)!, ".tilewall-preserved-" + Guid.NewGuid().ToString("N") + ".bak");
            Guard(path);
            if (new LocalFileStore().GetPathInfo(path).Exists) throw new IOException("Export preservation path is occupied: " + path);
            return path;
        }
        async Task PublishOutput(PairOutput output)
        {
            if (await Hash(output.Temporary).ConfigureAwait(false) != output.NewHash)
                throw new IOException("Generated export file changed: " + output.Temporary);
            await CheckDestinationUnchanged(output).ConfigureAwait(false);
            if (output.OriginalHash is not null) output.Backup = ReserveRecoveryPath(output);
            Guard(output.Temporary);
            Guard(output.Destination);
            output.Attempted = true;
            _publish(output.Temporary, output.Destination, output.Backup);
        }
        async Task<PairState> Observe(PairOutput output) =>
            new(await Hash(output.Destination).ConfigureAwait(false),
                output.Backup is { } backup ? await Hash(backup).ConfigureAwait(false) : null);

        async Task Undo(PairOutput output)
        {
            var before = await Observe(output).ConfigureAwait(false);
            if (!before.Published(output)) return;
            output.Displaced = ReserveRecoveryPath(output);
            Guard(output.Destination);
            if (output.Backup is { } backup)
            {
                Guard(backup);
                // Replacement saves even a file that changed between the check and the operation.
                File.Replace(backup, output.Destination, output.Displaced);
            }
            else File.Move(output.Destination, output.Displaced, overwrite: false);
            if (await Hash(output.Displaced).ConfigureAwait(false) != output.NewHash)
            {
                // A concurrent replacement may have won after our check. Put its bytes back when the
                // original path is still in the state that our restoration put there.
                if ((await Observe(output).ConfigureAwait(false)).Unchanged(output))
                {
                    Guard(output.Displaced);
                    Guard(output.Destination);
                    if (output.OriginalHash is null) File.Move(output.Displaced, output.Destination, overwrite: false);
                    else
                    {
                        output.Backup = ReserveRecoveryPath(output);
                        File.Replace(output.Displaced, output.Destination, output.Backup);
                    }
                    output.Displaced = null;
                }
                throw new IOException("An export target changed during restoration: " + output.Destination);
            }
            if (!(await Observe(output).ConfigureAwait(false)).Unchanged(output))
                throw new IOException("An export target changed during restoration: " + output.Destination);
            Guard(output.Displaced);
            File.Delete(output.Displaced);
            output.Displaced = null;
        }

        WallPackageWriteResult Preserve(WallPackageWriteStatus status, string? diagnostic)
        {
            var material = new[] { jpeg.Temporary, zip.Temporary, jpeg.Backup, zip.Backup, jpeg.Displaced, zip.Displaced }
                .OfType<string>().Where(File.Exists).ToArray();
            return new(status, status == WallPackageWriteStatus.Saved ? fingerprint : null,
                diagnostic + "\n" + jpeg.Destination + "\n" + zip.Destination,
                material.Length == 0 ? null : string.Join(Environment.NewLine, material));
        }

        await CheckDestinationUnchanged(jpeg, token).ConfigureAwait(false);
        await CheckDestinationUnchanged(zip, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        string? diagnostic = null;
        try
        {
            _beforePublish?.Invoke();
            await PublishOutput(jpeg).ConfigureAwait(false);
            if (!(await Observe(jpeg).ConfigureAwait(false)).Published(jpeg))
                throw new IOException("The JPG could not be confirmed before publishing the ZIP.");
            await PublishOutput(zip).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsPublicationException(ex)) { diagnostic = ex.Message; }

        try
        {
            var image = await Observe(jpeg).ConfigureAwait(false);
            var archive = await Observe(zip).ConfigureAwait(false);
            if (image.Published(jpeg) && archive.Published(zip))
            {
                try
                {
                    foreach (var output in new[] { jpeg, zip })
                        if (output.Backup is { } backup)
                        {
                            if (await Hash(backup).ConfigureAwait(false) != output.OriginalHash)
                                return Preserve(WallPackageWriteStatus.DestinationChanged, "The preserved prior export changed: " + backup);
                            Guard(backup);
                            File.Delete(backup);
                        }
                }
                catch (Exception ex) when (IsPublicationException(ex))
                { return Preserve(WallPackageWriteStatus.Saved, "The export was verified, and its preservation file could not be removed: " + ex.Message); }
                return new(WallPackageWriteStatus.Saved, fingerprint);
            }
            if (image.Published(jpeg) && archive.DestinationHash != zip.NewHash) await Undo(jpeg).ConfigureAwait(false);
            if (archive.Published(zip) && image.DestinationHash != jpeg.NewHash) await Undo(zip).ConfigureAwait(false);
            if ((await Observe(jpeg).ConfigureAwait(false)).Unchanged(jpeg) && (await Observe(zip).ConfigureAwait(false)).Unchanged(zip))
                return new(WallPackageWriteStatus.IoFailure, Diagnostic: diagnostic ?? "The two export files could not be published together.");
            return Preserve(WallPackageWriteStatus.DestinationChanged, diagnostic ?? "An export file changed while the pair was published.");
        }
        catch (Exception ex) when (IsPublicationException(ex))
        {
            return Preserve(WallPackageWriteStatus.ResultUnknown, "Could not confirm or restore the export pair: " + ex.Message);
        }
    }

    private static bool IsPublicationException(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException;

    private sealed record PairOutput(string Destination, string Temporary, string NewHash, string? OriginalHash)
    {
        public bool Attempted { get; set; }
        public string? Backup { get; set; }
        public string? Displaced { get; set; }
    }

    private sealed record PairState(string? DestinationHash, string? BackupHash)
    {
        public bool Published(PairOutput output) => output.Attempted && DestinationHash == output.NewHash && BackupHash == output.OriginalHash;
        public bool Unchanged(PairOutput output) => DestinationHash == output.OriginalHash && BackupHash is null;
    }
}
