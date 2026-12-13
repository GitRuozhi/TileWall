using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using TileWall.Core.Wall;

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

    internal static Grid ResizablePreviewPage(FrameworkElement previewPane, StackPanel cards,
        double preferredHeight, Button primary, Button cancel, double minimumFormWidth = 310)
    {
        const double gap = 24;
        var page = new Grid
        {
            Width = DefaultPreviewPageWidth, MinWidth = 680, Height = preferredHeight, ColumnSpacing = gap,
        };
        var left = new ColumnDefinition
        {
            Width = new GridLength(DefaultPreviewPageWidth - gap - DefaultPreviewFormWidth, GridUnitType.Star),
        };
        var right = new ColumnDefinition { Width = new GridLength(DefaultPreviewFormWidth, GridUnitType.Star) };
        page.ColumnDefinitions.Add(left);
        page.ColumnDefinitions.Add(right);
        void UpdateColumns(double pageWidth)
        {
            var available = Math.Max(2, pageWidth - gap);
            var rightMinimum = Math.Min(DefaultPreviewFormWidth, available * .67);
            var leftMinimum = Math.Min(220, available - rightMinimum);
            if (right.MinWidth != rightMinimum) right.MinWidth = rightMinimum;
            if (left.MinWidth != leftMinimum) left.MinWidth = leftMinimum;
        }
        UpdateColumns(DefaultPreviewPageWidth);
        page.SizeChanged += (_, args) => UpdateColumns(args.NewSize.Width);
        var controls = WithVisibleVerticalScrollBar(new ScrollViewer(), cards, minimumFormWidth);
        var actions = ActionCard(primary, cancel);
        var form = new Grid { RowSpacing = cards.Spacing };
        form.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        form.RowDefinitions.Add(new() { Height = GridLength.Auto });
        form.Children.Add(controls);
        Grid.SetRow(actions, 1);
        form.Children.Add(actions);
        page.Children.Add(previewPane);
        Grid.SetColumn(form, 1);
        page.Children.Add(form);
        return page;
    }

    internal static Grid WithVisibleVerticalScrollBar(ScrollViewer viewer, FrameworkElement content, double minimumContentWidth)
    {
        viewer.Content = content;
        viewer.VerticalScrollMode = ScrollMode.Enabled;
        viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        viewer.HorizontalScrollMode = ScrollMode.Enabled;
        viewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        var scrollBar = new ScrollBar
        {
            Orientation = Orientation.Vertical, IndicatorMode = ScrollingIndicatorMode.MouseIndicator,
            Width = 16, IsTabStop = false, Visibility = Visibility.Collapsed,
        };
        var frame = new Grid();
        frame.ColumnDefinitions.Add(new ColumnDefinition());
        frame.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        frame.Children.Add(viewer);
        Grid.SetColumn(scrollBar, 1);
        frame.Children.Add(scrollBar);
        var synchronizing = false;
        void Synchronize()
        {
            var extent = Math.Max(0, viewer.ScrollableHeight);
            var viewport = Math.Max(0, viewer.ViewportHeight);
            synchronizing = true;
            try
            {
                scrollBar.Maximum = extent;
                scrollBar.ViewportSize = viewport;
                scrollBar.SmallChange = 32;
                scrollBar.LargeChange = Math.Max(32, viewport - 32);
                scrollBar.Value = Math.Clamp(viewer.VerticalOffset, 0, extent);
            }
            finally { synchronizing = false; }
            scrollBar.IsEnabled = viewer.IsEnabled && extent > .5;
            scrollBar.Visibility = extent > .5 ? Visibility.Visible : Visibility.Collapsed;
        }
        scrollBar.ValueChanged += (_, args) =>
        {
            if (!synchronizing) viewer.ChangeView(null, args.NewValue, null, disableAnimation: true);
        };
        viewer.Loaded += (_, _) => Synchronize();
        viewer.ViewChanged += (_, _) => Synchronize();
        viewer.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, (_, _) => Synchronize());
        viewer.RegisterPropertyChangedCallback(ScrollViewer.ViewportHeightProperty, (_, _) => Synchronize());
        viewer.RegisterPropertyChangedCallback(Control.IsEnabledProperty, (_, _) => Synchronize());
        viewer.SizeChanged += (_, args) =>
        {
            var width = Math.Max(minimumContentWidth, args.NewSize.Width);
            if (content.Width != width) content.Width = width;
            // The stock horizontal scrollbar overlays the last row.
            viewer.Padding = new Thickness(0, 0, 0, width > args.NewSize.Width ? 16 : 0);
        };
        return frame;
    }

    internal static double ToggleRowMinHeight => (double)Application.Current.Resources["TileWallToggleRowMinHeight"];

    internal static Grid FormRow(TextBlock label, FrameworkElement value, double labelWidth, double gap,
        double stackBelow = 0)
    {
        var row = new Grid { ColumnSpacing = gap, RowSpacing = gap };
        var minValueHeight = value is ToggleSwitch ? ToggleRowMinHeight : 0;
        void SetStacked(bool stacked)
        {
            row.ColumnDefinitions.Clear();
            row.RowDefinitions.Clear();
            if (stacked)
            {
                row.MinHeight = 0;
                row.RowDefinitions.Add(new() { Height = GridLength.Auto });
                row.RowDefinitions.Add(new() { Height = GridLength.Auto, MinHeight = minValueHeight });
            }
            else
            {
                row.MinHeight = minValueHeight;
                row.ColumnDefinitions.Add(new() { Width = new GridLength(labelWidth) });
                row.ColumnDefinitions.Add(new());
            }
            Grid.SetColumn(value, stacked ? 0 : 1);
            Grid.SetRow(value, stacked ? 1 : 0);
        }
        SetStacked(labelWidth <= 0);
        if (labelWidth > 0 && stackBelow > 0)
            row.SizeChanged += (_, args) =>
            {
                var stacked = args.NewSize.Width < stackBelow;
                if (stacked != (Grid.GetRow(value) == 1)) SetStacked(stacked);
            };
        row.Children.Add(label);
        row.Children.Add(value);
        AutomationProperties.SetLabeledBy(value, label);
        return row;
    }

    internal static Border ActionCard(Button primary, Button cancel)
    {
        var actions = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        void SetStacked(bool stacked)
        {
            actions.ColumnDefinitions.Clear();
            actions.RowDefinitions.Clear();
            if (stacked)
            {
                actions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                actions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            else
            {
                actions.ColumnDefinitions.Add(new ColumnDefinition());
                actions.ColumnDefinitions.Add(new ColumnDefinition());
            }
            Grid.SetRow(cancel, stacked ? 1 : 0);
            Grid.SetColumn(cancel, stacked ? 0 : 1);
        }
        SetStacked(false);
        actions.SizeChanged += (_, args) =>
        {
            var stacked = args.NewSize.Width < 346;
            if (stacked != (Grid.GetRow(cancel) == 1)) SetStacked(stacked);
        };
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
