using Windows.UI;

namespace TileWall.Graphics;

internal static class BackdropColorBlend
{
    // The blurred backdrop is opaque. Each opacity is the effective alpha of its tint layer.
    internal static byte[] Apply(ReadOnlyMemory<byte> backdrop, Color tint, double luminosityOpacity, double tintOpacity)
    {
        var input = backdrop.Span;
        var output = new byte[input.Length];
        var tintLuminosity = Luminosity(tint.R, tint.G, tint.B);
        for (var index = 0; index < input.Length; index += 4)
        {
            double red = input[index + 2], green = input[index + 1], blue = input[index];
            var luminosityRed = red;
            var luminosityGreen = green;
            var luminosityBlue = blue;
            SetLuminosity(ref luminosityRed, ref luminosityGreen, ref luminosityBlue, tintLuminosity);
            red += (luminosityRed - red) * luminosityOpacity;
            green += (luminosityGreen - green) * luminosityOpacity;
            blue += (luminosityBlue - blue) * luminosityOpacity;

            double tintRed = tint.R, tintGreen = tint.G, tintBlue = tint.B;
            SetLuminosity(ref tintRed, ref tintGreen, ref tintBlue, Luminosity(red, green, blue));
            output[index + 2] = ToByte(red + (tintRed - red) * tintOpacity);
            output[index + 1] = ToByte(green + (tintGreen - green) * tintOpacity);
            output[index] = ToByte(blue + (tintBlue - blue) * tintOpacity);
            output[index + 3] = 255;
        }
        return output;
    }

    // Clip the adjusted color into gamut while preserving its requested luminosity.
    private static void SetLuminosity(ref double red, ref double green, ref double blue, double luminosity)
    {
        var delta = luminosity - Luminosity(red, green, blue);
        red += delta;
        green += delta;
        blue += delta;
        var minimum = Math.Min(red, Math.Min(green, blue));
        var maximum = Math.Max(red, Math.Max(green, blue));
        if (minimum < 0)
        {
            var scale = luminosity / (luminosity - minimum);
            red = luminosity + (red - luminosity) * scale;
            green = luminosity + (green - luminosity) * scale;
            blue = luminosity + (blue - luminosity) * scale;
        }
        if (maximum > 255)
        {
            var scale = (255 - luminosity) / (maximum - luminosity);
            red = luminosity + (red - luminosity) * scale;
            green = luminosity + (green - luminosity) * scale;
            blue = luminosity + (blue - luminosity) * scale;
        }
    }

    private static double Luminosity(double red, double green, double blue) => .3 * red + .59 * green + .11 * blue;
    private static byte ToByte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
}
