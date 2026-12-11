namespace TileWall.Graphics;

internal readonly record struct IconEdgeFit(double WidthFraction, double HeightFraction, double TargetCoverage);

/// <summary>Native-icon admission and measurement without modifying image pixels.</summary>
internal static class IconCompositionRules
{
    private const int OpaqueAlpha = 240;
    private const int EdgeSampleCount = 17 * 4;

    internal static bool Accept(byte[] pixels, int width, int height)
    {
        if (!HasValidVisiblePixels(pixels, width, height)) return false;
        var seed = FindFlatBorderSeed(pixels, width, height, out _);
        var exterior = MarkExterior(pixels, width, height, seed);
        // A flat monochrome shape touching the edge has no separable border;
        // this is not evidence to remove its authored visible pixels.
        if (FindBounds(pixels, width, height, 1, exterior) is not { } bounds) return true;
        var small = (long)(bounds.Right - bounds.Left) * 2 <= width &&
                    (long)(bounds.Bottom - bounds.Top) * 2 <= height;
        var centered = Math.Abs((long)bounds.Left + bounds.Right - width) * 5 <= width * 2L &&
                       Math.Abs((long)bounds.Top + bounds.Bottom - height) * 5 <= height * 2L;
        return !(small && centered);
    }

    internal static IconEdgeFit? MeasureEdgeFit(byte[] pixels, int width, int height)
    {
        // Measurement receives the selected native frame after admission.
        if (FindBounds(pixels, width, height, 128) is not { } visible) return null;
        if (visible.Left != 0 || visible.Top != 0 || visible.Right != width || visible.Bottom != height)
            return CenteredFit(visible, width, height, 1);

        // Small transparent corners can surround a solid plate. Require broad
        // opaque support along the perimeter and across the image before
        // interpreting an edge color as a backing.
        var seed = FindFlatBorderSeed(pixels, width, height, out var solidSamples);
        if (seed < 0 || solidSamples * 4 < EdgeSampleCount * 3) return null;
        var opaquePixels = 0;
        for (var i = 3; i < pixels.Length; i += 4)
            if (pixels[i] >= OpaqueAlpha) opaquePixels++;
        if ((long)opaquePixels * 10 < (long)width * height * 9) return null;

        var exterior = MarkExterior(pixels, width, height, seed);
        return FindBounds(pixels, width, height, 1, exterior) is { } subject
            ? CenteredFit(subject, width, height, .9) : null;
    }

    private static IconEdgeFit CenteredFit((int Left, int Top, int Right, int Bottom) bounds,
        int width, int height, double targetCoverage) =>
        new(Math.Max(width - 2 * bounds.Left, 2 * bounds.Right - width) / (double)width,
            Math.Max(height - 2 * bounds.Top, 2 * bounds.Bottom - height) / (double)height,
            targetCoverage);

    private static bool HasValidVisiblePixels(byte[] pixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > Array.MaxLength / 4 ||
            pixels.Length != (long)width * height * 4) return false;
        var visible = false;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var a = pixels[i + 3];
            if (pixels[i] > a || pixels[i + 1] > a || pixels[i + 2] > a) return false;
            visible |= a != 0;
        }
        return visible;
    }

    private static int FindFlatBorderSeed(byte[] pixels, int width, int height, out int solidSamples)
    {
        // A source may have transparent corners around a flat plate. Sample the
        // perimeter rather than assuming the corner's RGB is its background.
        var seed = -1;
        var solids = 0;
        var matches = 0;
        for (var step = 0; step <= 16; step++)
        {
            var x = (int)((long)(width - 1) * step / 16);
            var y = (int)((long)(height - 1) * step / 16);
            Sample(x); Sample((height - 1) * width + x);
            Sample(y * width); Sample(y * width + width - 1);
        }
        solidSamples = solids;
        return solids > 0 && matches * 4 >= solids * 3 ? seed : -1;

        void Sample(int index)
        {
            if (pixels[index * 4 + 3] < OpaqueAlpha) return;
            solids++;
            if (seed < 0) seed = index;
            if (Near(pixels, seed, index)) matches++;
        }
    }

    private static bool[] MarkExterior(byte[] pixels, int width, int height, int seed)
    {
        var seen = new bool[checked(width * height)];
        var queue = new Queue<int>();
        // Every perimeter pixel can start the connected background, not just
        // the small sample used to identify its color.
        for (var x = 0; x < width; x++) { Admit(x); Admit((height - 1) * width + x); }
        for (var y = 0; y < height; y++) { Admit(y * width); Admit(y * width + width - 1); }
        while (queue.TryDequeue(out var index))
        {
            var x = index % width; var y = index / width;
            if (x > 0) Admit(index - 1); if (x + 1 < width) Admit(index + 1);
            if (y > 0) Admit(index - width); if (y + 1 < height) Admit(index + width);
        }
        return seen;

        void Admit(int index)
        {
            if (seen[index]) return;
            if (pixels[index * 4 + 3] != 0 && !(seed >= 0 && Near(pixels, seed, index))) return;
            seen[index] = true; queue.Enqueue(index);
        }
    }

    private static (int Left, int Top, int Right, int Bottom)? FindBounds(byte[] pixels, int width, int height,
        int minimumAlpha, bool[]? exterior = null)
    {
        var left = width; var top = height; var right = -1; var bottom = -1;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var index = y * width + x;
            if (exterior?[index] == true || pixels[index * 4 + 3] < minimumAlpha) continue;
            left = Math.Min(left, x); right = Math.Max(right, x);
            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        return right < left ? null : (left, top, right + 1, bottom + 1);
    }

    private static bool Near(ReadOnlySpan<byte> pixels, int first, int second)
    {
        var a = pixels[first * 4 + 3]; var b = pixels[second * 4 + 3];
        if (a < OpaqueAlpha || b < OpaqueAlpha) return false;
        // Compare visible color, not premultiplied values or a named plate color.
        for (var channel = 0; channel < 3; channel++)
            if (Math.Abs(pixels[first * 4 + channel] * 255 / a - pixels[second * 4 + channel] * 255 / b) > 8) return false;
        return true;
    }
}
