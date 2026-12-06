using Microsoft.UI.Xaml.Controls;

namespace TileWall.Views;

internal static class ConfirmationPrompt
{
    internal static Task<ContentDialogResult> ShowAsync(ContentDialog confirmation) =>
        OwnedDialogWindow.ShowAsync(confirmation);

    internal static Task<ContentDialogResult> ShowAsync(ContentDialog owner, ContentDialog confirmation) =>
        OwnedDialogWindow.ShowConfirmationAsync(owner, confirmation);
}
