using Microsoft.UI.Xaml.Controls;
using TileWall.Core.Wall;
using TileWall.Resources;
using Windows.UI;

namespace TileWall.Views;

internal sealed class MemberBackgroundPicker
{
    private static readonly MemberBackgroundMode[] Modes =
        [MemberBackgroundMode.Color, MemberBackgroundMode.Blur, MemberBackgroundMode.None];

    internal IconSelector Mode { get; } = new(ActionIcon.Color, ActionIcon.BackgroundBlur, ActionIcon.Checkbox);
    internal HueTriangleColorPicker Color { get; } = new();
    internal Flyout ColorFlyout { get; }

    internal MemberBackgroundPicker()
    {
        ColorFlyout = new Flyout { Content = Color };
    }

    internal MemberBackgroundMode? SelectedMode =>
        Mode.SelectedIndex is >= 0 and < 3 ? Modes[Mode.SelectedIndex] : null;

    internal static int IndexOf(MemberBackgroundMode mode) => mode switch
    {
        MemberBackgroundMode.Default or MemberBackgroundMode.Color => 0,
        MemberBackgroundMode.Blur => 1,
        MemberBackgroundMode.None => 2,
        _ => 0,
    };

    internal void SetMode(MemberBackgroundMode? mode) =>
        Mode.SelectedIndex = mode is { } value ? IndexOf(value) : -1;

    internal void ShowColorPicker() => ColorFlyout.ShowAt(Mode.GetItem(0));

    internal void RefreshStrings()
    {
        Mode.SetItems(new[] { "Tile.CustomColor", "Editor.Blur", "Editor.None" }.Select(ProductStrings.Get));
        Color.RefreshStrings();
    }

    internal static Color ParseColor(string? value) => WallSurface.ParseColor(value, Windows.UI.Color.FromArgb(255, 64, 64, 64));
    internal static string ColorText(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}
