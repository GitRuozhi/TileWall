using System.Diagnostics;
using System.Runtime.InteropServices;
using TileWall.Core.Updates;
using Windows.ApplicationModel;
using Windows.Services.Store;
using Windows.System;

namespace TileWall.ApplicationModel;

internal static class ReleaseUpdateService
{
    private static readonly Uri StorePage = new("ms-windows-store://pdp/?ProductId=9NZZN35FDB0C");
    private static readonly Uri WebStorePage = new("https://apps.microsoft.com/detail/9NZZN35FDB0C");

    // Called on the main window's dispatcher so StoreContext can be initialized with its HWND.
    internal static async Task<UpdateNotice?> CheckAsync(nint owner, CancellationToken token)
    {
        var query = CurrentChannel() switch
        {
            UpdateChannel.GitHub => Task.Run(() => CheckGitHubAsync(token), token),
            UpdateChannel.MicrosoftStore => CheckStoreAsync(owner, token),
            _ => null,
        };
        if (query is null) return null;
        try { return await query.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = ObserveCompletionAsync(query);
            return null;
        }
    }

    private static async Task ObserveCompletionAsync(Task query) =>
        await query.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private static async Task<UpdateNotice?> CheckStoreAsync(nint owner, CancellationToken token)
    {
        var context = StoreContext.GetDefault();
        WinRT.Interop.InitializeWithWindow.Initialize(context, owner);
        var updates = await context.GetAppAndOptionalStorePackageUpdatesAsync().AsTask(token);
        token.ThrowIfCancellationRequested();
        return UpdateCheck.StoreNotice(updates.Select(update => (update.Package.Id.FamilyName, update.Package.IsResourcePackage)));
    }

    private static UpdateChannel? CurrentChannel()
    {
        const int noPackage = 15700; // APPMODEL_ERROR_NO_PACKAGE
        const int insufficientBuffer = 122;
        uint length = 0;
        var status = GetCurrentPackageFullName(ref length, 0);
        if (status == noPackage) return UpdateCheck.ChannelFor(hasPackageIdentity: false);
        if (status != insufficientBuffer) return null;

        var package = Package.Current;
        return UpdateCheck.ChannelFor(hasPackageIdentity: true, package.SignatureKind == PackageSignatureKind.Store,
            package.Id.FamilyName);
    }

    private static async Task<UpdateNotice?> CheckGitHubAsync(CancellationToken token)
    {
        if (Environment.ProcessPath is not { } path) return null;
        var file = FileVersionInfo.GetVersionInfo(path);
        var installed = new Version(file.FileMajorPart, file.FileMinorPart, file.FileBuildPart, file.FilePrivatePart);
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        return await GitHubReleaseUpdate.CheckAsync(client, installed, token);
    }

    internal static async Task OpenAsync(UpdateNotice notice)
    {
        if (notice.Channel == UpdateChannel.MicrosoftStore)
        {
            try { if (await Launcher.LaunchUriAsync(StorePage)) return; }
            catch (Exception) { } // Continue through the browser when the Store protocol is unavailable.
            OpenInBrowser(WebStorePage);
        }
        else if (GitHubReleaseUpdate.ReleasePage(notice.ReleaseTag) is { } page) OpenInBrowser(page);
    }

    private static void OpenInBrowser(Uri page)
    {
        using var process = Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, nint packageFullName);
}
