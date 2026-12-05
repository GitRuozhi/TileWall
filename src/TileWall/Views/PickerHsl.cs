using Windows.UI;

namespace TileWall.Views;

internal readonly record struct PickerHsl(double Hue, double Lightness, double Saturation)
{
    internal (double Pure, double White) TriangleWeights
    {
        get
        {
            var lightness = Math.Clamp(Lightness, 0, 1);
            var pure = Math.Clamp(Saturation, 0, 1) * (1 - Math.Abs(2 * lightness - 1));
            return (pure, Math.Clamp(lightness - pure / 2, 0, 1 - pure));
        }
    }

    internal Color ToColor()
    {
        var sector = NormalizeHue(Hue) / 60;
        var intermediate = 1 - Math.Abs(sector % 2 - 1);
        var (red, green, blue) = (int)sector switch
        {
            0 => (1d, intermediate, 0d),
            1 => (intermediate, 1d, 0d),
            2 => (0d, 1d, intermediate),
            3 => (0d, intermediate, 1d),
            4 => (intermediate, 0d, 1d),
            _ => (1d, 0d, intermediate),
        };

        var (pure, white) = TriangleWeights;
        return Color.FromArgb(byte.MaxValue,
            ToByte(white + pure * red), ToByte(white + pure * green), ToByte(white + pure * blue));
    }

    internal static PickerHsl FromColor(Color color, double previousHue = 0)
    {
        var red = (int)color.R;
        var green = (int)color.G;
        var blue = (int)color.B;
        var maximum = Math.Max(red, Math.Max(green, blue));
        var minimum = Math.Min(red, Math.Min(green, blue));
        var span = (double)(maximum - minimum);
        var lightness = (maximum + minimum) / 510d;
        if (span == 0)
            return new PickerHsl(NormalizeHue(previousHue), lightness, 0);

        var sector = maximum == red ? (green - blue) / span :
            maximum == green ? 2 + (blue - red) / span : 4 + (red - green) / span;
        var saturation = span / (255 - Math.Abs(maximum + minimum - 255));
        return new PickerHsl(NormalizeHue(60 * sector), lightness, saturation);
    }

    internal static PickerHsl FromTriangleWeights(double hue, double pure, double white)
    {
        pure = Math.Clamp(pure, 0, 1);
        white = Math.Clamp(white, 0, 1 - pure);
        var lightness = white + pure / 2;
        var availableChroma = 1 - Math.Abs(2 * lightness - 1);
        var saturation = availableChroma > 0 ? Math.Min(1, pure / availableChroma) : 0;
        return new PickerHsl(NormalizeHue(hue), lightness, saturation);
    }

    internal static double NormalizeHue(double hue)
    {
        var wrapped = hue % 360;
        return wrapped < 0 ? wrapped + 360 : wrapped;
    }

    private static byte ToByte(double value) =>
        (byte)Math.Round(Math.Clamp(value, 0, 1) * byte.MaxValue, MidpointRounding.AwayFromZero);
}
