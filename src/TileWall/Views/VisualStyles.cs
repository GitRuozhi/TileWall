using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using TileWall.Core.Wall;
using Windows.Foundation;

namespace TileWall.Views;

/// <summary>Shared control and page chrome; tile visuals have their own corner rules.</summary>
internal static class VisualStyles
{
    private const double DefaultPreviewPageWidth = 930;
    private const double DefaultPreviewFormWidth = 460;
    private static readonly (Type Type, double Radius)[] ControlCorners =
    [
        (typeof(Button), 4), (typeof(ToggleButton), 4), (typeof(RepeatButton), 4),
        (typeof(TextBox), 4), (typeof(NumberBox), 4), (typeof(ComboBox), 4),
        (typeof(MenuFlyoutPresenter), 8), (typeof(FlyoutPresenter), 8),
        (typeof(MenuFlyoutItem), 4), (typeof(ToggleMenuFlyoutItem), 4), (typeof(MenuFlyoutSubItem), 4),
    ];
    private static (Type Key, Style Win10, Style Win11)[]? _controlStyles;
    private static WallVisualStyle _committedStyle;
    private static event Action<bool>? StyleChanged;

    internal static bool Rounded => _committedStyle == WallVisualStyle.Win11;

    internal static void ApplyCommittedStyle(WallVisualStyle style)
    {
        if (_committedStyle == style) return;
        _committedStyle = style;
        var resources = Application.Current.Resources;
        _controlStyles ??= ControlCorners.Select(entry =>
        {
            var flat = (Style)resources[entry.Type];
            var rounded = new Style { TargetType = entry.Type, BasedOn = flat };
            rounded.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(entry.Radius)));
            return (entry.Type, flat, rounded);
        }).ToArray();
        foreach (var (key, flat, rounded) in _controlStyles)
            resources[key] = Rounded ? rounded : flat;
        StyleChanged?.Invoke(Rounded);
    }

    internal static void TrackChrome(FrameworkElement element, Action<bool> update)
    {
        update(Rounded);
        element.Loaded += (_, _) =>
        {
            StyleChanged -= update;
            StyleChanged += update;
            update(Rounded);
        };
        element.Unloaded += (_, _) => StyleChanged -= update;
    }

    internal static Grid ResizablePreviewPage(FrameworkElement previewPane, StackPanel cards, Size budget,
        double preferredHeight, Button primary, Button cancel) =>
        PreviewPage(previewPane, cards, budget, DefaultPreviewPageWidth, DefaultPreviewFormWidth,
            preferredHeight, (primary, cancel));

    internal static Grid PreviewPage(FrameworkElement previewPane, StackPanel cards, Size budget,
        double preferredWidth, double preferredRightWidth, double? preferredHeight = null,
        (Button Primary, Button Cancel)? footer = null)
    {
        const double gap = 24;
        var stretchRight = preferredHeight.HasValue;
        var width = Math.Min(preferredWidth, budget.Width);
        var columnSpace = Math.Max(2, width - gap);
        var minRight = Math.Min(preferredRightWidth, Math.Min(340, columnSpace * .75));
        var minLeft = Math.Min(220, columnSpace - minRight);
        var right = Math.Min(preferredRightWidth, columnSpace - minLeft);
        var page = new Grid
        {
            Width = width, MinWidth = Math.Min(680, width), ColumnSpacing = gap,
            Height = preferredHeight is { } height ? Math.Min(height, budget.Height) : double.NaN,
            MaxHeight = budget.Height,
        };
        page.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(stretchRight ? Math.Max(1, columnSpace - right) : 1, GridUnitType.Star),
            MinWidth = minLeft,
        });
        page.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = stretchRight ? new GridLength(Math.Max(1, right), GridUnitType.Star) : new GridLength(right),
            MinWidth = stretchRight ? minRight : 0,
        });
        var controls = new ScrollViewer { Content = cards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled };
        FrameworkElement rightPane = controls;
        if (footer is { } buttons)
        {
            var actions = ActionCard(buttons.Primary, buttons.Cancel, stacked: right < 370);
            var form = new Grid { RowSpacing = cards.Spacing };
            form.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            form.RowDefinitions.Add(new() { Height = GridLength.Auto });
            form.Children.Add(controls);
            Grid.SetRow(actions, 1);
            form.Children.Add(actions);
            rightPane = form;
        }
        page.Children.Add(previewPane);
        Grid.SetColumn(rightPane, 1);
        page.Children.Add(rightPane);
        return page;
    }

    internal static double ToggleRowMinHeight => (double)Application.Current.Resources["TileWallToggleRowMinHeight"];

    internal static Grid FormRow(TextBlock label, FrameworkElement value, double labelWidth, double gap)
    {
        var row = new Grid { ColumnSpacing = gap, RowSpacing = gap };
        var minValueHeight = value is ToggleSwitch ? ToggleRowMinHeight : 0;
        if (labelWidth > 0)
        {
            row.MinHeight = minValueHeight;
            row.ColumnDefinitions.Add(new() { Width = new GridLength(labelWidth) });
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(value, 1);
        }
        else
        {
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto, MinHeight = minValueHeight });
            Grid.SetRow(value, 1);
        }
        row.Children.Add(label);
        row.Children.Add(value);
        AutomationProperties.SetLabeledBy(value, label);
        return row;
    }

    internal static Border ActionCard(Button primary, Button cancel, bool stacked = false)
    {
        var actions = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        if (stacked)
        {
            actions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            actions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(cancel, 1);
        }
        else
        {
            actions.ColumnDefinitions.Add(new ColumnDefinition());
            actions.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(cancel, 1);
        }
        TrackChrome(primary, rounded =>
            primary.Style = (Style)Application.Current.Resources[rounded
                ? "TileWallWin11DialogPrimaryButtonStyle" : "TileWallDialogPrimaryButtonStyle"]);
        primary.HorizontalAlignment = cancel.HorizontalAlignment = HorizontalAlignment.Stretch;
        actions.Children.Add(primary);
        actions.Children.Add(cancel);
        return Card(actions);
    }

    internal static Border Card(UIElement content, bool useTileBackground = true)
    {
        var card = (Border)XamlReader.Load("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                Padding="12" Background="{ThemeResource TileWallSurfaceBrush}"
                BorderBrush="{ThemeResource TileWallFloatingStrokeBrush}" />
            """);
        card.Child = content;
        TrackChrome(card, rounded =>
        {
            card.CornerRadius = new CornerRadius(rounded ? 8 : 0);
            card.BorderThickness = new Thickness(rounded ? 1 : 0);
            card.Padding = new Thickness(rounded ? 11 : 12);
        });
        if (useTileBackground) card.Loaded += (_, _) =>
        {
            if (OwnedDialogWindow.PreviewCardBackground(card.XamlRoot) is { } brush) card.Background = brush;
        };
        return card;
    }

    internal static Border InputFrame(bool transparent = false)
    {
        var frame = (Border)XamlReader.Load("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                CornerRadius="0" BorderThickness="1"
                Background="{ThemeResource TileWallSurfaceBrush}"
                BorderBrush="{ThemeResource TileWallStrokeBrush}" />
            """);
        if (transparent) frame.Background = null;
        TrackChrome(frame, rounded => frame.CornerRadius = new CornerRadius(rounded ? 4 : 0));
        return frame;
    }
}
