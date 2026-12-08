using System.Buffers.Binary;
using System.IO.Compression;

namespace TileWall.Core.Exchange;

internal static class WallPackageZip
{
    internal static Dictionary<string, ZipArchiveEntry> ReadEntries(ZipArchive zip, WallPackageLimits limits)
    {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            var path = NormalizePath(entry.FullName);
            if (path != entry.FullName || !entries.TryAdd(path, entry) || entry.Length > limits.MaximumFileBytes ||
                (total = checked(total + entry.Length)) > limits.MaximumExpandedBytes)
                throw new InvalidDataException("Duplicate package path or excessive expansion.");
        }
        if (entries.Count > limits.MaximumEntries) throw new InvalidDataException("Too many package files.");
        return entries;
    }

    internal static string NormalizePath(string path)
    {
        var normalized = path.Replace('\\', '/');
        var parts = normalized.Split('/');
        if (normalized.Length is < 1 or > 1024 || parts.Any(p => p.Length == 0 || p is "." or ".." ||
                p.EndsWith('.') || p.EndsWith(' ') || p.Any(c => c < 32 || "<>:\"|?*".Contains(c))))
            throw new InvalidDataException("Unsafe package path.");
        return normalized;
    }

    // Inspect only bounded ZIP metadata before ZipArchive allocates its entry table.
    // No decompression implementation lives here; payloads use the .NET ZIP reader.
    internal static void Preflight(Stream stream, WallPackageLimits limits, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!stream.CanSeek) throw new InvalidDataException("Invalid ZIP container.");
        var streamLength = stream.Length;
        if (streamLength < 22) throw new InvalidDataException("Invalid ZIP container.");
        // A legitimate stored/deflated container is bounded by the expansion budget,
        // deflate overhead and the maximum ZIP header/extra/comment fields. Reject huge
        // sparse prefixes before the whole-package confirmation hash reads them.
        var maximumContainerBytes = checked(limits.MaximumExpandedBytes + limits.MaximumExpandedBytes / 100 +
            limits.MaximumMetadataBytes);
        if (streamLength > maximumContainerBytes) throw new InvalidDataException("ZIP physical size exceeds its metadata and payload budget.");
        var tail = new byte[(int)Math.Min(streamLength, 65557)];
        stream.Position = streamLength - tail.Length; stream.ReadExactly(tail);
        var end = -1;
        for (var i = tail.Length - 22; i >= 0; --i)
            if (U32(tail, i) == 0x06054b50 && i + 22 + U16(tail, i + 20) == tail.Length) { end = i; break; }
        if (end < 0 || U16(tail, end + 4) != 0 || U16(tail, end + 6) != 0)
            throw new InvalidDataException("Unsupported multi-disk ZIP.");
        long count = U16(tail, end + 10), size = U32(tail, end + 12), offset = U32(tail, end + 16);
        if (U16(tail, end + 8) != count) throw new InvalidDataException("Multi-disk ZIP entry count.");
        var endOffset = streamLength - tail.Length + end;
        if (count == ushort.MaxValue || size == uint.MaxValue || offset == uint.MaxValue)
        {
            if (endOffset < 20) throw new InvalidDataException("Missing ZIP64 locator.");
            stream.Position = endOffset - 20; var locator = new byte[20]; stream.ReadExactly(locator);
            if (U32(locator, 0) != 0x07064b50 || U32(locator, 4) != 0 || U32(locator, 16) != 1)
                throw new InvalidDataException("Invalid ZIP64 locator.");
            var zip64Offset = I64(locator, 8);
            if (zip64Offset < 0 || zip64Offset > endOffset - 56) throw new InvalidDataException("Invalid ZIP64 offset.");
            stream.Position = zip64Offset; var record = new byte[56]; stream.ReadExactly(record);
            if (U32(record, 0) != 0x06064b50 || U32(record, 16) != 0 || U32(record, 20) != 0 ||
                I64(record, 24) != I64(record, 32)) throw new InvalidDataException("Invalid ZIP64 directory.");
            count = I64(record, 32); size = I64(record, 40); offset = I64(record, 48);
        }
        if (count is < 1 || count > limits.MaximumEntries || size < 0 || size > limits.MaximumMetadataBytes || offset < 0 ||
            size > streamLength || offset > streamLength - size || offset + size > endOffset)
            throw new InvalidDataException("ZIP directory exceeds its budget.");
        stream.Position = offset;
        var header = new byte[46]; long expanded = 0, compressed = 0;
        for (long i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (stream.Position > offset + size - header.Length) throw new InvalidDataException("Truncated ZIP directory.");
            stream.ReadExactly(header);
            var nameLength = U16(header, 28); var extra = U16(header, 30); var comment = U16(header, 32);
            var variableLength = nameLength + extra + comment;
            if (U32(header, 0) != 0x02014b50 || nameLength is < 1 or > 1024 || U16(header, 34) != 0 ||
                (U16(header, 8) & 1) != 0 || variableLength > offset + size - stream.Position)
                throw new InvalidDataException("Invalid or excessive ZIP entry metadata.");

            var nextHeader = stream.Position + variableLength;
            long length = U32(header, 24), compressedLength = U32(header, 20);
            if (length == uint.MaxValue || compressedLength == uint.MaxValue)
            {
                stream.Seek(nameLength, SeekOrigin.Current);
                (length, compressedLength) = ReadZip64Sizes(stream, extra, length, compressedLength,
                    U32(header, 42) == uint.MaxValue);
            }

            if (length < 0 || length > limits.MaximumFileBytes || length > limits.MaximumExpandedBytes - expanded)
                throw new InvalidDataException("ZIP expansion exceeds its budget.");
            if (compressedLength < 0 || compressedLength > streamLength - compressed)
                throw new InvalidDataException("ZIP compressed sizes exceed the container length.");
            expanded += length;
            compressed += compressedLength;
            stream.Position = nextHeader;
        }
        if (stream.Position != offset + size) throw new InvalidDataException("Unexpected ZIP directory data.");
        // The whole physical container includes local extra fields, comments,
        // data descriptors and any unreferenced prefix. Bound their aggregate too.
        if (streamLength - compressed > limits.MaximumMetadataBytes)
            throw new InvalidDataException("ZIP metadata exceeds its aggregate budget.");
        stream.Position = 0;
    }

    private static (long Length, long CompressedLength) ReadZip64Sizes(Stream stream, int remaining, long length,
        long compressedLength, bool hasLocalOffset)
    {
        var hasLength = length == uint.MaxValue;
        var hasCompressedLength = compressedLength == uint.MaxValue;
        Span<byte> sizes = stackalloc byte[2 * sizeof(long)];
        var extraHeader = sizes[..4];
        while (remaining >= extraHeader.Length)
        {
            stream.ReadExactly(extraHeader);
            var tag = BinaryPrimitives.ReadUInt16LittleEndian(extraHeader);
            var fieldLength = BinaryPrimitives.ReadUInt16LittleEndian(extraHeader[2..]);
            remaining -= extraHeader.Length;
            if (fieldLength > remaining) break;
            if (tag != 0x0001)
            {
                stream.Seek(fieldLength, SeekOrigin.Current);
                remaining -= fieldLength;
                continue;
            }

            // The central directory carries only the marked ZIP64 values, in spec order.
            var sizeBytes = (hasLength ? sizeof(long) : 0) + (hasCompressedLength ? sizeof(long) : 0);
            if (fieldLength != sizeBytes + (hasLocalOffset ? sizeof(long) : 0)) break;
            stream.ReadExactly(sizes[..sizeBytes]);
            if (hasLength) length = BinaryPrimitives.ReadInt64LittleEndian(sizes);
            if (hasCompressedLength)
                compressedLength = BinaryPrimitives.ReadInt64LittleEndian(sizes[(hasLength ? sizeof(long) : 0)..]);
            return (length, compressedLength);
        }
        throw new InvalidDataException("Missing or invalid ZIP64 entry sizes.");
    }

    internal static async Task<byte[]> ReadAsync(ZipArchiveEntry entry, long maximum, CancellationToken token)
    {
        if (entry.Length < 0 || entry.Length > maximum || entry.Length > int.MaxValue)
            throw new InvalidDataException("Package file exceeds its budget.");
        using var input = entry.Open();
        using var output = new MemoryStream((int)entry.Length);
        var buffer = new byte[64 * 1024]; long actual = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) break;
            actual += read;
            if (actual > maximum || actual > entry.Length) throw new InvalidDataException("Actual ZIP expansion exceeds its declaration.");
            output.Write(buffer, 0, read);
        }
        if (actual != entry.Length) throw new InvalidDataException("Truncated ZIP payload.");
        return output.ToArray();
    }

    private static ushort U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));
    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
    private static long I64(byte[] bytes, int offset) => BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset));
}
