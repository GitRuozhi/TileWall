using System.Buffers.Binary;
using System.IO.Compression;
using TileWall.Core.Imaging;
using Xunit;

namespace TileWall.Core.Tests.Imaging;

public sealed class PngPixelEncoderTests
{
    [Fact]
    public void EncodePremultipliedBgra_ProducesValidPngWithExactUnpremultipliedRgba()
    {
        const int width = 3;
        const int height = 2;
        // Premultiplied BGRA8:
        // (0,0): fully transparent (0,0,0,0)
        // (1,0): opaque red -> BGRA (0, 0, 255, 255) -> RGBA (255, 0, 0, 255)
        // (2,0): semi-transparent blue (alpha=128, straight B=200 -> premul B = round(200*128/255)=100)
        // (0,1): opaque green -> BGRA (0, 255, 0, 255) -> RGBA (0, 255, 0, 255)
        // (1,1): semi-transparent white (alpha=64, premul=64 -> straight=255)
        // (2,1): opaque teal -> BGRA (187, 193, 132, 255) -> RGBA (132, 193, 187, 255)
        byte[] bgra =
        [
            0, 0, 0, 0,         0, 0, 255, 255,      100, 0, 0, 128,
            0, 255, 0, 255,     64, 64, 64, 64,      187, 193, 132, 255,
        ];

        var png = PngPixelEncoder.EncodePremultipliedBgra(bgra, width, height);

        // PNG signature
        byte[] expectedSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Assert.Equal(expectedSignature, png[..8]);

        // Parse chunks and verify CRCs + IHDR + IDAT + IEND
        var offset = 8;
        var chunks = new List<(string Type, byte[] Data)>();
        while (offset < png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset, 4));
            var type = System.Text.Encoding.ASCII.GetString(png, offset + 4, 4);
            var data = png.AsSpan(offset + 8, length).ToArray();
            var storedCrc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset + 8 + length, 4));
            var computedCrc = ComputeCrc32(png.AsSpan(offset + 4, 4 + length));
            Assert.Equal(computedCrc, storedCrc);
            chunks.Add((type, data));
            offset += 12 + length;
        }

        Assert.Equal(["IHDR", "IDAT", "IEND"], chunks.Select(c => c.Type).ToArray());

        var ihdr = chunks[0].Data;
        Assert.Equal(13, ihdr.Length);
        Assert.Equal(width, BinaryPrimitives.ReadInt32BigEndian(ihdr.AsSpan(0, 4)));
        Assert.Equal(height, BinaryPrimitives.ReadInt32BigEndian(ihdr.AsSpan(4, 4)));
        Assert.Equal(8, ihdr[8]);
        Assert.Equal(6, ihdr[9]); // RGBA

        // Inflate IDAT and undo Sub filter to verify exact RGBA pixels
        using var input = new MemoryStream(chunks[1].Data);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        var scanlines = raw.ToArray();
        Assert.Equal(height * (1 + width * 4), scanlines.Length);

        var decodedRgba = new byte[width * height * 4];
        var stride = width * 4;
        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * (stride + 1);
            Assert.Equal(1, scanlines[rowOffset]); // Sub filter
            var dstOffset = y * stride;
            for (var i = 0; i < stride; i++)
            {
                var left = i >= 4 ? decodedRgba[dstOffset + i - 4] : (byte)0;
                decodedRgba[dstOffset + i] = unchecked((byte)(scanlines[rowOffset + 1 + i] + left));
            }
        }

        // Verify each pixel's straight RGBA values
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, decodedRgba[0..4]);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, decodedRgba[4..8]);
        // (100 * 255 + 64) / 128 = 199
        Assert.Equal(new byte[] { 0, 0, 199, 128 }, decodedRgba[8..12]);
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, decodedRgba[12..16]);
        Assert.Equal(new byte[] { 255, 255, 255, 64 }, decodedRgba[16..20]);
        Assert.Equal(new byte[] { 132, 193, 187, 255 }, decodedRgba[20..24]);
    }

    [Fact]
    public void EncodePremultipliedBgra_RejectsInvalidDimensionsOrLength()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PngPixelEncoder.EncodePremultipliedBgra(new byte[4], 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PngPixelEncoder.EncodePremultipliedBgra(new byte[4], 1, 0));
        Assert.Throws<ArgumentException>(() => PngPixelEncoder.EncodePremultipliedBgra(new byte[3], 1, 1));
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return crc ^ 0xFFFFFFFFu;
    }
}
