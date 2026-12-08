using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TileWall.Core.Application;
using TileWall.Core.Configuration;

namespace TileWall.Core.Storage;

/// <summary>A small, replaceable UI preference; expanding a menu never commits wall content.</summary>
public sealed class MenuStartStateStore
{
    private readonly IFileStore _files;
    private readonly WallStoragePaths _paths;
    public MenuStartStateStore(IFileStore files, string dataRoot)
    {
        _paths = new(files, dataRoot);
        _files = new GuardedWallFiles(files, _paths);
    }

    public MenuGroupExpansion Read()
        => Read(_paths.Under("menu-start.json"), null);

    /// <summary>Reads this display's expansion state, or the supplied initial state on first use.</summary>
    public MenuGroupExpansion ReadSecondary(string displayDeviceName, IEnumerable<string>? initialExpanded = null)
    {
        var key = SecondaryKey(displayDeviceName);
        return Read(_paths.Under($"menu-start-display-{key}.json"), initialExpanded);
    }

    private MenuGroupExpansion Read(string path, IEnumerable<string>? initialExpanded)
    {
        if (!_files.Exists(path)) return new(initialExpanded);
        var bytes = _files.ReadAllBytes(path);
        if (bytes.Length > 16384) throw new InvalidDataException("Menu state is too large.");
        return new(JsonSerializer.Deserialize<string[]>(bytes));
    }

    public void Write(IReadOnlyList<string> expanded)
    {
        var path = _paths.Under("menu-start.json");
        var temporary = _paths.Under("menu-start.tmp");
        Write(path, temporary, expanded);
    }

    public void WriteSecondary(string displayDeviceName, IReadOnlyList<string> expanded)
    {
        var key = SecondaryKey(displayDeviceName);
        var path = _paths.Under($"menu-start-display-{key}.json");
        var temporary = _paths.Under($"menu-start-display-{key}.tmp");
        Write(path, temporary, expanded);
    }

    private void Write(string path, string temporary, IReadOnlyList<string> expanded)
    {
        _files.CreateDirectory(_paths.Root);
        _files.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new MenuGroupExpansion(expanded).Expanded));
        _files.Move(temporary, path, true);
    }

    private static string SecondaryKey(string displayDeviceName)
    {
        if (string.IsNullOrWhiteSpace(displayDeviceName) || displayDeviceName.Length > 256)
            throw new ArgumentException("A stable display device name is required.", nameof(displayDeviceName));
        var canonical = displayDeviceName.Trim().ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}
