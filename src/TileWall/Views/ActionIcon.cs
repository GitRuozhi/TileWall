using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System.Runtime.CompilerServices;
using TileWall.Views.Feedback;

namespace TileWall.Views;

/// <summary>One Win10-compatible vector font and size for application actions.</summary>
internal static class ActionIcon
{
    private sealed class DialogIcons { internal string Primary = Save, Secondary = Delete, Close = Cancel; }
    private static readonly ConditionalWeakTable<ContentDialog, DialogIcons> DecoratedDialogs = new();
    internal const string Save = "\uE74E", Cancel = "\uE711", Browse = "\uE8B7", Reset = "\uE777",
        Register = "\uE710", Link = "\uE71B", Settings = "\uE713", Import = "\uE8B5",
        Edit = "\uE70F", Undo = "\uE7A7", Redo = "\uE7A6", Add = "\uE710", Remove = "\uE738",
        Delete = "\uE74D", Unpin = "\uE77A", Manage = "\uE90F", Previous = "\uE76B", Next = "\uE76C", Refresh = "\uE72C",
        OpenFile = "\uE8E5", Folder = "\uE8B7", Picture = "\uE8B9", Confirm = "\uE73E",
        PresetSmall = "\uE743", PresetMedium = "\uE744", PresetWide = "\uE745", PresetLarge = "\uE747", Tiles = "\uECA5",
        Fit = "\uE799", Fill = "\uE9A6", Original = "\uE91B", Custom = "\uE932",
        Photo2 = "\uEB9F", GallerySet = "\uF5ED", Checkbox = "\uE739", CheckedBox = "\uE73A",
        OpenFolderHorizontal = "\uED25", Share = "\uE72D", Search = "\uE721",
        ImportAllMirrored = "\uEA53", PreviousItem = "\uE892", NextItem = "\uE893",
        BackgroundBlur = "\uED5B", Color = "\uE790", Draw = "\uEC87", Erase = "\uE75C", Clock = "\uE121", Calendar = "\uE787",
        SortUp = "\uE74A", SortDown = "\uE74B", AppIcon = "\uECAA", Document = "\uE8A5";

    internal static FontIcon Glyph(string glyph, double size = 16) => new()
    {
        Glyph = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = size,
        IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center,
    };

    internal static StackPanel Label(string text, string glyph)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(Glyph(glyph));
        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return content;
    }

    internal static void Set(ButtonBase button, string text, string glyph)
    {
        button.Content = Label(text, glyph);
        AutomationProperties.SetName(button, text);
    }

    internal static void SetIcon(ButtonBase button, string text, string glyph, string? overlayGlyph = null)
    {
        var icon = Glyph(glyph);
        if (overlayGlyph is null) button.Content = icon;
        else
        {
            var overlay = Glyph(overlayGlyph, 10);
            overlay.HorizontalAlignment = HorizontalAlignment.Center;
            var layers = new Grid { IsHitTestVisible = false };
            layers.Children.Add(icon);
            layers.Children.Add(overlay);
            button.Content = layers;
        }
        button.MinWidth = 32; button.Padding = new Thickness(7);
        SetTip(button, text);
        AutomationProperties.SetName(button, text);
    }

    internal static void SetTip(FrameworkElement owner, string? text, bool disabledOnly = false) =>
        HoverTip.Set(owner, text, disabledOnly);

    internal static void DecorateDialog(ContentDialog dialog, string primary, string secondary, string close)
    {
        DecorateDialog(dialog);
        var icons = DecoratedDialogs.GetValue(dialog, static _ => new DialogIcons());
        icons.Primary = primary; icons.Secondary = secondary; icons.Close = close;
        DecorateButtons(dialog, dialog);
    }

    /// <summary>Keeps standard dialog command buttons, adding icons after the template exists.</summary>
    internal static void DecorateDialog(ContentDialog dialog)
    {
        if (!DecoratedDialogs.TryGetValue(dialog, out _))
        {
            DecoratedDialogs.Add(dialog, new DialogIcons());
            dialog.Opened += (_, _) => DecorateButtons(dialog, dialog);
        }
        DecorateButtons(dialog, dialog);
    }

    private static void DecorateButtons(DependencyObject parent, ContentDialog dialog)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is ButtonBase button && VisualTreeHelper.GetParent(button) is FrameworkElement { Name: "CommandSpace" })
            {
                var text = button.Name switch
                {
                    "PrimaryButton" => dialog.PrimaryButtonText,
                    "SecondaryButton" => dialog.SecondaryButtonText,
                    "CloseButton" => dialog.CloseButtonText,
                    _ => null,
                };
                var icons = DecoratedDialogs.GetValue(dialog, static _ => new DialogIcons());
                var glyph = button.Name switch { "PrimaryButton" => icons.Primary, "SecondaryButton" => icons.Secondary, _ => icons.Close };
                if (!string.IsNullOrWhiteSpace(text)) Set(button, text, glyph);
            }
            DecorateButtons(child, dialog);
        }
    }

}
