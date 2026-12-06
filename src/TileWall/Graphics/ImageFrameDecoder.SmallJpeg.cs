using System.Runtime.InteropServices;
using TileWall.Core.Imaging;

namespace TileWall.Graphics;

public sealed partial class ImageFrameDecoder
{
    private const int MaxJpegIntermediateBytes = 16 * 1024 * 1024;

    /// <summary>Decode the small simulated Mica source on the calling worker thread.</summary>
    internal static DecodedImageFrame? TryDecodeSmallJpeg(string path, long expectedLength,
        DateTime expectedLastWriteUtc, int maxEdge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (expectedLength < 3 || maxEdge < 1) return null;

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var handle = file.SafeFileHandle;
            if (file.Length != expectedLength || File.GetLastWriteTimeUtc(handle) != expectedLastWriteUtc)
                return null;

            // Windows can supply an extensionless TranscodedWallpaper file.
            Span<byte> signature = stackalloc byte[3];
            file.ReadExactly(signature);
            if (signature[0] != 0xff || signature[1] != 0xd8 || signature[2] != 0xff) return null;

            // WIC starts at the native file position. Rewind and synchronize the FileStream handle.
            file.Position = 0;
            var frame = ReadSmallJpeg(file.Name, expectedLength, expectedLastWriteUtc,
                file.SafeFileHandle.DangerousGetHandle(), maxEdge, token);
            token.ThrowIfCancellationRequested();
            if (frame is null) return null;

            // Check the path as well as the held handle in case a parent directory was replaced.
            var current = new FileInfo(file.Name);
            return file.Length == expectedLength && File.GetLastWriteTimeUtc(handle) == expectedLastWriteUtc &&
                current.Exists && current.Length == expectedLength && current.LastWriteTimeUtc == expectedLastWriteUtc
                ? frame : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or
            ArgumentException or NotSupportedException or OverflowException or DllNotFoundException or EntryPointNotFoundException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static DecodedImageFrame? ReadSmallJpeg(string path, long length, DateTime lastWriteUtc,
        nint file, int maxEdge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        nint factory = 0, decoder = 0, frame = 0, sourceTransform = 0;
        var initialized = WicPixels.CoInitializeEx(0, 0);
        try
        {
            if (initialized < 0 && initialized != WicPixels.ChangedApartment) return null;
            if (WicPixels.CreateFactory(out factory) < 0 ||
                WicPixels.Method<WicJpeg.CreateDecoderFromFileHandle>(factory, 5)(factory, file,
                    in WicJpeg.MicrosoftBuiltIn, 0, out decoder) < 0 ||
                WicPixels.Method<WicJpeg.GetFormat>(decoder, 5)(decoder, out var container) < 0 ||
                container != WicJpeg.JpegContainer ||
                WicPixels.Method<WicJpeg.GetFrame>(decoder, 13)(decoder, 0, out frame) < 0 ||
                WicPixels.Method<WicJpeg.GetSize>(frame, 3)(frame, out var width, out var height) < 0 ||
                width is 0 or > int.MaxValue || height is 0 or > int.MaxValue ||
                Math.Max(width, height) <= maxEdge ||
                WicPixels.Method<WicJpeg.GetFormat>(frame, 4)(frame, out var frameFormat) < 0 ||
                frameFormat != WicJpeg.Bgr24) return null;

            if (Marshal.QueryInterface(frame, in WicJpeg.SourceTransformInterface, out sourceTransform) < 0) return null;
            var format = frameFormat;
            if (WicPixels.Method<WicJpeg.GetClosestPixelFormat>(sourceTransform, 5)(sourceTransform, ref format) < 0 ||
                format != frameFormat) return null;

            var orientation = ReadJpegOrientation(frame);
            if (orientation == 0 || !UsesDefaultJpegColor(factory, frame)) return null;
            var (orientedWidth, orientedHeight) = orientation >= 5 ? ((int)height, (int)width) : ((int)width, (int)height);
            var dimensions = ImageDecodeSizing.Calculate((int)width, (int)height, orientedWidth, orientedHeight,
                maxEdge, maxEdge, maxEdge);
            if (!TryGetJpegNativeSize(sourceTransform, width, height, dimensions, out var nativeWidth, out var nativeHeight))
                return null;

            var stride = checked((nativeWidth * 3 + 3) & ~3u);
            if (stride > MaxJpegIntermediateBytes / nativeHeight) return null;

            var pixels = CopySmallJpegPixels(factory, sourceTransform, in format, nativeWidth, nativeHeight, stride,
                dimensions, token);
            return pixels is null ? null : new(path, length, lastWriteUtc, orientedWidth, orientedHeight,
                dimensions.Width, dimensions.Height, OrientSmallJpegPixels(pixels, dimensions, orientation, token));
        }
        finally
        {
            WicPixels.Release(sourceTransform);
            WicPixels.Release(frame);
            WicPixels.Release(decoder);
            WicPixels.Release(factory);
            if (initialized >= 0) WicPixels.CoUninitialize();
        }
    }

    private static int ReadJpegOrientation(nint frame)
    {
        nint reader = 0;
        WicJpeg.PropVariant value = default;
        try
        {
            if (WicPixels.Method<WicJpeg.CreateObject>(frame, 8)(frame, out reader) < 0) return 0;
            var query = WicPixels.Method<WicJpeg.GetMetadataByName>(reader, 5);
            var result = query(reader, "/app1/ifd/{ushort=274}", ref value);
            if (result == WicJpeg.PropertyNotFound)
            {
                _ = WicJpeg.PropVariantClear(ref value);
                value = default;
                // Let the regular decoder handle XMP-only orientation and unreadable metadata.
                return query(reader, "/xmp/tiff:Orientation", ref value) == WicJpeg.PropertyNotFound ? 1 : 0;
            }
            return result >= 0 && value.Type == WicJpeg.VtUInt16 && value.UInt16 is >= 1 and <= 8
                ? value.UInt16 : 0;
        }
        finally
        {
            _ = WicJpeg.PropVariantClear(ref value);
            WicPixels.Release(reader);
        }
    }

    private static bool UsesDefaultJpegColor(nint factory, nint frame)
    {
        var contexts = WicPixels.Method<WicJpeg.GetColorContexts>(frame, 9);
        if (contexts(frame, 0, 0, out var count) < 0) return false;
        if (count == 0) return true;
        if (count != 1) return false;

        nint context = 0;
        try
        {
            if (WicPixels.Method<WicJpeg.CreateObject>(factory, 15)(factory, out context) < 0 ||
                WicPixels.Method<WicJpeg.FillColorContexts>(frame, 9)(frame, 1, in context, out count) < 0 || count != 1 ||
                WicPixels.Method<WicJpeg.GetUInt32>(context, 6)(context, out var type) < 0 ||
                type != WicJpeg.ExifColorContext ||
                WicPixels.Method<WicJpeg.GetUInt32>(context, 8)(context, out var color) < 0) return false;

            // A 24-bit RGB JPEG without an embedded profile or a calibrated EXIF space uses sRGB.
            return color is WicJpeg.ExifSrgb or WicJpeg.ExifUncalibrated;
        }
        finally { WicPixels.Release(context); }
    }

    private static bool TryGetJpegNativeSize(nint source, uint width, uint height, ImageDecodeDimensions size,
        out uint nativeWidth, out uint nativeHeight)
    {
        var closest = WicPixels.Method<WicJpeg.GetClosestSize>(source, 4);
        for (uint divisor = 8; divisor >= 2; divisor /= 2)
        {
            nativeWidth = (width - 1) / divisor + 1;
            nativeHeight = (height - 1) / divisor + 1;
            if (closest(source, ref nativeWidth, ref nativeHeight) < 0) break;
            if (nativeWidth >= size.ScaledRawWidth && nativeHeight >= size.ScaledRawHeight &&
                nativeWidth <= width && nativeHeight <= height && (nativeWidth < width || nativeHeight < height))
                return true;
        }

        nativeWidth = nativeHeight = 0;
        return false;
    }

    private static byte[]? CopySmallJpegPixels(nint factory, nint transform, in Guid format, uint nativeWidth,
        uint nativeHeight, uint stride, ImageDecodeDimensions size, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var nativePixels = new byte[checked((int)(stride * nativeHeight))];
        var pixels = new byte[checked(size.Width * size.Height * 4)];
        GCHandle nativePin = default, outputPin = default;
        nint bitmap = 0, scaler = 0, converted = 0;
        try
        {
            nativePin = GCHandle.Alloc(nativePixels, GCHandleType.Pinned);
            var nativeAddress = nativePin.AddrOfPinnedObject();
            var nativeBytes = (uint)nativePixels.Length;
            Interlocked.Increment(ref _decodedPlaneCount);
            var hr = WicPixels.Method<WicJpeg.CopyTransformedPixels>(transform, 3)(transform, 0, nativeWidth, nativeHeight,
                in format, 0, stride, nativeBytes, nativeAddress);
            token.ThrowIfCancellationRequested();
            if (hr < 0 || WicPixels.Method<WicPixels.CreateBitmapFromMemory>(factory, 20)(factory, nativeWidth,
                nativeHeight, in format, stride, nativeBytes, nativeAddress, out bitmap) < 0) return null;

            var source = bitmap;
            if (nativeWidth != size.ScaledRawWidth || nativeHeight != size.ScaledRawHeight)
            {
                if (WicPixels.Method<WicPixels.CreateBitmapScaler>(factory, 11)(factory, out scaler) < 0 ||
                    WicPixels.Method<WicPixels.InitializeScaler>(scaler, 8)(scaler, bitmap,
                        (uint)size.ScaledRawWidth, (uint)size.ScaledRawHeight, WicPixels.Fant) < 0) return null;
                source = scaler;
            }

            if (WicJpeg.WICConvertBitmapSource(in WicPixels.Pbgra32, source, out converted) < 0) return null;
            outputPin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            return WicPixels.Method<WicPixels.CopyPixels>(converted, 7)(converted, 0,
                (uint)size.ScaledRawWidth * 4, (uint)pixels.Length, outputPin.AddrOfPinnedObject()) >= 0 ? pixels : null;
        }
        finally
        {
            WicPixels.Release(converted);
            WicPixels.Release(scaler);
            WicPixels.Release(bitmap);
            if (outputPin.IsAllocated) outputPin.Free();
            if (nativePin.IsAllocated) nativePin.Free();
        }
    }

    private static byte[] OrientSmallJpegPixels(byte[] pixels, ImageDecodeDimensions size, int orientation,
        CancellationToken token)
    {
        if (orientation == 1) return pixels;

        var oriented = new byte[pixels.Length];
        var source = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        var destination = MemoryMarshal.Cast<byte, uint>(oriented.AsSpan());
        var width = size.ScaledRawWidth;
        var height = size.ScaledRawHeight;
        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                var (newX, newY) = orientation switch
                {
                    2 => (width - 1 - x, y),
                    3 => (width - 1 - x, height - 1 - y),
                    4 => (x, height - 1 - y),
                    5 => (y, x),
                    6 => (height - 1 - y, x),
                    7 => (height - 1 - y, width - 1 - x),
                    _ => (y, width - 1 - x), // EXIF 8, 270 degrees clockwise.
                };
                destination[newY * size.Width + newX] = source[y * width + x];
            }
        }

        return oriented;
    }

    // Native WIC interfaces and constants from the Windows SDK's um/wincodec.h.
    private static class WicJpeg
    {
        internal static readonly Guid MicrosoftBuiltIn = new("257a30fd-06b6-462b-aea4-63f70b86e533");
        internal static readonly Guid JpegContainer = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
        internal static readonly Guid SourceTransformInterface = new("3b16811b-6a43-4ec9-b713-3d5a0c13b940");
        internal static readonly Guid Bgr24 = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");
        internal const int PropertyNotFound = unchecked((int)0x88982f40);
        internal const ushort VtUInt16 = 18;
        internal const uint ExifColorContext = 2;
        internal const uint ExifSrgb = 1;
        internal const uint ExifUncalibrated = 0xffff;

        [StructLayout(LayoutKind.Sequential)]
        internal struct PropVariant
        {
            public ushort Type, Reserved1, Reserved2, Reserved3;
            public nint Value, UnionRemainder;
            internal readonly ushort UInt16 => unchecked((ushort)Value);
        }

        [DllImport("ole32.dll")] internal static extern int PropVariantClear(ref PropVariant value);
        [DllImport("windowscodecs.dll")] internal static extern int WICConvertBitmapSource(in Guid format,
            nint source, out nint converted);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int CreateDecoderFromFileHandle(nint factory, nint file, in Guid vendor, int options, out nint decoder);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int GetFormat(nint instance, out Guid format);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int GetFrame(nint decoder, uint index, out nint frame);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int GetSize(nint source, out uint width, out uint height);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int GetClosestSize(nint transform, ref uint width, ref uint height);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int GetClosestPixelFormat(nint transform, ref Guid format);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int CopyTransformedPixels(nint transform, nint rectangle, uint width, uint height,
            in Guid format, int options, uint stride, uint bytes, nint pixels);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int CreateObject(nint instance, out nint result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int GetMetadataByName(nint reader, [MarshalAs(UnmanagedType.LPWStr)] string query, ref PropVariant value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int GetColorContexts(nint frame, uint count, nint contexts, out uint actual);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int FillColorContexts(nint frame, uint count, in nint contexts, out uint actual);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int GetUInt32(nint instance, out uint value);
    }
}
