namespace TileWall.Graphics;

/// <summary>Bounded separable Gaussian blur; input and output use premultiplied BGRA.</summary>
public static class LowResolutionBlur
{
    /// <summary>A desktop-only Gaussian with its sigma already converted from DIPs to capture pixels.</summary>
    internal static DecodedImageFrame ApplySigma(DecodedImageFrame source, double sigmaX, double sigmaY)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Width <= 0 || source.Height <= 0 || (long)source.Width * source.Height > 512L * 512 ||
            source.BgraPremultiplied.Length != (long)source.Width * source.Height * 4)
            throw new ArgumentOutOfRangeException(nameof(source));
        if (!double.IsFinite(sigmaX) || !double.IsFinite(sigmaY) || sigmaX is <= 0 or > 128 || sigmaY is <= 0 or > 128)
            throw new ArgumentOutOfRangeException(nameof(sigmaX));
        var horizontal = new byte[source.BgraPremultiplied.Length];
        var output = new byte[horizontal.Length];
        ApplyAxis(source.BgraPremultiplied.Span, horizontal, source.Width, source.Height, sigmaX, vertical: false);
        ApplyAxis(horizontal, output, source.Width, source.Height, sigmaY, vertical: true);
        return source with { BgraPremultiplied = output };
    }

    private static void ApplyAxis(ReadOnlySpan<byte> input, Span<byte> output, int width, int height,
        double sigma, bool vertical)
    {
        var radius = (int)Math.Ceiling(3 * sigma);
        var kernel = new double[radius * 2 + 1];
        var total = 0d;
        for (var step = -radius; step <= radius; step++)
            total += kernel[step + radius] = Math.Exp(-(step * (double)step) / (2 * sigma * sigma));
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                double blue = 0, green = 0, red = 0, alpha = 0;
                for (var step = -radius; step <= radius; step++)
                {
                    var sampleX = vertical ? x : Math.Clamp(x + step, 0, width - 1);
                    var sampleY = vertical ? Math.Clamp(y + step, 0, height - 1) : y;
                    var offset = (sampleY * width + sampleX) * 4;
                    var weight = kernel[step + radius];
                    blue += input[offset] * weight;
                    green += input[offset + 1] * weight;
                    red += input[offset + 2] * weight;
                    alpha += input[offset + 3] * weight;
                }
                var destination = (y * width + x) * 4;
                output[destination] = (byte)Math.Clamp(Math.Round(blue / total), 0, 255);
                output[destination + 1] = (byte)Math.Clamp(Math.Round(green / total), 0, 255);
                output[destination + 2] = (byte)Math.Clamp(Math.Round(red / total), 0, 255);
                output[destination + 3] = (byte)Math.Clamp(Math.Round(alpha / total), 0, 255);
            }
        }
    }

    public static DecodedImageFrame Apply(DecodedImageFrame source, int radius = 8)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (radius is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(radius));
        if (source.Width <= 0 || source.Height <= 0 ||
            (long)source.Width * source.Height > 512L * 512 ||
            source.BgraPremultiplied.Length != (long)source.Width * source.Height * 4)
            throw new ArgumentOutOfRangeException(nameof(source), "Blur input must be a valid frame of at most 512×512 pixels.");

        var input = source.BgraPremultiplied.Span;
        var horizontal = new byte[input.Length];
        var output = new byte[input.Length];
        var width = source.Width;
        var height = source.Height;
        var sigma = Math.Max(1d, radius / 3d);
        var kernel = new float[radius * 2 + 1];
        for (var offset = -radius; offset <= radius; offset++)
            kernel[offset + radius] = (float)Math.Exp(-(offset * (double)offset) / (2 * sigma * sigma));

        for (var y = 0; y < height; y++)
        {
            var rowBase = y * width;
            for (var x = 0; x < width; x++)
            {
                var start = Math.Max(0, x - radius);
                var end = Math.Min(width - 1, x + radius);
                float b = 0, g = 0, r = 0, a = 0, weights = 0;
                for (var sample = start; sample <= end; sample++)
                {
                    var weight = kernel[sample - x + radius];
                    var src = (rowBase + sample) * 4;
                    b += input[src] * weight;
                    g += input[src + 1] * weight;
                    r += input[src + 2] * weight;
                    a += input[src + 3] * weight;
                    weights += weight;
                }
                var inv = 1f / weights;
                var dst = (rowBase + x) * 4;
                horizontal[dst] = (byte)Math.Clamp((int)(b * inv + 0.5f), 0, 255);
                horizontal[dst + 1] = (byte)Math.Clamp((int)(g * inv + 0.5f), 0, 255);
                horizontal[dst + 2] = (byte)Math.Clamp((int)(r * inv + 0.5f), 0, 255);
                horizontal[dst + 3] = (byte)Math.Clamp((int)(a * inv + 0.5f), 0, 255);
            }
        }
        for (var y = 0; y < height; y++)
        {
            var start = Math.Max(0, y - radius);
            var end = Math.Min(height - 1, y + radius);
            var rowBase = y * width;
            for (var x = 0; x < width; x++)
            {
                float b = 0, g = 0, r = 0, a = 0, weights = 0;
                for (var sample = start; sample <= end; sample++)
                {
                    var weight = kernel[sample - y + radius];
                    var src = (sample * width + x) * 4;
                    b += horizontal[src] * weight;
                    g += horizontal[src + 1] * weight;
                    r += horizontal[src + 2] * weight;
                    a += horizontal[src + 3] * weight;
                    weights += weight;
                }
                var inv = 1f / weights;
                var dst = (rowBase + x) * 4;
                output[dst] = (byte)Math.Clamp((int)(b * inv + 0.5f), 0, 255);
                output[dst + 1] = (byte)Math.Clamp((int)(g * inv + 0.5f), 0, 255);
                output[dst + 2] = (byte)Math.Clamp((int)(r * inv + 0.5f), 0, 255);
                output[dst + 3] = (byte)Math.Clamp((int)(a * inv + 0.5f), 0, 255);
            }
        }
        return source with { BgraPremultiplied = output };
    }
}
