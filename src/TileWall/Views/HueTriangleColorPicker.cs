using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using TileWall.Resources;
using Windows.Foundation;
using Windows.System;
using RgbColor = Windows.UI.Color;

namespace TileWall.Views;

internal sealed class HueTriangleColorPicker : Grid
{
    private const int SurfaceSize = 188;
    private const int PixelSize = 2 * SurfaceSize;
    private const double Center = SurfaceSize / 2d;
    private const double RingOuter = 88;
    private const double RingInner = 71;
    private const double RingMidline = (RingOuter + RingInner) / 2;
    private const double HueHandleLength = 22;
    private const double TriangleRadius = 67;
    private static readonly Field[] Fields = Enum.GetValues<Field>();
    private static readonly int[] Limits = [255, 255, 255, 360, 100, 100];
    private static readonly Lazy<byte[]> RingPixels = new(DrawRing);

    private readonly Canvas _surface = new()
    {
        Width = SurfaceSize, Height = SurfaceSize, VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
    };
    private readonly Image _image = new() { Width = SurfaceSize, Height = SurfaceSize, IsHitTestVisible = false };
    private readonly Polygon _hueHandle = CreateHueHandle();
    private readonly RotateTransform _hueHandleRotation = new();
    private readonly Ellipse _colorPoint = CreateColorPoint();
    private readonly SolidColorBrush _swatchFill = new(Microsoft.UI.Colors.White);
    private readonly TextBlock[] _labels = new TextBlock[Fields.Length];
    private readonly TextBox[] _inputs = new TextBox[Fields.Length];
    private readonly string[] _observedText = new string[Fields.Length];
    private WriteableBitmap? _bitmap;
    private byte[]? _pixels;
    private PickerHsl _selection = new(0, 1, 0);
    private RgbColor _color = Microsoft.UI.Colors.White;
    private uint? _pointerId;
    private bool _movingHue;

    internal HueTriangleColorPicker()
    {
        ColumnSpacing = 14;
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _surface.Children.Add(_image);
        _surface.Children.Add(_colorPoint);
        _surface.Children.Add(_hueHandle);
        _hueHandle.RenderTransform = _hueHandleRotation;
        AutomationProperties.SetAutomationId(_surface, "background-color-surface");
        var swatch = VisualStyles.InputFrame();
        swatch.Width = 2 * RingOuter;
        swatch.Height = 24;
        swatch.Background = _swatchFill;
        swatch.IsHitTestVisible = false;
        AutomationProperties.SetAutomationId(swatch, "background-color-swatch");
        Children.Add(new StackPanel
        {
            Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
            Children = { _surface, swatch },
        });

        var form = new Grid { ColumnSpacing = 10, RowSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(form, 1);
        Children.Add(form);
        foreach (var field in Fields)
        {
            var index = (int)field;
            var isCode = field == Field.Code;
            var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            var input = new TextBox
            {
                MinWidth = 0, Width = 76, MaxLength = isCode ? 7 : 3,
                HorizontalAlignment = HorizontalAlignment.Left,
                TextAlignment = isCode ? TextAlignment.Left : TextAlignment.Right,
                // Suppress the stock clear button so focused values still fit in the narrow boxes.
                TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(3, 5, 3, 6),
            };
            input.Resources["TextControlThemeMinWidth"] = 0d;
            if (!isCode)
                input.InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Number } } };
            AutomationProperties.SetAutomationId(input, $"background-color-{field.ToString().ToLowerInvariant()}");
            AutomationProperties.SetLabeledBy(input, label);
            _labels[index] = label;
            _inputs[index] = input;
            form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(label, index);
            Grid.SetRow(input, index);
            Grid.SetColumn(input, 1);
            form.Children.Add(label);
            form.Children.Add(input);
            input.TextChanged += (_, _) =>
            {
                // WinUI can deliver updates from RefreshFields after the assignment returns.
                if (input.Text == _observedText[index]) return;
                _observedText[index] = input.Text;
                ReadInput(field, input);
            };
            input.LostFocus += (_, _) => RefreshFields();
            input.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.Enter) return;
                e.Handled = true;
                RefreshFields();
            };
        }

        _surface.PointerPressed += BeginPick;
        _surface.PointerMoved += MovePick;
        _surface.PointerReleased += EndPick;
        _surface.PointerCanceled += EndPick;
        _surface.PointerCaptureLost += (_, e) => { if (_pointerId == e.Pointer.PointerId) _pointerId = null; };
        Loaded += (_, _) =>
        {
            if (_bitmap is not null) return;
            _bitmap = new WriteableBitmap(PixelSize, PixelSize);
            _pixels = new byte[PixelSize * PixelSize * 4];
            DrawSurface();
            _image.Source = _bitmap;
        };
        RefreshStrings();
        RefreshFields();
        MoveMarkers();
    }

    internal RgbColor Color
    {
        get => _color;
        set
        {
            var opaque = RgbColor.FromArgb(255, value.R, value.G, value.B);
            if (!opaque.Equals(_color)) SetSelection(PickerHsl.FromColor(opaque, _selection.Hue), exact: opaque);
        }
    }

    internal event Action<RgbColor>? ColorChanged;

    internal void RefreshStrings()
    {
        AutomationProperties.SetName(_surface, ProductStrings.Get("ColorPicker.Surface"));
        foreach (var field in Fields)
        {
            var label = ProductStrings.Get($"ColorPicker.{field}");
            _labels[(int)field].Text = label;
            AutomationProperties.SetName(_inputs[(int)field], label);
        }
    }

    private void ReadInput(Field field, TextBox input)
    {
        if (field == Field.Code)
        {
            var code = input.Text.AsSpan().Trim();
            if (code.StartsWith("#", StringComparison.Ordinal)) code = code[1..];
            if (code.Length == 6 && uint.TryParse(code, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
                SetRgb(RgbColor.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb), input);
            return;
        }
        if (!int.TryParse(input.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value > Limits[(int)field]) return;

        switch (field)
        {
            case Field.Red:
                SetRgb(RgbColor.FromArgb(255, (byte)value, _color.G, _color.B), input);
                break;
            case Field.Green:
                SetRgb(RgbColor.FromArgb(255, _color.R, (byte)value, _color.B), input);
                break;
            case Field.Blue:
                SetRgb(RgbColor.FromArgb(255, _color.R, _color.G, (byte)value), input);
                break;
            case Field.Hue:
                SetSelection(_selection with { Hue = PickerHsl.NormalizeHue(value) }, input);
                break;
            case Field.Lightness:
                SetSelection(_selection with { Lightness = value / 100d }, input);
                break;
            case Field.Saturation:
                SetSelection(_selection with { Saturation = value / 100d }, input);
                break;
        }
    }

    private void SetRgb(RgbColor color, TextBox input)
    {
        if (color.Equals(_color)) return;
        SetSelection(PickerHsl.FromColor(color, _selection.Hue), input, color);
    }

    private void SetSelection(PickerHsl value, TextBox? source = null, RgbColor? exact = null)
    {
        var hueChanged = _selection.Hue != value.Hue;
        var color = exact ?? value.ToColor();
        var colorChanged = !_color.Equals(color);
        _selection = value;
        _color = color;
        if (colorChanged) _swatchFill.Color = color;
        if (hueChanged && _bitmap is not null) DrawSurface();
        MoveMarkers();
        RefreshFields(source);
        if (colorChanged) ColorChanged?.Invoke(color);
    }

    private void RefreshFields(TextBox? source = null)
    {
        string[] values =
        [
            IntegerText(_color.R), IntegerText(_color.G), IntegerText(_color.B),
            IntegerText(_selection.Hue), IntegerText(100 * _selection.Lightness),
            IntegerText(100 * _selection.Saturation), MemberBackgroundPicker.ColorText(_color),
        ];
        for (var index = 0; index < values.Length; index++)
        {
            var input = _inputs[index];
            if (input == source) continue;
            _observedText[index] = values[index];
            if (input.Text != values[index]) input.Text = values[index];
        }
    }

    private static string IntegerText(double value) =>
        Math.Round(value, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);

    private void BeginPick(object sender, PointerRoutedEventArgs e)
    {
        var pointer = e.GetCurrentPoint(_surface);
        if (_pointerId is not null || !pointer.IsInContact ||
            !pointer.Properties.IsLeftButtonPressed) return;
        var point = pointer.Position;
        var radius = Math.Sqrt(DistanceSquared(point, new Point(Center, Center)));
        var onRing = Math.Abs(radius - RingMidline) <= HueHandleLength / 2 + .5;
        if (!onRing && !Triangle.ForHue(_selection.Hue).Contains(point)) return;
        if (!_surface.CapturePointer(e.Pointer)) return;
        _pointerId = e.Pointer.PointerId;
        _movingHue = onRing;
        Pick(point);
        e.Handled = true;
    }

    private void MovePick(object sender, PointerRoutedEventArgs e)
    {
        if (_pointerId != e.Pointer.PointerId) return;
        Pick(e.GetCurrentPoint(_surface).Position);
        e.Handled = true;
    }

    private void EndPick(object sender, PointerRoutedEventArgs e)
    {
        if (_pointerId != e.Pointer.PointerId) return;
        _pointerId = null;
        _surface.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void Pick(Point point)
    {
        if (_movingHue)
            SetSelection(_selection with { Hue = HueAt(point) });
        else
        {
            var triangle = Triangle.ForHue(_selection.Hue);
            var weights = triangle.Weights(triangle.Clamp(point));
            SetSelection(PickerHsl.FromTriangleWeights(_selection.Hue, weights.Pure, weights.White));
        }
    }

    private void MoveMarkers()
    {
        PositionMarker(_hueHandle, PointAt(_selection.Hue, RingMidline));
        _hueHandleRotation.Angle = -_selection.Hue;
        PositionMarker(_colorPoint, Triangle.ForHue(_selection.Hue).PointFor(_selection.TriangleWeights));
    }

    private static void PositionMarker(FrameworkElement marker, Point center)
    {
        Canvas.SetLeft(marker, center.X - marker.Width / 2);
        Canvas.SetTop(marker, center.Y - marker.Height / 2);
    }

    private static Polygon CreateHueHandle() => new()
    {
        Width = HueHandleLength, Height = 12, IsHitTestVisible = false,
        RenderTransformOrigin = new Point(.5, .5),
        Fill = new SolidColorBrush(Microsoft.UI.Colors.White),
        Stroke = new SolidColorBrush(Microsoft.UI.Colors.Black), StrokeThickness = 1,
        Points = new PointCollection
        {
            new(.5, .5), new(4, .5), new(4, 4.5), new(HueHandleLength - 4, 4.5),
            new(HueHandleLength - 4, .5), new(HueHandleLength - .5, .5),
            new(HueHandleLength - .5, 11.5), new(HueHandleLength - 4, 11.5),
            new(HueHandleLength - 4, 7.5), new(4, 7.5), new(4, 11.5), new(.5, 11.5),
        },
    };

    private static Ellipse CreateColorPoint() => new()
    {
        Width = 14, Height = 14, IsHitTestVisible = false,
        Fill = new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop { Color = Microsoft.UI.Colors.White, Offset = 0 },
                new GradientStop { Color = Microsoft.UI.Colors.White, Offset = .36 },
                new GradientStop { Color = RgbColor.FromArgb(180, 0, 0, 0), Offset = .52 },
                new GradientStop { Color = RgbColor.FromArgb(0, 0, 0, 0), Offset = 1 },
            },
        },
    };

    private static byte[] DrawRing()
    {
        var pixels = new byte[PixelSize * PixelSize * 4];
        var center = new Point(Center, Center);
        for (var y = 0; y < PixelSize; y++)
        for (var x = 0; x < PixelSize; x++)
        {
            var point = PixelCenter(x, y);
            var radius = Math.Sqrt(DistanceSquared(point, center));
            if (radius < RingInner || radius > RingOuter) continue;
            var color = new PickerHsl(HueAt(point), .5, 1).ToColor();
            WritePixel(pixels, x, y, color.R, color.G, color.B);
        }
        return pixels;
    }

    private void DrawSurface()
    {
        if (_bitmap is not { } bitmap || _pixels is not { } pixels) return;
        RingPixels.Value.CopyTo(pixels, 0);
        var triangle = Triangle.ForHue(_selection.Hue);
        var color = new PickerHsl(_selection.Hue, .5, 1).ToColor();
        var start = (int)(2 * (Center - TriangleRadius));
        var end = (int)(2 * (Center + TriangleRadius));
        for (var y = start; y < end; y++)
        for (var x = start; x < end; x++)
        {
            var (pure, white) = triangle.Weights(PixelCenter(x, y));
            if (pure < 0 || white < 0 || pure + white > 1) continue;
            byte Channel(byte value) => (byte)Math.Round(pure * value + white * 255);
            WritePixel(pixels, x, y, Channel(color.R), Channel(color.G), Channel(color.B));
        }
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels);
        bitmap.Invalidate();
    }

    private static Point PixelCenter(int x, int y) => new((x + .5) / 2, (y + .5) / 2);

    private static void WritePixel(byte[] pixels, int x, int y, byte red, byte green, byte blue)
    {
        var index = (y * PixelSize + x) * 4;
        pixels[index] = blue;
        pixels[index + 1] = green;
        pixels[index + 2] = red;
        pixels[index + 3] = 255;
    }

    private static Point PointAt(double hue, double radius)
    {
        var angle = hue * Math.PI / 180;
        return new Point(Center + radius * Math.Cos(angle), Center - radius * Math.Sin(angle));
    }

    private static double HueAt(Point point) =>
        PickerHsl.NormalizeHue(Math.Atan2(Center - point.Y, point.X - Center) * 180 / Math.PI);

    private static double DistanceSquared(Point first, Point second)
    {
        var dx = first.X - second.X;
        var dy = first.Y - second.Y;
        return dx * dx + dy * dy;
    }

    private readonly record struct Triangle(Point Pure, Point White, Point Black)
    {
        internal static Triangle ForHue(double hue) =>
            new(PointAt(hue, TriangleRadius), PointAt(hue + 240, TriangleRadius), PointAt(hue + 120, TriangleRadius));

        internal (double Pure, double White) Weights(Point point)
        {
            var px = point.X - Black.X;
            var py = point.Y - Black.Y;
            var pureX = Pure.X - Black.X;
            var pureY = Pure.Y - Black.Y;
            var whiteX = White.X - Black.X;
            var whiteY = White.Y - Black.Y;
            var determinant = pureX * whiteY - pureY * whiteX;
            return ((px * whiteY - py * whiteX) / determinant, (pureX * py - pureY * px) / determinant);
        }

        internal bool Contains(Point point)
        {
            var (pure, white) = Weights(point);
            return pure >= 0 && white >= 0 && pure + white <= 1;
        }

        internal Point Clamp(Point point)
        {
            if (Contains(point)) return point;
            var first = Project(point, Pure, White);
            var second = Project(point, White, Black);
            var third = Project(point, Black, Pure);
            var nearest = DistanceSquared(point, first) <= DistanceSquared(point, second) ? first : second;
            return DistanceSquared(point, nearest) <= DistanceSquared(point, third) ? nearest : third;
        }

        internal Point PointFor((double Pure, double White) weights)
        {
            var black = 1 - weights.Pure - weights.White;
            return new Point(weights.Pure * Pure.X + weights.White * White.X + black * Black.X,
                weights.Pure * Pure.Y + weights.White * White.Y + black * Black.Y);
        }

        private static Point Project(Point point, Point start, Point end)
        {
            var dx = end.X - start.X;
            var dy = end.Y - start.Y;
            var distance = Math.Clamp(((point.X - start.X) * dx + (point.Y - start.Y) * dy) / (dx * dx + dy * dy), 0, 1);
            return new Point(start.X + dx * distance, start.Y + dy * distance);
        }
    }

    private enum Field { Red, Green, Blue, Hue, Lightness, Saturation, Code }
}
