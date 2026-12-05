using Microsoft.UI.Xaml.Controls;
using TileWall.Core.Wall;
using TileWall.Resources;
using Windows.UI;

namespace TileWall.Views;

internal sealed class MemberBackgroundPicker
{
    internal IconSelector Mode { get; } = new(ActionIcon.Reset, ActionIcon.Color, ActionIcon.BackgroundBlur, ActionIcon.Checkbox);
    internal HueTriangleColorPicker Color { get; } = new();
    internal Flyout ColorFlyout { get; }

    internal MemberBackgroundPicker()
    {
        ColorFlyout = new Flyout { Content = Color };
    }

    internal void ShowColorPicker() => ColorFlyout.ShowAt(Mode.GetItem((int)MemberBackgroundMode.Color));

    internal void RefreshStrings()
    {
        Mode.SetItems(new[] { "Editor.Initial", "Tile.CustomColor", "Editor.Blur", "Editor.None" }.Select(ProductStrings.Get));
        Color.RefreshStrings();
    }

    internal static Color ParseColor(string? value) => WallSurface.ParseColor(value, Windows.UI.Color.FromArgb(255, 64, 64, 64));
    internal static string ColorText(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}
