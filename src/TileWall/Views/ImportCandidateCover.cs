using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TileWall.Views.Feedback;

namespace TileWall.Views;

/// <summary>Provides a disabled candidate's tooltip without drawing or taking input.</summary>
internal sealed class ImportCandidateCover : Grid
{
    internal ImportCandidateCover()
    {
        IsHitTestVisible = false;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    internal void SetReason(string? reason, FrameworkElement? preview, FrameworkElement? host = null) =>
        HoverTip.Set(this, reason, hoverRegion: preview, decorationHost: host, isTile: true);
}
