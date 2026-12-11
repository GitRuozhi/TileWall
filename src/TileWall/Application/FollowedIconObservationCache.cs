using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TileWall.Core.Configuration;
using TileWall.Core.Storage;
using TileWall.Core.Wall;

namespace TileWall.ApplicationModel;

// Cache only stamps of unchanged series. Paths and binding permissions come from the committed wall.
internal sealed class FollowedIconObservationCache(string root)
{
    private const int MaximumBytes = 1024 * 1024;
    private readonly LocalFileStore _files = new();

    public static string Key(FollowedIconSource source, AutomaticIconSeries series)
    {
        var frames = string.Join("|", series.Frames.Select(frame => $"{frame.Media.Sha256}:{frame.Width}:{frame.Height}"));
        var value = $"followed-v1|{source.Kind}|{source.Source}|{source.Resource}|{source.ResourceIndex}|" +
            $"{source.BackingFiles}|{series.Identity}|{frames}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    public Dictionary<string, string> Read()
    {
        try
        {
            var paths = new WallStoragePaths(_files, root);
            var path = paths.Under("Cache", "FollowedIconFacts.json");
            paths.Guard(path);
            using var input = _files.OpenReadProtected(path);
            if (input.Length is < 1 or > MaximumBytes) return new(StringComparer.Ordinal);
            var result = JsonSerializer.Deserialize<Dictionary<string, string>>(input);
            paths.Guard(path);
            if (result is not null && result.All(item => IsHash(item.Key) && IsHash(item.Value))) return result;
        }
        catch (Exception ex) when (Recoverable(ex)) { }
        return new(StringComparer.Ordinal);
    }

    public void Publish(Dictionary<string, string> facts)
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(facts);
            if (bytes.Length > MaximumBytes) return;
            var paths = new WallStoragePaths(_files, root);
            var directory = paths.Under("Cache");
            var path = paths.Under("Cache", "FollowedIconFacts.json");
            var staging = paths.Under("Cache", "FollowedIconFacts-" + Guid.NewGuid().ToString("N") + ".tmp");
            paths.Guard(directory);
            _files.CreateDirectory(directory);
            paths.Guard(staging);
            try
            {
                using (var file = _files.CreateNewStream(staging)) file.Write(bytes);
                paths.Guard(staging);
                paths.Guard(path);
                _files.Move(staging, path, overwrite: true);
            }
            finally
            {
                paths.Guard(staging);
                _files.Delete(staging);
            }
        }
        catch (Exception ex) when (Recoverable(ex)) { }
    }

    private static bool Recoverable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException;

    private static bool IsHash(string? text) => text is { Length: 64 } && text.All(Uri.IsHexDigit);
}
