using System.Buffers.Binary;
using System.IO.Compression;

namespace TileWall.Core.Imaging;

/// <summary>
/// Pure managed RFC 2083 PNG encoder for premultiplied BGRA8 icon planes.
/// Avoids WinRT BitmapEncoder async COM/apartment hops that can stall indefinitely
/// under repeated background encoding on Windows 10.
/// </summary>
public static class PngPixelEncoder
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] ChunkIhdr = "IHDR"u8.ToArray();
    private static readonly byte[] ChunkIdat = "IDAT"u8.ToArray();
    private static readonly byte[] ChunkIend = "IEND"u8.ToArray();
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] EncodePremultipliedBgra(ReadOnlySpan<byte> bgraPremultiplied, int width, int height)
    {
        if (width < 1) throw new ArgumentOutOfRangeException(nameof(width));
        if (height < 1) throw new ArgumentOutOfRangeException(nameof(height));
        var rowBytes = checked(width * 4);
        var expectedBytes = checked(rowBytes * height);
        if (bgraPremultiplied.Length != expectedBytes)
            throw new ArgumentException($"Expected {expectedBytes} BGRA8 bytes for {width}x{height}, got {bgraPremultiplied.Length}.", nameof(bgraPremultiplied));

        byte[] idatPayload;
        using (var compressed = new MemoryStream(Math.Max(256, expectedBytes / 4)))
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                var rowRgba = new byte[rowBytes];
                var scanline = new byte[checked(rowBytes + 1)];
                scanline[0] = 1; // PNG Sub filter

                for (var y = 0; y < height; y++)
                {
                    var srcRow = bgraPremultiplied.Slice(y * rowBytes, rowBytes);
                    for (var i = 0; i < rowBytes; i += 4)
                    {
                        var a = srcRow[i + 3];
                        if (a == 0)
                        {
                            rowRgba[i] = 0;
                            rowRgba[i + 1] = 0;
                            rowRgba[i + 2] = 0;
                            rowRgba[i + 3] = 0;
                        }
                        else if (a == 255)
                        {
                            rowRgba[i] = srcRow[i + 2];
                            rowRgba[i + 1] = srcRow[i + 1];
                            rowRgba[i + 2] = srcRow[i];
                            rowRgba[i + 3] = 255;
                        }
                        else
                        {
                            var half = a >> 1;
                            var r = (srcRow[i + 2] * 255 + half) / a;
                            var g = (srcRow[i + 1] * 255 + half) / a;
                            var b = (srcRow[i] * 255 + half) / a;
                            rowRgba[i] = (byte)(r > 255 ? 255 : r);
                            rowRgba[i + 1] = (byte)(g > 255 ? 255 : g);
                            rowRgba[i + 2] = (byte)(b > 255 ? 255 : b);
                            rowRgba[i + 3] = a;
                        }
                    }

                    // Apply Sub filter (bpp = 4 bytes)
                    for (var i = 0; i < 4; i++)
                        scanline[1 + i] = rowRgba[i];
                    for (var i = 4; i < rowBytes; i++)
                        scanline[1 + i] = unchecked((byte)(rowRgba[i] - rowRgba[i - 4]));

                    zlib.Write(scanline, 0, scanline.Length);
                }
            }
            idatPayload = compressed.ToArray();
        }

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // Bit depth
        ihdr[9] = 6; // Color type: Truecolour with alpha (RGBA)
        ihdr[10] = 0; // Compression: deflate
        ihdr[11] = 0; // Filter: adaptive
        ihdr[12] = 0; // Interlace: none

        using var output = new MemoryStream(Signature.Length + 25 + 12 + idatPayload.Length + 12);
        output.Write(Signature);
        WriteChunk(output, ChunkIhdr, ihdr);
        WriteChunk(output, ChunkIdat, idatPayload);
        WriteChunk(output, ChunkIend, ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        output.Write(header);
        output.Write(type);
        if (!data.IsEmpty) output.Write(data);

        var crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        BinaryPrimitives.WriteUInt32BigEndian(header, crc ^ 0xFFFFFFFFu);
        output.Write(header);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        var table = CrcTable;
        foreach (var b in bytes)
            crc = table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
