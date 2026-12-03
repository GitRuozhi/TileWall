using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TileWall.Core.Wall;
using TileWall.Resources;
using Windows.System;

namespace TileWall.Views;

internal sealed class SearchMemberView : Grid
{
    private readonly TextBox _input = new()
    {
        MinWidth = 0,
        Padding = new Thickness(28, 4, 8, 4),
        IsSpellCheckEnabled = false,
        IsTextPredictionEnabled = false,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private bool _updating, _composing;
    private int _composition;

    internal SearchMemberView(WallVisualStyle style, bool interactive, bool canDrag = false)
    {
        CornerRadius = WallCornerStyle.TileCorners(style);
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Padding = new Thickness(5);
        ColumnSpacing = 4;
        ColumnDefinitions.Add(new() { Width = new(14) });
        ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var gripIcon = ActionIcon.Glyph("\uE700", 12);
        gripIcon.HorizontalAlignment = HorizontalAlignment.Center;
        var grip = new Border { Background = Background, Child = gripIcon, IsHitTestVisible = canDrag };
        AutomationProperties.SetAutomationId(grip, "wall-search-drag-handle");
        if (canDrag)
        {
            var dragTip = ProductStrings.Get("Search.DragHandle");
            AutomationProperties.SetName(grip, dragTip);
            ActionIcon.SetTip(grip, dragTip);
        }
        _input.PlaceholderText = ProductStrings.Get("Search.Input");
        _input.IsReadOnly = !interactive;
        _input.IsTabStop = interactive;
        AutomationProperties.SetName(_input, _input.PlaceholderText);
        AutomationProperties.SetAutomationId(_input, "wall-search-input");
        var searchIcon = ActionIcon.Glyph(ActionIcon.Search, 14);
        searchIcon.HorizontalAlignment = HorizontalAlignment.Left;
        searchIcon.Margin = new Thickness(8, 0, 0, 0);
        AutomationProperties.SetAccessibilityView(searchIcon, AccessibilityView.Raw);
        var inputSlot = new Grid();
        inputSlot.Children.Add(_input);
        inputSlot.Children.Add(searchIcon);
        SetColumn(inputSlot, 1);
        Children.Add(grip);
        Children.Add(inputSlot);
        IsHitTestVisible = interactive;
        if (!interactive) return;

        ActionIcon.SetTip(_input, _input.PlaceholderText);
        _input.TextChanged += (_, _) => PublishQuery();
        _input.TextCompositionStarted += (_, _) => { _composition++; _composing = true; };
        _input.TextCompositionEnded += (_, _) =>
        {
            var revision = _composition;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (revision != _composition) return;
                _composing = false;
                PublishQuery();
            });
        };
        _input.AddHandler(KeyDownEvent, new KeyEventHandler(OnInputKeyDown), true);
    }

    internal event Action<string>? QueryChanged, Submitted;
    internal event Action? EscapeRequested;

    internal bool FocusInput() => _input.Focus(FocusState.Programmatic);

    internal void ResetSession()
    {
        _composition++;
        _composing = false;
        SetQuery(string.Empty);
    }

    internal void SetQuery(string query)
    {
        if (_composing || _input.Text == query) return;
        _updating = true;
        try { _input.Text = query; }
        finally { _updating = false; }
    }

    internal static bool ContainsInput(DependencyObject? source)
    {
        var isInput = false;
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is SearchMemberView) return isInput;
            isInput |= node is TextBox;
        }
        return false;
    }

    private void PublishQuery()
    {
        if (!_updating && !_composing) QueryChanged?.Invoke(_input.Text);
    }

    private void OnInputKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_composing) return;
        if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            Submitted?.Invoke(_input.Text);
        }
        else if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            EscapeRequested?.Invoke();
        }
    }
}
