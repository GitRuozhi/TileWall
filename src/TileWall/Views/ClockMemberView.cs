using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using TileWall.Core.Components;
using TileWall.Core.Wall;
using TileWall.Resources;
using Windows.Foundation;

namespace TileWall.Views;

internal sealed class ClockMemberView : Grid
{
    private const double WideDialDiameter = 60;
    private const double SecondsSize = 48;
    private const double MediumDaypartSpacing = 2;
    private const double WideDaypartSpacing = 0;
    internal static readonly FontFamily ClockFont = new("ms-appx:///Assets/Fonts/RobotoCondensed.ttf#Roboto Condensed");

    private readonly ClockMember _member;
    private readonly WallMetrics _metrics;
    private readonly WallVisualStyle _style;
    private readonly List<TextBlock> _labels = [];
    private readonly AnalogDial? _dial;
    private readonly TextBlock? _time, _daypart, _seconds;
    private readonly (Run Prefix, Run Seconds)? _wideTime;

    internal ClockMemberView(ClockMember member, WallMetrics metrics, WallVisualStyle style,
        DateTimeOffset? initialUtcNow = null)
    {
        _member = member;
        _metrics = metrics;
        _style = style;
        Width = metrics.WidthOf(member.LocalBounds.Width);
        Height = metrics.HeightOf(member.LocalBounds.Height);
        CornerRadius = WallCornerStyle.TileCorners(style);
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, Width, Height) };
        FlowDirection = FlowDirection.LeftToRight;

        var size = ClockComponentRules.ClosestSize(member.LocalBounds.Size);
        if (size is TileSizePreset.Small or TileSizePreset.Wide)
        {
            _dial = new AnalogDial(size == TileSizePreset.Small ? Math.Min(Width, Height) : WideDialDiameter);
            AutomationProperties.SetAutomationId(_dial, $"clock-dial-{member.Id}");
        }

        if (size == TileSizePreset.Small)
        {
            Children.Add(_dial!);
        }
        else
        {
            var medium = size == TileSizePreset.Medium;
            _time = NumberLabel("time", medium ? 28 : 36);
            _daypart = Label("daypart", 14, secondary: true);
            _daypart.Margin = new Thickness(medium ? 5 : 8, medium ? MediumDaypartSpacing : 0, 0, 0);
            if (medium)
            {
                _seconds = NumberLabel("seconds", SecondsSize);
                Children.Add(MediumLayout(_time, _daypart, _seconds));
            }
            else
            {
                var prefix = new Run();
                var seconds = new Run { FontSize = SecondsSize };
                _time.LineHeight = SecondsSize;
                _time.Inlines.Add(prefix);
                _time.Inlines.Add(seconds);
                _wideTime = (prefix, seconds);
                Children.Add(WideLayout(_dial!, _time, _daypart));
            }
        }

        ActualThemeChanged += (_, _) => RefreshAppearance();
        RefreshAppearance();
        Refresh(initialUtcNow ?? DateTimeOffset.UtcNow);
    }

    internal void RefreshAppearance()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var color = MemberBackgroundRules.GetColor(_member.Visual, dark);
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb((byte)Math.Round(color.A * color.Opacity), color.R, color.G, color.B));
        var light = _member.Visual.BackgroundMode == MemberBackgroundMode.Color
            ? color.R * 299 + color.G * 587 + color.B * 114 > 180_000 : !dark;
        var foreground = new SolidColorBrush(light ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White);
        foreach (var label in _labels) label.Foreground = foreground;
        _dial?.SetInk(foreground);
    }

    internal ClockMemberView CloneForDrag() => new(_member, _metrics, _style) { IsHitTestVisible = false };

    internal void Refresh(DateTimeOffset utcNow)
    {
        var local = utcNow.ToLocalTime();
        var time = local.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        if (_wideTime is { } wideTime)
        {
            wideTime.Prefix.Text = time[..6];
            wideTime.Seconds.Text = time[6..];
        }
        else if (_time is not null) _time.Text = time[..5];
        if (_seconds is not null) _seconds.Text = time[6..];
        if (_daypart is not null) _daypart.Text = ProductStrings.Get(local.Hour switch
        {
            < 5 => "Clock.Night",
            < 9 => "Clock.EarlyMorning",
            < 12 => "Clock.Morning",
            < 14 => "Clock.Midday",
            < 18 => "Clock.Afternoon",
            _ => "Clock.Evening",
        });
        if (_dial is { } dial)
        {
            dial.Refresh(local);
            AutomationProperties.SetName(dial, time);
        }
    }

    private TextBlock Label(string name, double fontSize, bool secondary = false)
    {
        var label = new TextBlock
        {
            FontFamily = ClockFont,
            FontWeight = FontWeights.ExtraLight,
            FontSize = fontSize,
            LineHeight = fontSize + (secondary ? 2 : 0),
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Opacity = secondary ? 0.78 : 1,
        };
        if (secondary) label.TextTrimming = TextTrimming.CharacterEllipsis;
        AutomationProperties.SetAutomationId(label, $"clock-{name}-{_member.Id}");
        _labels.Add(label);
        return label;
    }

    private TextBlock NumberLabel(string name, double fontSize)
    {
        var label = Label(name, fontSize);
        Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
        return label;
    }

    private static Grid MediumLayout(TextBlock time, TextBlock daypart, TextBlock seconds)
    {
        var grid = new Grid { Padding = new Thickness(8, 4, 8, 1), IsHitTestVisible = false };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        seconds.HorizontalAlignment = HorizontalAlignment.Right;
        seconds.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetRow(daypart, 1);
        Grid.SetRow(seconds, 2);
        grid.Children.Add(time);
        grid.Children.Add(daypart);
        grid.Children.Add(seconds);
        return grid;
    }

    private static Grid WideLayout(AnalogDial dial, TextBlock time, TextBlock daypart)
    {
        var grid = new Grid { Padding = new Thickness(4, 8, 4, 8), ColumnSpacing = 4, IsHitTestVisible = false };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(dial.Width) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var text = new StackPanel { Spacing = WideDaypartSpacing, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(time);
        text.Children.Add(daypart);
        Grid.SetColumn(text, 1);
        grid.Children.Add(dial);
        grid.Children.Add(text);
        return grid;
    }

    private sealed class AnalogDial : Canvas
    {
        private readonly double _center, _radius;
        private readonly Ellipse _pivot;
        private readonly Line[] _marks, _hands;

        internal AnalogDial(double diameter)
        {
            Width = Height = diameter;
            HorizontalAlignment = HorizontalAlignment.Center;
            VerticalAlignment = VerticalAlignment.Center;
            IsHitTestVisible = false;
            var scale = diameter / WideDialDiameter;
            _center = diameter / 2;
            _radius = _center - scale;
            _marks = new Line[12];
            var outer = _radius - scale;
            for (var index = 0; index < _marks.Length; index++)
            {
                var angle = Math.Tau * index / _marks.Length;
                var major = index % 3 == 0;
                var inner = outer - (major ? 4.5 : 2.5) * scale;
                _marks[index] = new Line
                {
                    X1 = _center + Math.Sin(angle) * inner, Y1 = _center - Math.Cos(angle) * inner,
                    X2 = _center + Math.Sin(angle) * outer, Y2 = _center - Math.Cos(angle) * outer,
                    StrokeThickness = 1.1 * scale, Opacity = major ? 0.9 : 0.72,
                };
                Children.Add(_marks[index]);
            }

            _hands = [Hand(1.8 * scale), Hand(1.3 * scale), Hand(0.85 * scale)];
            _hands[2].Opacity = 0.65;
            foreach (var hand in _hands) Children.Add(hand);
            var pivotSize = 2.8 * scale;
            _pivot = new Ellipse { Width = pivotSize, Height = pivotSize };
            SetLeft(_pivot, _center - pivotSize / 2);
            SetTop(_pivot, _center - pivotSize / 2);
            Children.Add(_pivot);
        }

        private Line Hand(double thickness) => new()
        {
            X1 = _center, Y1 = _center, StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        };

        internal void SetInk(SolidColorBrush ink)
        {
            _pivot.Fill = ink;
            foreach (var mark in _marks) mark.Stroke = ink;
            foreach (var hand in _hands) hand.Stroke = ink;
        }

        internal void Refresh(DateTimeOffset time)
        {
            SetHand(_hands[0], (time.Hour % 12 + time.Minute / 60.0) / 12, 0.52);
            SetHand(_hands[1], (time.Minute + time.Second / 60.0) / 60, 0.73);
            SetHand(_hands[2], time.Second / 60.0, 0.81);
        }

        private void SetHand(Line hand, double fraction, double length)
        {
            var angle = Math.Tau * fraction;
            hand.X2 = _center + Math.Sin(angle) * _radius * length;
            hand.Y2 = _center - Math.Cos(angle) * _radius * length;
        }
    }
}
