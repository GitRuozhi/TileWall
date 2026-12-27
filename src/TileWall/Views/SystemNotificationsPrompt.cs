using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TileWall.Core.Shell;
using TileWall.Resources;

namespace TileWall.Views;

internal sealed class SystemNotificationsPrompt : IWallDialogSession
{
    private readonly ContentDialog _dialog;
    private readonly TextBlock _message = new() { MaxWidth = 420, TextWrapping = TextWrapping.Wrap };
    private bool _accepted;
    private bool _dismissRequested;

    internal SystemNotificationsPrompt(Window owner)
    {
        _dialog = new ContentDialog
        {
            XamlRoot = (owner.Content as FrameworkElement)?.XamlRoot,
            Content = _message,
            DefaultButton = ContentDialogButton.Primary,
        };
        AutomationProperties.SetAutomationId(_dialog, "system-notifications-prompt");
        ActionIcon.DecorateDialog(_dialog, ActionIcon.Confirm, ActionIcon.Cancel, ActionIcon.Cancel);
        RefreshStrings();
        _dialog.PrimaryButtonClick += (_, _) =>
        {
            if (!_dismissRequested) _accepted = true;
        };
    }

    internal async Task<bool> ShowAsync()
    {
        await ConfirmationPrompt.ShowAsync(_dialog);
        return _accepted;
    }

    public bool HasUnsavedDraft => false;
    public string? TrySaveNow() => null;
    public void DiscardDraft() { }
    public Task<ExitDecision> ConfirmExitAsync() => Task.FromResult(ExitDecision.DiscardAndExit);
    public Task WaitForPendingAsync() => Task.CompletedTask;
    public void Close() => RequestDismiss();

    public void RequestDismiss()
    {
        _dismissRequested = true;
        _dialog.Hide();
    }

    public void RefreshStrings()
    {
        _dialog.Title = ProductStrings.Get("Notifications.PromptTitle");
        _dialog.PrimaryButtonText = ProductStrings.Get("Notifications.PromptEnable");
        _dialog.CloseButtonText = ProductStrings.Get("Notifications.PromptDecline");
        _message.Text = ProductStrings.Get("Notifications.PromptBody");
    }
}
