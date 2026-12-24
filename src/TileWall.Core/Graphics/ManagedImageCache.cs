using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TileWall.Graphics;

/// <summary>Actual IO guard and bounded eviction for the image cache subtrees only.</summary>
internal sealed class ManagedImageCache(string root)
{
    private const long ProactiveHeadroomMinimumLimit = 1024L * 1024;
    // Strict lock ordering: _iconGate or _evictGate -> _leaseGate.
    // _leaseGate guards only the in-memory lease table and performs no disk IO.
    private readonly object _iconGate = new();
    private readonly object _evictGate = new();
    private readonly object _leaseGate = new();
    private readonly Dictionary<string, int> _leases = new(StringComparer.OrdinalIgnoreCase);
    // Capacity accounting for this instance's sole cache writer, never path or
    // content validation. Unknown/near-capacity state requires a fresh disk census.
    private long? _iconBytes;
    private readonly Dictionary<string, long> _iconFileBytes = new(StringComparer.OrdinalIgnoreCase);
    private long _iconBudgetCensuses;
    internal long IconBudgetCensusCount => Interlocked.Read(ref _iconBudgetCensuses);
    internal string Root { get; } = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
    internal string Under(params string[] segments)
    {
        if (segments.Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".." || s.IndexOfAny(['/', '\\', ':', '\0']) >= 0))
            throw new IOException("Invalid image cache path segment.");
        var result = Path.GetFullPath(Path.Combine([Root, .. segments]));
        RequireUnder(result); return result;
    }
    internal void Guard(string path)
    {
        try { GuardPath(path); }
        catch
        {
            if (TouchesIcons(path)) lock (_iconGate) ForgetIconBudget();
            throw;
        }
    }
    private void GuardPath(string path)
    {
        RequireUnder(path);
        var cursor = Path.GetPathRoot(path)!;
        foreach (var part in path[cursor.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            cursor = Path.Combine(cursor, part);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(cursor); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse point in image cache path.");
            if (cursor != path && (attributes & FileAttributes.Directory) == 0) throw new IOException("File in image cache directory path.");
        }
    }
    private void RequireUnder(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(path, Root, StringComparison.OrdinalIgnoreCase) && !path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Image cache path escapes its data root.");
    }
    internal void CreateDirectory(string path)
    {
        try { Guard(path); Directory.CreateDirectory(path); Guard(path); }
        catch
        {
            if (TouchesIcons(path)) lock (_iconGate) ForgetIconBudget();
            throw;
        }
    }
    internal async Task<string> StageAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var directory = Under("Cache", "Images", "Temp"); CreateDirectory(directory);
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp"); Guard(path);
        try { await File.WriteAllBytesAsync(path, bytes.ToArray(), ct).ConfigureAwait(false); }
        catch { Delete(path); throw; }
        Guard(path); return path;
    }
    internal void Publish(string staged, string destination)
    {
        if (!TouchesIcons(staged) && !TouchesIcons(destination)) { PublishFile(staged, destination); return; }
        lock (_iconGate)
        {
            if (TouchesIcons(staged) || TouchesIcons(destination)) ForgetIconBudget();
            PublishFile(staged, destination);
        }
    }
    private void PublishFile(string staged, string destination)
    {
        Guard(staged); CreateDirectory(Path.GetDirectoryName(destination)!); Guard(destination);
        File.Move(staged, destination, overwrite: true); Guard(destination);
    }
    internal void Delete(string path)
    {
        if (!TouchesIcons(path)) { Guard(path); if (File.Exists(path)) File.Delete(path); return; }
        lock (_iconGate)
        {
            try
            {
                Guard(path);
                if (File.Exists(path))
                {
                    if (TouchesIcons(path)) ForgetIconBudget();
                    File.Delete(path);
                }
                else ObserveIconFile(path, null);
            }
            catch { if (TouchesIcons(path)) ForgetIconBudget(); throw; }
        }
    }
    internal byte[] Read(string path, int maximumBytes)
    {
        var missing = false;
        try
        {
            Guard(path); var info = new FileInfo(path);
            if (!info.Exists)
            {
                ObserveIconFile(path, null);
                missing = true;
                throw new IOException("Missing image cache file.");
            }
            ObserveIconFile(path, info.Length);
            if (info.Length < 1 || info.Length > maximumBytes) throw new IOException("Oversized image cache file.");
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > maximumBytes) throw new IOException("Image cache file grew while being read.");
            return bytes;
        }
        catch
        {
            if (!missing && TouchesIcons(path)) lock (_iconGate) ForgetIconBudget();
            throw;
        }
    }
    internal IDisposable Lease(string path)
    {
        Guard(path);
        lock (_leaseGate) _leases[path] = _leases.GetValueOrDefault(path) + 1;
        try
        {
            if (File.Exists(path)) File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
            else if (Directory.Exists(path)) Directory.SetLastAccessTimeUtc(path, DateTime.UtcNow);
        }
        catch (IOException) { }
        return new ReadLease(this, path);
    }
    private sealed class ReadLease(ManagedImageCache cache, string path) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            lock (cache._leaseGate)
            {
                if (_released) return; _released = true;
                if (cache._leases[path] <= 1) cache._leases.Remove(path); else cache._leases[path]--;
            }
        }
    }
    internal void Evict(string directory, long limit, string pattern)
    {
        var touchesIcons = TouchesIcons(directory);
        lock (touchesIcons ? _iconGate : _evictGate)
        {
            if (touchesIcons) ForgetIconBudget();
            var files = EnumerateSafeFiles(directory)
                .Where(file => file.FullName.EndsWith(pattern, StringComparison.OrdinalIgnoreCase))
                .OrderBy(file => file.LastAccessTimeUtc)
                .ToArray();
            var bytes = files.Sum(file => file.Length);
            if (bytes <= limit) return;
            foreach (var file in files)
            {
                if (bytes <= limit) break;
                if (IsLeased(file.FullName)) continue;
                try { Guard(file.FullName); File.Delete(file.FullName); bytes -= file.Length; }
                catch (IOException) { }
            }
        }
    }

    // Native icon frames and their manifest are one eviction/publication unit.
    // The single writer reserves the complete package (including its mapping)
    // before staging, while readers lease the package directory.
    internal bool PublishIconPackage(string key, IReadOnlyDictionary<string, byte[]> payload,
        string mappingKey, byte[] mapping, long limit, CancellationToken token)
    {
        if (!IsKey(key) || !IsKey(mappingKey) || payload.Count < 2 ||
            !payload.ContainsKey("manifest.json") || payload.Any(pair =>
                pair.Value.Length == 0 || pair.Key != "manifest.json" &&
                !((pair.Key.EndsWith(".ico", StringComparison.Ordinal) || pair.Key.EndsWith(".png", StringComparison.Ordinal)) && IsKey(pair.Key[..^4]) ||
                  pair.Key.EndsWith(".pixels", StringComparison.Ordinal) && IsKey(pair.Key[..^7]))))
            throw new IOException("Invalid native icon package.");
        var required = checked(payload.Sum(pair => (long)pair.Value.Length) + mapping.LongLength);
        if (required > limit || required > 33L * 1024 * 1024) return false;
        lock (_iconGate)
        {
          try
          {
            token.ThrowIfCancellationRequested();
            var root = Under("Cache", "Images", "Icons");
            var packages = Path.Combine(root, "Packages");
            var mappings = Path.Combine(root, "Mappings");
            var destination = Path.Combine(packages, key);
            var mappingPath = Path.Combine(mappings, mappingKey + ".json");
            Guard(destination); Guard(mappingPath);
            var exists = Directory.Exists(destination);
            // An immutable key is reusable only after its whole payload matches.
            // Otherwise repeatedly publishing the same key would preserve a bad
            // plane forever even after the producer successfully rebuilt it.
            if (exists && !IconPackageMatches(destination, payload, token))
            {
                if (!DiscardIconDirectory(destination)) return false;
                exists = false;
            }
            Guard(mappingPath);
            var mappingExists = File.Exists(mappingPath);
            var previousMappingBytes = mappingExists ? new FileInfo(mappingPath).Length : 0;
            if (_iconBytes is not null &&
                (mappingExists ? !_iconFileBytes.TryGetValue(mappingPath, out var accountedMapping) || accountedMapping != previousMappingBytes
                    : _iconFileBytes.ContainsKey(mappingPath))) ForgetIconBudget();
            if (_iconBytes is not null && (exists
                ? payload.Any(pair => !_iconFileBytes.TryGetValue(Path.Combine(destination, pair.Key), out var length) || length != pair.Value.LongLength)
                : _iconFileBytes.ContainsKey(Path.Combine(destination, "manifest.json"))))
                ForgetIconBudget();
            var additional = checked((exists ? 0 : payload.Sum(pair => (long)pair.Value.Length)) + mapping.LongLength - previousMappingBytes);
            if (!MakeIconSpace(root, packages, mappings, additional, limit, destination, mappingPath, out var reservedBytes)) return false;
            // The existing gate reserves this entire publication. Do not publish
            // its accounted result until all staging cleanup has also succeeded.
            _iconBytes = null;
            var staging = Path.Combine(root, "Staging", Guid.NewGuid().ToString("N"));
            try
            {
                CreateDirectory(staging);
                if (!exists)
                {
                    var packageStage = Path.Combine(staging, "package"); CreateDirectory(packageStage);
                    foreach (var pair in payload)
                    {
                        token.ThrowIfCancellationRequested();
                        var path = Path.Combine(packageStage, pair.Key); Guard(path);
                        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        output.Write(pair.Value);
                    }
                    token.ThrowIfCancellationRequested();
                    CreateDirectory(packages); Guard(packageStage); Guard(destination);
                    Directory.Move(packageStage, destination);
                }
                token.ThrowIfCancellationRequested();
                var mapStage = Path.Combine(staging, "mapping.json"); Guard(mapStage);
                File.WriteAllBytes(mapStage, mapping); PublishFile(mapStage, mappingPath);
                Guard(destination); Directory.SetLastAccessTimeUtc(destination, DateTime.UtcNow);
            }
            finally { DeleteIconTree(staging); }
            foreach (var pair in payload) _iconFileBytes[Path.Combine(destination, pair.Key)] = pair.Value.LongLength;
            _iconFileBytes[mappingPath] = mapping.LongLength;
            _iconBytes = reservedBytes;
            return true;
          }
          catch { ForgetIconBudget(); throw; }
        }
    }

    private bool IconPackageMatches(string directory, IReadOnlyDictionary<string, byte[]> payload, CancellationToken token)
    {
        try
        {
            Guard(directory);
            var info = new DirectoryInfo(directory);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            var count = 0;
            foreach (var entry in info.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry is DirectoryInfo) return false;
                count++;
            }
            if (count != payload.Count) return false;
            foreach (var (name, expected) in payload)
            {
                token.ThrowIfCancellationRequested();
                if (!Read(Path.Combine(directory, name), expected.Length).AsSpan().SequenceEqual(expected)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal void DiscardIconPackage(string key)
    {
        if (!IsKey(key)) return;
        lock (_iconGate)
        {
            var directory = Under("Cache", "Images", "Icons", "Packages", key);
            try
            {
                Guard(directory);
                if (!Directory.Exists(directory))
                {
                    ObserveIconFile(Path.Combine(directory, "manifest.json"), null);
                    return;
                }
                DiscardIconDirectory(directory);
            }
            catch { ForgetIconBudget(); throw; }
        }
    }

    // Leaf-only cache cleanup can retain old empty package directories. They
    // consume no accounted bytes, so removing one must not force a full census.
    // Missing accounted files or any remaining entry still invalidates the ledger.
    private bool DiscardIconDirectory(string directory)
    {
        Guard(directory);
        var prefix = directory + Path.DirectorySeparatorChar;
        var emptyUnaccounted = _iconBytes is not null &&
            !_iconFileBytes.Keys.Any(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) &&
            !Directory.EnumerateFileSystemEntries(directory).Any();
        if (!emptyUnaccounted) ForgetIconBudget();
        if (IsLeased(directory)) return false;
        if (emptyUnaccounted)
        {
            Guard(directory);
            // A late file must make deletion fail, never be recursively erased
            // while the old empty observation keeps capacity accounting valid.
            Directory.Delete(directory, recursive: false);
            Guard(directory);
            if (File.Exists(directory) || Directory.Exists(directory))
                throw new IOException("Icon cache directory changed during empty-directory removal.");
        }
        else DeleteIconTree(directory);
        return true;
    }

    private bool MakeIconSpace(string root, string packages, string mappings, long additional, long limit, string keep, string keepMapping,
        out long reservedBytes)
    {
        var headroom = Math.Min(8L * 1024 * 1024, Math.Max(1, limit / 16));
        if (_iconBytes is { } accounted && checked(accounted + additional) is var planned &&
            planned >= 0 && planned < limit - headroom)
        { reservedBytes = planned; return true; }
        var bytes = ReadIconBudget(root);
        reservedBytes = checked(bytes + additional);
        var proactiveReclaim = limit >= ProactiveHeadroomMinimumLimit && reservedBytes >= limit - headroom;
        if (reservedBytes >= 0 && reservedBytes <= limit && !proactiveReclaim) return true;

        var evictTarget = Math.Max(0L, limit - Math.Min(limit / 4, headroom * 2));
        var candidates = new List<(int Priority, string Path, DateTime Used, bool Directory, string? PackageKey, long KnownBytes)>();
        var referencedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mappingsByPackage = new Dictionary<string, List<(string Path, long Length)>>(StringComparer.OrdinalIgnoreCase);
        var mappingEntries = new List<(string Path, DateTime Used, long Length)>();
        var jsonMappingCount = 0;
        var nonJsonMappingCount = 0;

        Guard(mappings);
        if (Directory.Exists(mappings))
        {
            foreach (var entry in new DirectoryInfo(mappings).EnumerateFileSystemInfos("*.json"))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse point in image cache path.");
                if (entry is not FileInfo file) continue;
                var isValidName = IsKey(Path.GetFileNameWithoutExtension(file.Name));
                if (TryReadMappingPackageKey(file.FullName, out var packageKey))
                {
                    jsonMappingCount++;
                    if (packageKey is not null)
                    {
                        referencedPackages.Add(packageKey);
                        if (!file.FullName.Equals(keepMapping, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!mappingsByPackage.TryGetValue(packageKey, out var list))
                                mappingsByPackage[packageKey] = list = [];
                            list.Add((file.FullName, file.Length));
                        }
                    }
                }
                else nonJsonMappingCount++;
                if (!file.FullName.Equals(keepMapping, StringComparison.OrdinalIgnoreCase) && isValidName)
                    mappingEntries.Add((file.FullName, file.LastAccessTimeUtc, file.Length));
            }
        }

        // Only classify unreferenced orphan packages when mappings use JSON metadata
        // (or no mappings exist). Synthetic binary mappings fall back to pure LRU.
        var canClassifyOrphans = jsonMappingCount > 0 || nonJsonMappingCount == 0;
        var mappingPriority = canClassifyOrphans ? 3 : 2;
        foreach (var mapping in mappingEntries)
            candidates.Add((mappingPriority, mapping.Path, mapping.Used, false, null, mapping.Length));

        Guard(packages);
        if (Directory.Exists(packages))
        {
            foreach (var entry in new DirectoryInfo(packages).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse point in image cache path.");
                if (entry is not DirectoryInfo dir) continue;
                if (dir.FullName.Equals(keep, StringComparison.OrdinalIgnoreCase) || !IsKey(dir.Name)) continue;
                var priority = canClassifyOrphans && !referencedPackages.Contains(dir.Name) ? 1 : 2;
                candidates.Add((priority, dir.FullName, dir.LastAccessTimeUtc, true, dir.Name, 0));
            }
        }

        var stages = Path.Combine(root, "Staging"); Guard(stages);
        if (Directory.Exists(stages))
        {
            foreach (var entry in new DirectoryInfo(stages).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse point in image cache path.");
                if (entry is DirectoryInfo dir && Guid.TryParseExact(dir.Name, "N", out _))
                    candidates.Add((0, dir.FullName, DateTime.MinValue, true, null, 0));
            }
        }

        var deletedAny = false;
        foreach (var candidate in candidates.OrderBy(item => item.Priority).ThenBy(item => item.Used))
        {
            // Always sweep leftover staging and dead unreferenced orphan packages in production
            // once a near-capacity census is already running; stop LRU eviction once below evictTarget.
            var deadGarbage = candidate.Priority <= 1 && proactiveReclaim;
            if (bytes + additional <= evictTarget && !deadGarbage) break;
            if (IsLeased(candidate.Path)) continue;
            try
            {
                Guard(candidate.Path);
                var length = candidate.Directory
                    ? EnumerateSafeFiles(candidate.Path).Sum(file => file.Length)
                    : candidate.KnownBytes;
                if (candidate.Directory) DeleteIconTree(candidate.Path);
                else if (File.Exists(candidate.Path)) File.Delete(candidate.Path);
                bytes -= length;
                deletedAny = true;

                // When evicting a referenced package, also remove its now-dangling mappings.
                if (candidate.Directory && candidate.PackageKey is { } evictedKey &&
                    mappingsByPackage.TryGetValue(evictedKey, out var dependentMappings))
                {
                    foreach (var dependent in dependentMappings)
                    {
                        if (IsLeased(dependent.Path)) continue;
                        try
                        {
                            Guard(dependent.Path);
                            if (File.Exists(dependent.Path))
                            {
                                File.Delete(dependent.Path);
                                bytes -= dependent.Length;
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        // A failed tree delete may have removed only part of its payload. Never
        // grant capacity from an assumed whole-tree deletion or a stale length.
        if (deletedAny)
        {
            bytes = ReadIconBudget(root);
            reservedBytes = checked(bytes + additional);
        }
        if (reservedBytes >= 0 && reservedBytes <= limit) return true;
        ForgetIconBudget();
        return false;
    }

    private long ReadIconBudget(string root)
    {
        ForgetIconBudget();
        Interlocked.Increment(ref _iconBudgetCensuses);
        long bytes = 0;
        foreach (var file in EnumerateSafeFiles(root))
        {
            bytes += file.Length;
            _iconFileBytes[file.FullName] = file.Length;
        }
        _iconBytes = bytes;
        return bytes;
    }

    private void ForgetIconBudget()
    {
        _iconBytes = null;
        _iconFileBytes.Clear();
    }

    private void ObserveIconFile(string path, long? length)
    {
        if (!TouchesIcons(path)) return;
        lock (_iconGate)
        {
            if (_iconBytes is null) return;
            var known = _iconFileBytes.TryGetValue(path, out var accounted);
            // An ordinary unrecorded miss is zero bytes, not a failed census.
            if (length is null ? known : !known || accounted != length) ForgetIconBudget();
        }
    }

    private bool TouchesIcons(string path)
    {
        var icons = Path.Combine(Root, "Cache", "Images", "Icons");
        return path.Equals(icons, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(icons + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsLeased(string path)
    {
        lock (_leaseGate)
            return _leases.Keys.Any(lease =>
                lease.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                lease.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(lease + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private void DeleteIconTree(string path)
    {
        Guard(path);
        if (!Directory.Exists(path)) return;
        DeleteSafeTreeCore(new DirectoryInfo(path));
    }

    private static void DeleteSafeTreeCore(DirectoryInfo directory)
    {
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Reparse point in image cache path.");
        foreach (var entry in directory.EnumerateFileSystemInfos().ToArray())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Reparse point in image cache path.");
            if (entry is DirectoryInfo child) DeleteSafeTreeCore(child);
            else File.Delete(entry.FullName);
        }
        directory.Delete(recursive: false);
    }

    private static bool TryReadMappingPackageKey(string mappingPath, out string? packageKey)
    {
        packageKey = null;
        try
        {
            var bytes = File.ReadAllBytes(mappingPath);
            if (bytes.Length == 0 || bytes.Length > 128 * 1024 || bytes[0] != (byte)'{') return false;
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("PackageKey", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.String)
                {
                    var value = property.Value.GetString();
                    if (value is not null && IsKey(value))
                    {
                        packageKey = value;
                        return true;
                    }
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool IsKey(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private IEnumerable<(string FullName, long Length, DateTime LastAccessTimeUtc)> EnumerateSafeFiles(string directory)
    {
        Guard(directory);
        if (!Directory.Exists(directory)) yield break;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(directory));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Reparse point in image cache path.");
            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse point in image cache path.");
                if (entry is DirectoryInfo child) pending.Push(child);
                else if (entry is FileInfo file) yield return (file.FullName, file.Length, file.LastAccessTimeUtc);
            }
        }
    }
    internal static string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
