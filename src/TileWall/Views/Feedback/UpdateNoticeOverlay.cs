using TileWall.Core.Updates;
using TileWall.Resources;

namespace TileWall.Views;

internal sealed class UpdateNoticeOverlay : StatusOverlay
{
    private static readonly TimeSpan DisplayDuration = TimeSpan.FromSeconds(32);
    private UpdateChannel _channel;

    internal UpdateNoticeOverlay() : base(followWallStyle: true)
    {
        SetAutomationIds("wall-update-notice", "wall-update-notice-dismiss");
    }

    internal void Show(UpdateNotice notice, Action open)
    {
        _channel = notice.Channel;
        Present(ProductStrings.Get("Update.Available"), FeedbackKind.Discovery, DisplayDuration, open, ActionLabel());
    }

    internal void RefreshStrings()
    {
        if (Text.Length > 0) SetText(ProductStrings.Get("Update.Available"), ActionLabel());
    }

    private string ActionLabel() => ProductStrings.Get(_channel == UpdateChannel.MicrosoftStore
        ? "Update.OpenMicrosoftStore" : "Update.ViewRelease");
}
