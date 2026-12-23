using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace TileWall.Views;

/// <summary>
/// Adds the power button's red status dot to the system-update menu item. The
/// dotted state is independent of the item's enabled state so the same badge can
/// be hidden while the item waits in the unavailable-controls channel.
/// </summary>
internal sealed class UpdateBadge
{
    private readonly MenuFlyoutItem _item;
    private Viewbox? _root;
    private Ellipse? _dot;
    private bool _visible;

    internal UpdateBadge(MenuFlyoutItem item)
    {
        _item = item;
        item.Loaded += (_, _) => Apply();
    }

    internal void SetVisible(bool visible)
    {
        _visible = visible;
        if (_dot is { } dot) dot.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Apply()
    {
        if (FindIconRoot(_item) is not { } root || ReferenceEquals(root, _root) ||
            root.Child is not ContentPresenter content)
            return;

        _root = root;
        root.Child = null;
        content.HorizontalAlignment = HorizontalAlignment.Center;
        content.VerticalAlignment = VerticalAlignment.Center;
        var host = new Grid { Width = 16, Height = 16 };
        host.Children.Add(content);
        _dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = new SolidColorBrush(Color.FromArgb(255, 232, 17, 35)),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = _visible ? Visibility.Visible : Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        host.Children.Add(_dot);
        root.Child = host;
    }

    private static Viewbox? FindIconRoot(DependencyObject node)
    {
        if (node is Viewbox { Child: ContentPresenter } viewbox)
            return viewbox;
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            if (FindIconRoot(VisualTreeHelper.GetChild(node, i)) is { } found)
                return found;
        }
        return null;
    }
}
