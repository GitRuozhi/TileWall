using TileWall.Core.Shell;
using Microsoft.UI.Xaml.Controls;
using TileWall.Resources;

namespace TileWall.Views;

/// <summary>The active modal's small participation surface for the one application host.</summary>
internal interface IWallDialogSession : IExitParticipant
{
    Task<ExitDecision> ConfirmExitAsync();
    Task WaitForPendingAsync();
    void Close();
    void RequestDismiss();
    void RefreshStrings();
}

/// <summary>Asks how to handle the draft in the active editor before exiting.</summary>
internal sealed class DialogExitPrompt(ContentDialog dialog)
{
    private Task<ExitDecision>? _pending;
    public bool IsActive => _pending is { IsCompleted: false };

    public Task<ExitDecision> ConfirmAsync() => IsActive ? _pending! : _pending = ShowAsync();

    public void Cancel() => OwnedDialogWindow.CancelConfirmation(dialog);

    private async Task<ExitDecision> ShowAsync()
    {
        var confirmation = new ContentDialog
        {
            Title = ProductStrings.Get("Common.ExitTitle"),
            Content = new TextBlock
            {
                Text = ProductStrings.Get("Common.ExitDraft"),
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                MaxWidth = 400,
            },
            PrimaryButtonText = ProductStrings.Get("Common.SaveAndExit"),
            SecondaryButtonText = ProductStrings.Get("Common.DiscardAndExit"),
            CloseButtonText = ProductStrings.Get("Common.CancelExit"),
            DefaultButton = ContentDialogButton.None,
        };
        ActionIcon.DecorateDialog(confirmation, ActionIcon.Save, ActionIcon.Delete, ActionIcon.Previous);
        return await OwnedDialogWindow.ShowConfirmationAsync(dialog, confirmation) switch
        {
            ContentDialogResult.Primary => ExitDecision.SaveAndExit,
            ContentDialogResult.Secondary => ExitDecision.DiscardAndExit,
            _ => ExitDecision.CancelExit,
        };
    }
}
