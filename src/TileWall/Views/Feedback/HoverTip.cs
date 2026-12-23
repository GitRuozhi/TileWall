using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace TileWall.Views.Feedback;

/// <summary>One tooltip per XAML root, including its dialogs and flyouts.</summary>
internal static class HoverTip
{
    private const double TileTipMaxWidth = 330;

    private sealed class Registration
    {
        internal string? Text, AutomationHelp;
        internal bool DisabledOnly, IsTile;
        internal FrameworkElement? HoverRegion, DecorationHost;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, Registration> Registrations = new();
    private static readonly ConditionalWeakTable<XamlRoot, Host> Hosts = new();

    internal static void Set(FrameworkElement owner, string? text, bool disabledOnly = false,
        FrameworkElement? hoverRegion = null, FrameworkElement? decorationHost = null, bool isTile = false)
    {
        if (string.IsNullOrWhiteSpace(text)) text = null;
        if (!Registrations.TryGetValue(owner, out var registration))
        {
            if (text is null) return;
            registration = new Registration();
            Registrations.Add(owner, registration);
            Host? host = null;
            void Connect()
            {
                if (owner.XamlRoot is not { } root) return;
                host = Hosts.GetValue(root, static item => new Host(item));
                host.Connect(owner);
            }
            owner.Loaded += (_, _) => Connect();
            owner.Unloaded += (_, _) => { host?.Disconnect(owner); host = null; };
            if (owner is MenuFlyoutItemBase item)
            {
                item.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, args) =>
                    host?.ObserveMenuPointer(item, args)), true);
                item.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, args) =>
                    host?.ObserveMenuPointer(item, args)), true);
                item.PointerExited += (_, _) => host?.Forget(item);
            }
            owner.GotFocus += (_, _) =>
            {
                if (owner is Control { FocusState: FocusState.Keyboard })
                    host?.ShowForKeyboard(owner);
            };
            owner.LostFocus += (_, _) => host?.Forget(owner, keyboardOnly: true);
            if (owner.IsLoaded) Connect();
        }

        if (registration.Text == text && registration.DisabledOnly == disabledOnly && registration.IsTile == isTile &&
            registration.HoverRegion == hoverRegion && registration.DecorationHost == decorationHost) return;
        registration.Text = text;
        registration.DisabledOnly = disabledOnly;
        registration.IsTile = isTile;
        registration.HoverRegion = hoverRegion;
        registration.DecorationHost = decorationHost;
        var currentHelp = AutomationProperties.GetHelpText(owner);
        if (string.IsNullOrEmpty(currentHelp) || currentHelp == registration.AutomationHelp)
        {
            AutomationProperties.SetHelpText(owner, text ?? string.Empty);
            registration.AutomationHelp = text;
        }
        if (owner.XamlRoot is { } xamlRoot && Hosts.TryGetValue(xamlRoot, out var manager)) manager.Refresh(owner);
    }

    internal static string? GetText(FrameworkElement owner) =>
        Registrations.TryGetValue(owner, out var registration) ? registration.Text : null;

    internal static void Dismiss(UIElement owner)
    {
        if (owner.XamlRoot is { } root && Hosts.TryGetValue(root, out var host)) host.Dismiss();
    }

    // Some reopened owned windows miss routed mouse movement while the
    // pointer is over a disabled control. Read the actual window pointer there.
    internal static void TrackWindow(FrameworkElement owner, Func<Point?>? pointer)
    {
        if (owner.XamlRoot is not { } root) return;
        if (pointer is null)
        {
            if (Hosts.TryGetValue(root, out var current)) current.Track(null);
            return;
        }
        Hosts.GetValue(root, static item => new Host(item)).Track(pointer);
    }

    private sealed class Host
    {
        private readonly XamlRoot _root;
        private readonly DispatcherQueueTimer _delay, _poll;
        private readonly ConditionalWeakTable<UIElement, object> _inputScopes = new();
        private readonly ConditionalWeakTable<ScrollViewer, object> _scrolls = new();
        private readonly HashSet<FrameworkElement> _decorations = [];
        private readonly Popup _popup;
        private readonly Border _panel;
        private readonly TextBlock _text;
        private Func<Point?>? _readPointer;
        private FrameworkElement? _owner;
        private Point? _lastPointer;
        private Rect _ownerBounds;
        private bool _keyboard, _menuPointer;

        internal Host(XamlRoot root)
        {
            _root = root;
            var content = root.Content!;
            _delay = content.DispatcherQueue.CreateTimer();
            _delay.Interval = TimeSpan.FromMilliseconds(550);
            _delay.IsRepeating = false;
            _delay.Tick += (_, _) =>
            {
                if (_owner is { } owner && (_keyboard
                    ? owner is Control { FocusState: FocusState.Keyboard }
                    : _menuPointer || _lastPointer is { } point && ReferenceEquals(FindOwner(point), owner)))
                    Show(owner);
                else Dismiss();
            };
            _poll = content.DispatcherQueue.CreateTimer();
            _poll.Interval = TimeSpan.FromMilliseconds(100);
            _poll.IsRepeating = true;
            _poll.Tick += (_, _) =>
            {
                if (_menuPointer) return;
                if (_readPointer?.Invoke() is { } point)
                {
                    if (_lastPointer != point) Observe(point);
                }
                else if (!_keyboard) { Dismiss(); _lastPointer = null; }
            };
            _panel = (Border)XamlReader.Load("""
                <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    IsHitTestVisible="False" Padding="8,5" MaxWidth="520"
                    Background="{ThemeResource TileWallNoticeBackgroundBrush}">
                    <TextBlock Foreground="{ThemeResource TileWallNoticeTextBrush}" FontSize="12"
                        TextWrapping="Wrap" TextTrimming="CharacterEllipsis" />
                </Border>
                """);
            _text = (TextBlock)_panel.Child;
            AutomationProperties.SetAccessibilityView(_panel, AccessibilityView.Raw);
            // Transparent padding keeps a gap whichever side fits on the display.
            var popupContent = new Border { Child = _panel, IsHitTestVisible = false, Padding = new Thickness(0, 6, 0, 6) };
            AutomationProperties.SetAccessibilityView(popupContent, AccessibilityView.Raw);
            _popup = new Popup
            {
                XamlRoot = root, Child = popupContent, IsHitTestVisible = false, IsLightDismissEnabled = false,
                ShouldConstrainToRootBounds = false,
            };
            root.Changed += (_, _) =>
            {
                if (_owner is not { } owner) return;
                if (!CanShow(owner, out _) || _menuPointer) { Dismiss(); return; }
                if (_keyboard) return;
                if (_lastPointer is not { } point || !ReferenceEquals(FindOwner(point), owner))
                    Dismiss();
                else if (_popup.IsOpen)
                {
                    Rect bounds;
                    try { bounds = Bounds(owner); }
                    catch { Dismiss(); return; }
                    if (bounds != _ownerBounds) Dismiss();
                }
            };
            AttachInput(content);
        }

        internal void Connect(FrameworkElement owner)
        {
            Refresh(owner);
            for (DependencyObject? node = owner; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is ScrollViewer scroll && !_scrolls.TryGetValue(scroll, out _))
                {
                    _scrolls.Add(scroll, new());
                    scroll.ViewChanged += (_, _) => Dismiss();
                }
                if (VisualTreeHelper.GetParent(node) is Popup && node is UIElement popupContent)
                    AttachInput(popupContent);
            }
            // Popup presenters can have an internal visual parent instead of
            // the Popup itself. Observe their separate input route as well.
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(_root))
                if (popup.Child is UIElement child && Contains(child, owner)) AttachInput(child);
        }

        internal void Disconnect(FrameworkElement owner)
        {
            _decorations.Remove(owner);
            Forget(owner);
        }

        private static bool Contains(DependencyObject scope, DependencyObject child)
        {
            for (DependencyObject? node = child; node is not null; node = VisualTreeHelper.GetParent(node))
                if (ReferenceEquals(node, scope)) return true;
            return false;
        }

        private void AttachInput(UIElement scope)
        {
            if (_inputScopes.TryGetValue(scope, out _)) return;
            _inputScopes.Add(scope, new());
            scope.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(Move), true);
            scope.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(Move), true);
            scope.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Dismiss()), true);
            scope.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => Dismiss()), true);
            // Clear the old tip before the control edits a value or moves keyboard focus.
            scope.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, _) => Dismiss()), true);
            scope.PointerExited += (_, args) =>
            {
                var position = args.GetCurrentPoint(null).Position;
                if (!_menuPointer && _owner is { } owner && !ReferenceEquals(FindOwner(position), owner))
                {
                    Dismiss();
                    _lastPointer = null;
                }
            };
            if (scope is FrameworkElement element) element.Unloaded += (_, _) =>
            {
                if (ReferenceEquals(scope, _root.Content))
                {
                    _poll.Stop();
                    _readPointer = null;
                }
                if (_owner is { } owner && Contains(scope, owner)) Dismiss();
            };
        }

        private void Move(object sender, PointerRoutedEventArgs args)
        {
            if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
            var point = args.GetCurrentPoint(null);
            if (point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed) { Dismiss(); return; }
            if (_menuPointer) return;
            if (_lastPointer != point.Position) Observe(point.Position);
        }

        internal void ObserveMenuPointer(MenuFlyoutItemBase item, PointerRoutedEventArgs args)
        {
            if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse || !CanShow(item, out _)) return;
            var pointer = args.GetCurrentPoint(item);
            if (pointer.Properties.IsLeftButtonPressed || pointer.Properties.IsRightButtonPressed) return;
            if (_menuPointer && ReferenceEquals(item, _owner)) return;
            Dismiss();
            _owner = item;
            _menuPointer = true;
            _delay.Start();
        }

        private void Observe(Point position)
        {
            if (!_root.IsHostVisible) { Dismiss(); return; }
            if (position.X < 0 || position.Y < 0 || position.X >= _root.Size.Width || position.Y >= _root.Size.Height)
            { Dismiss(); return; }
            var next = FindOwner(position);
            if (!ReferenceEquals(next, _owner) || _keyboard)
            {
                Dismiss();
                _owner = next;
                if (next is not null) _delay.Start();
            }
            _lastPointer = position;
        }

        private FrameworkElement? FindOwner(Point point)
        {
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(_root).Reverse())
            {
                if (ReferenceEquals(popup, _popup) || popup.Child is not FrameworkElement { IsLoaded: true } content ||
                    !content.IsHitTestVisible || !Bounds(content).Contains(point)) continue;
                return Find(point, content);
            }
            return Find(point, _root.Content);
        }

        private FrameworkElement? Find(Point point, UIElement? scope)
        {
            if (scope is null) return null;
            // Decorative covers remain outside WinUI hit testing. Match their bounds
            // within the actual row and preview instead of redirecting pointer input.
            foreach (var decoration in _decorations)
                if (CanShow(decoration, out var decorationTip) && decorationTip.DecorationHost is { IsLoaded: true } host &&
                    VisibleAncestors(host, scope) && Bounds(host).Contains(point) &&
                    InHoverRegion(decorationTip, point) &&
                    Bounds(decoration).Contains(point)) return decoration;
            foreach (var hit in VisualTreeHelper.FindElementsInHostCoordinates(point, scope, includeAllElements: true))
                if (hit is FrameworkElement owner && owner.IsHitTestVisible && CanShow(owner, out var tip) &&
                    InHoverRegion(tip, point) && VisibleAncestors(owner, scope))
                    return owner;
            return null;
        }

        private static bool InHoverRegion(Registration tip, Point point) => tip.HoverRegion is null ||
            tip.HoverRegion.IsLoaded && Bounds(tip.HoverRegion).Contains(point);

        private static bool VisibleAncestors(FrameworkElement owner, UIElement scope)
        {
            if (ReferenceEquals(owner, scope)) return true;
            for (var node = VisualTreeHelper.GetParent(owner); node is UIElement parent; node = VisualTreeHelper.GetParent(node))
            {
                if (!parent.IsHitTestVisible || parent.Visibility != Visibility.Visible) return false;
                if (ReferenceEquals(node, scope)) return true;
            }
            return false;
        }

        private static bool CanShow(FrameworkElement owner, out Registration registration) =>
            Registrations.TryGetValue(owner, out registration!) && registration.Text is not null &&
            owner is { IsLoaded: true, Visibility: Visibility.Visible } &&
            (!registration.DisabledOnly || owner is Control { IsEnabled: false });

        internal void ShowForKeyboard(FrameworkElement owner)
        {
            if (!CanShow(owner, out _)) return;
            Dismiss();
            _keyboard = true;
            _owner = owner;
            _delay.Start();
        }

        internal void Refresh(FrameworkElement owner)
        {
            if (CanShow(owner, out var registration) && registration.DecorationHost is not null)
                _decorations.Add(owner);
            else _decorations.Remove(owner);
            if (!ReferenceEquals(_owner, owner)) return;
            if (!CanShow(owner, out _)) Dismiss();
            else if (_popup.IsOpen) Show(owner);
        }

        internal void Forget(FrameworkElement owner, bool keyboardOnly = false)
        {
            if (ReferenceEquals(_owner, owner) && (!keyboardOnly || _keyboard)) Dismiss();
        }

        internal void Track(Func<Point?>? reader)
        {
            _readPointer = reader;
            _lastPointer = null;
            if (reader is null) { _poll.Stop(); Dismiss(); }
            else _poll.Start();
        }

        internal void Dismiss()
        {
            _delay.Stop();
            _owner = null;
            _keyboard = false;
            _menuPointer = false;
            if (_popup.IsOpen)
            {
                _popup.IsOpen = false;
                _popup.PlacementTarget = null;
            }
        }

        private void Show(FrameworkElement owner)
        {
            if (!CanShow(owner, out var registration) || !_root.IsHostVisible) return;
            _panel.CornerRadius = new CornerRadius(VisualStyles.Rounded ? 6 : 0);
            _panel.Width = double.NaN;
            _panel.MaxWidth = registration.IsTile ? TileTipMaxWidth : 520;
            _panel.RequestedTheme = owner.ActualTheme;
            _text.Text = registration.Text;
            _popup.DesiredPlacement = registration.IsTile ? PopupPlacementMode.Top : PopupPlacementMode.TopEdgeAlignedLeft;
            _popup.PlacementTarget = owner;
            _ownerBounds = Bounds(owner);
            _popup.IsOpen = true;
        }

        private static Rect Bounds(FrameworkElement element) => element.TransformToVisual(null)
            .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }
}
