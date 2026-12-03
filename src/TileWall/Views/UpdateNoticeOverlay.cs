using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using TileWall.Core.Updates;
using TileWall.Resources;
using Windows.Foundation;

namespace TileWall.Views;

internal sealed class UpdateNoticeOverlay : Panel
{
    private const double TopInset = 28;
    private const double RightInset = 52;
    private const double CardWidth = 392;
    private static readonly TimeSpan DisplayDuration = TimeSpan.FromSeconds(32);
    private readonly Grid _card = new();
    private readonly Button _openButton;
    private readonly Button _dismiss = new()
    {
        AllowFocusOnInteraction = false, Width = 32, Height = 32, Padding = new Thickness(6),
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 12, 0),
    };
    private readonly TextBlock _title = new()
    {
        FontSize = 18, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 52, 0),
    };
    private readonly ScaleTransform _progressScale = new();
    private readonly DispatcherQueueTimer _timer;
    private UpdateNotice? _notice;
    private Action? _open;
    private long _shownAt;

    internal UpdateNoticeOverlay()
    {
        Visibility = Visibility.Collapsed;
        _openButton = (Button)XamlReader.Load("""
            <Button xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                Background="{ThemeResource TileWallSurfaceBrush}" BorderBrush="{ThemeResource AccentFillColorDefaultBrush}"
                BorderThickness="1" Padding="0" MinWidth="0" MinHeight="84" AllowFocusOnInteraction="False"
                HorizontalAlignment="Stretch" VerticalAlignment="Stretch"
                HorizontalContentAlignment="Stretch" VerticalContentAlignment="Stretch" />
            """);
        var track = (Border)XamlReader.Load("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                Background="{ThemeResource TileWallFloatingStrokeBrush}" Height="4" Margin="1,0,1,1"
                VerticalAlignment="Bottom" IsHitTestVisible="False">
                <Border Background="{ThemeResource AccentFillColorDefaultBrush}" />
            </Border>
            """);
        var fill = (Border)track.Child;
        fill.RenderTransformOrigin = new Point(.5, .5);
        fill.RenderTransform = _progressScale;
        var content = new Grid();
        content.Children.Add(_title);
        content.Children.Add(track);
        _openButton.Content = content;
        _card.Children.Add(_openButton);
        _dismiss.Content = ActionIcon.Glyph(ActionIcon.Cancel, 14);
        _card.Children.Add(_dismiss);
        Children.Add(_card);
        VisualStyles.TrackChrome(_openButton, rounded => _openButton.CornerRadius = new CornerRadius(rounded ? 8 : 0));
        AutomationProperties.SetLiveSetting(_title, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(_openButton, "wall-update-notice");
        AutomationProperties.SetAutomationId(_dismiss, "wall-update-notice-dismiss");
        _dismiss.Click += (_, _) => Clear();
        _openButton.Click += (_, _) =>
        {
            var open = _open;
            Clear();
            open?.Invoke();
        };
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(33);
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) => UpdateProgress();
        Unloaded += (_, _) => Clear();
    }

    internal void Show(UpdateNotice notice, Action open)
    {
        _notice = notice;
        _open = open;
        RefreshStrings();
        _progressScale.ScaleX = 1;
        Visibility = Visibility.Visible;
        _shownAt = Stopwatch.GetTimestamp();
        _timer.Start();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_notice == notice)
                FrameworkElementAutomationPeer.CreatePeerForElement(_title)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        });
    }

    internal void RefreshStrings()
    {
        if (_notice is null) return;
        _title.Text = ProductStrings.Get("Update.Available");
        AutomationProperties.SetName(_openButton, _title.Text);
        AutomationProperties.SetHelpText(_openButton, ProductStrings.Get(_notice.Channel == UpdateChannel.MicrosoftStore
            ? "Update.OpenMicrosoftStore" : "Update.ViewRelease"));
        var close = ProductStrings.Get("Common.Close");
        AutomationProperties.SetName(_dismiss, close);
        ActionIcon.SetTip(_dismiss, close);
    }

    internal void Clear()
    {
        _timer.Stop();
        _notice = null;
        _open = null;
        Visibility = Visibility.Collapsed;
    }

    private void UpdateProgress()
    {
        if (_notice is null) return;
        var elapsed = Stopwatch.GetElapsedTime(_shownAt);
        if (elapsed >= DisplayDuration)
        {
            Clear();
            return;
        }
        _progressScale.ScaleX = 1 - elapsed / DisplayDuration;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _card.Measure(new Size(AvailableCardWidth(availableSize.Width), Math.Max(0, availableSize.Height - 2 * TopInset)));
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = AvailableCardWidth(finalSize.Width);
        var height = Math.Min(_card.DesiredSize.Height, Math.Max(0, finalSize.Height - TopInset));
        _card.Arrange(new Rect(Math.Max(0, finalSize.Width - width - RightInset), TopInset, width, height));
        return finalSize;
    }

    private static double AvailableCardWidth(double hostWidth) => Math.Min(CardWidth, Math.Max(0, hostWidth - RightInset - 16));
}
