using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TileWall.Core.Shell;
using TileWall.Resources;

namespace TileWall.Views;

internal sealed record WindowsStartImportResult(string Message, bool Failed = false);
internal sealed record FirstRunOnboardingOutcome(WindowsStartImportResult? ImportResult, bool EnableNotifications);

internal sealed class WindowsStartImportInvitation : IWallDialogSession
{
    private readonly ContentDialog _dialog;
    private readonly StackPanel _panel = new() { MaxWidth = 440, Spacing = 10 };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _importStartCheck = new() { IsChecked = true };
    private readonly CheckBox _connectNotificationsCheck = new() { IsChecked = true };
    private readonly Func<CancellationToken, Task<WindowsStartImportResult>> _import;
    private CancellationTokenSource? _preparation;
    private Task? _pending;
    private WindowsStartImportResult? _importResult;
    private bool _accepted;
    private bool _enableNotifications;
    private bool _dismissRequested;

    internal WindowsStartImportInvitation(Window owner, Func<CancellationToken, Task<WindowsStartImportResult>> import)
    {
        _import = import;
        AutomationProperties.SetAutomationId(_importStartCheck, "welcome-import-start-checkbox");
        AutomationProperties.SetAutomationId(_connectNotificationsCheck, "welcome-connect-notifications-checkbox");
        _panel.Children.Add(_message);
        _panel.Children.Add(_importStartCheck);
        _panel.Children.Add(_connectNotificationsCheck);

        _dialog = new ContentDialog
        {
            XamlRoot = (owner.Content as FrameworkElement)?.XamlRoot,
            Content = _panel,
            DefaultButton = ContentDialogButton.Primary,
        };
        AutomationProperties.SetAutomationId(_dialog, "windows-start-import-invitation");
        ActionIcon.DecorateDialog(_dialog, ActionIcon.Confirm, ActionIcon.Cancel, ActionIcon.Cancel);
        RefreshStrings();
        _dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (_dismissRequested || _preparation is not null) { args.Cancel = true; return; }
            _accepted = true;
            _enableNotifications = _connectNotificationsCheck.IsChecked == true;
            if (_importStartCheck.IsChecked != true) return;

            var deferral = args.GetDeferral();
            using var cancellation = new CancellationTokenSource();
            _preparation = cancellation;
            _dialog.IsPrimaryButtonEnabled = false;
            _importStartCheck.IsEnabled = false;
            _connectNotificationsCheck.IsEnabled = false;
            RefreshStrings();
            try { await (_pending = RunImportAsync(cancellation.Token)); }
            finally
            {
                _pending = null;
                _preparation = null;
                deferral.Complete();
            }
        };
        _dialog.Closing += (_, args) =>
        {
            if (_preparation is null) return;
            args.Cancel = true;
            RequestDismiss();
        };
    }

    internal async Task<FirstRunOnboardingOutcome> ShowAsync()
    {
        await ConfirmationPrompt.ShowAsync(_dialog);
        return new FirstRunOnboardingOutcome(_importResult, _accepted && _enableNotifications);
    }

    private async Task RunImportAsync(CancellationToken token)
    {
        try { _importResult = await _import(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public bool HasUnsavedDraft => false;
    public string? TrySaveNow() => null;
    public void DiscardDraft() { }
    public Task<ExitDecision> ConfirmExitAsync() => Task.FromResult(ExitDecision.DiscardAndExit);
    public Task WaitForPendingAsync()
    {
        _dismissRequested = true;
        _preparation?.Cancel();
        return _pending ?? Task.CompletedTask;
    }

    public void Close() => RequestDismiss();

    public void RequestDismiss()
    {
        _dismissRequested = true;
        if (_preparation is { } request) request.Cancel();
        else _dialog.Hide();
    }

    public void RefreshStrings()
    {
        _dialog.Title = ProductStrings.Get("Onboarding.Title");
        _dialog.PrimaryButtonText = ProductStrings.Get("Onboarding.Confirm");
        _dialog.CloseButtonText = ProductStrings.Get(_preparation is null ? "WindowsStartImport.Later" : "Common.Cancel");
        _message.Text = ProductStrings.Get(_preparation is null ? "Onboarding.Body" : "WindowsStartImport.Progress");
        _importStartCheck.Content = new TextBlock
        {
            Text = ProductStrings.Get("Onboarding.ImportStart"),
            TextWrapping = TextWrapping.Wrap,
        };
        _connectNotificationsCheck.Content = new TextBlock
        {
            Text = ProductStrings.Get("Onboarding.ConnectNotifications"),
            TextWrapping = TextWrapping.Wrap,
        };
    }
}
