using Microsoft.UI.Xaml;
using TileWall.Core.Shell;
using TileWall.Views;
using Windows.ApplicationModel.DataTransfer;

namespace TileWall;

public sealed partial class MainWindow
{
    internal Func<ExplorerAddMessage, SecondaryWallWindow?, bool>? AcceptDroppedPaths { private get; set; }

    private bool CanAcceptWallDrop(SecondaryWallWindow? origin) => CanProcessExternalImport &&
        (origin?.CanInteract() ?? AppWindow.IsVisible) && !_windowClosing && !ShutdownStarted && AcceptDroppedPaths is not null;

    private bool IsFileDrop(DragEventArgs e, SecondaryWallWindow? origin) => CanAcceptWallDrop(origin) &&
        (e.AllowedOperations & DataPackageOperation.Copy) != 0 && e.DataView.Contains(StandardDataFormats.StorageItems);

    private void ConnectSecondaryFileDrop(SecondaryWallWindow wall)
    {
        wall.Scroll.AllowDrop = true;
        wall.Scroll.DragOver += (_, args) => UpdateWallDragOver(args, wall);
        wall.Scroll.Drop += (_, args) => AcceptWallDrop(args, wall);
    }

    private void OnWallDragOver(object sender, DragEventArgs e) => UpdateWallDragOver(e, null);

    private void UpdateWallDragOver(DragEventArgs e, SecondaryWallWindow? origin)
    {
        e.AcceptedOperation = IsFileDrop(e, origin) ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.Handled = true;
    }

    private void OnWallDrop(object sender, DragEventArgs e) => AcceptWallDrop(e, null);

    private async void AcceptWallDrop(DragEventArgs e, SecondaryWallWindow? origin)
    {
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        if (!IsFileDrop(e, origin)) return;

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (!CanAcceptWallDrop(origin)) return;
            var paths = items.Select(item => item.Path).ToArray();
            var message = await Task.Run(() => ExplorerAddPayload.FromPaths(paths));
            if (CanAcceptWallDrop(origin) && AcceptDroppedPaths?.Invoke(message, origin) == true)
                e.AcceptedOperation = DataPackageOperation.Copy;
        }
        catch (Exception ex) { AppLog.Warn("ExternalAdd", $"Could not read dropped items: {ex.Message}"); }
        finally { deferral.Complete(); }
    }
}
