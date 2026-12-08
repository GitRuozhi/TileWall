using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using TileWall.ApplicationModel;
using TileWall.Core.Components;
using TileWall.Core.Settings;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Views.Feedback;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.UI;
using Windows.UI.ViewManagement;
using Colors = Microsoft.UI.Colors;

namespace TileWall.Views;

internal sealed class WeatherMemberView : Grid
{
    private static readonly AccessibilitySettings Accessibility = new();
    private static readonly UISettings SystemUi = new();
    private static readonly bool HasMotionPreferenceEvent =
        ApiInformation.IsEventPresent("Windows.UI.ViewManagement.UISettings", "AnimationsEnabledChanged");
    private static readonly TimeSpan CurrentWeatherLimit = TimeSpan.FromHours(24);
    private static readonly string[] WindDirections = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];
    private const string Missing = "—";
    private const double CreditHeight = 19;
    private const double SummaryGlyphSize = 26;

    private readonly WeatherMember _member;
    private readonly WallMetrics _metrics;
    private readonly WallVisualStyle _style;
    private readonly TileSizePreset _size;
    private readonly CultureInfo _culture = CultureInfo.GetCultureInfo(WallLanguages.ResolveTag(ProductStrings.Language));
    private readonly SolidColorBrush _ink = new();
    private readonly SolidColorBrush _secondaryInk = new();
    private readonly SolidColorBrush _tileBackground = new();
    private readonly WeatherGlyph.Palette _palette = new();
    private readonly Grid _body = new() { IsHitTestVisible = false };
    private readonly Grid _emptyLayout;
    private readonly TextBlock _status;
    private readonly TextBlock? _emptyLocation;
    private readonly List<ForecastCell> _forecastCells = [];
    private Grid? _weatherLayout;
    private TextBlock? _location;
    private Run? _temperatureNumber, _temperatureUnit;
    private double _temperatureSize;
    private WeatherGlyph? _currentGlyph;
    private WeatherDisplay? _display;
    private WeatherCurrent? _reading;
    private DateOnly? _today;
    private bool _expired, _rendered, _running, _loaded, _motionSubscribed;

    internal WeatherMemberView(WeatherMember member, WallMetrics metrics, WallVisualStyle style, WeatherDisplay? display = null)
    {
        _member = member;
        _metrics = metrics;
        _style = style;
        _size = WeatherComponentRules.GetSize(member.LocalBounds.Size);
        Width = metrics.WidthOf(member.LocalBounds.Width);
        Height = metrics.HeightOf(member.LocalBounds.Height);
        Background = _tileBackground;
        CornerRadius = WallCornerStyle.TileCorners(style);
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, Width, Height) };
        Language = _culture.Name;
        AutomationProperties.SetAutomationId(this, $"weather-{member.Id}");
        AutomationProperties.SetAccessibilityView(_body, AccessibilityView.Raw);

        var small = _size == TileSizePreset.Small;
        _status = Label(small ? 14 : 16, align: small ? TextAlignment.Center : TextAlignment.Left);
        _status.TextWrapping = TextWrapping.Wrap;
        _status.MaxLines = 3;
        _emptyLayout = Rows(small ? [null] : [24, null, CreditHeight]);
        _emptyLayout.Padding = small ? new Thickness(2) : new Thickness(7, 5, 7, 5);
        Add(_emptyLayout, _status, row: small ? 0 : 1);
        if (!small)
        {
            _emptyLocation = Label(17, strong: true);
            Add(_emptyLayout, _emptyLocation);
            Add(_emptyLayout, BuildCredit(), row: 2);
        }
        _body.Children.Add(_emptyLayout);
        Children.Add(_body);

        ActualThemeChanged += (_, _) => RefreshAppearance();
        Loaded += (_, _) =>
        {
            _loaded = true;
            RefreshTime(DateTimeOffset.UtcNow);
            UpdateMotion();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            UpdateMotion();
        };
        RefreshAppearance();
        Update(display);
    }

    internal string AccessibleName { get; private set; } = string.Empty;
    internal string HoverText { get; private set; } = string.Empty;

    internal WeatherMemberView CloneForDrag() => new(_member, _metrics, _style, _display) { IsHitTestVisible = false };

    internal void RefreshAppearance()
    {
        var highContrast = Accessibility.HighContrast;
        var dark = ActualTheme == ElementTheme.Dark;
        var color = MemberBackgroundRules.GetColor(_member.Visual, dark);
        _tileBackground.Color = highContrast ? SystemUi.GetColorValue(UIColorType.Background) :
            Color.FromArgb((byte)Math.Round(color.A * color.Opacity), color.R, color.G, color.B);
        var lightTile = _member.Visual.BackgroundMode == MemberBackgroundMode.Color
            ? color.R * 299 + color.G * 587 + color.B * 114 > 149_000 : !dark;
        _ink.Color = highContrast ? SystemUi.GetColorValue(UIColorType.Foreground) : lightTile ? Colors.Black : Colors.White;
        _secondaryInk.Color = WithAlpha(_ink.Color, highContrast ? (byte)255 : (byte)232);
        _palette.Apply(_ink.Color, !lightTile, highContrast);
    }

    internal void SetRunning(bool running)
    {
        if (_running == running) return;
        _running = running;
        UpdateMotion();
    }

    internal void RefreshTime(DateTimeOffset utcNow) => Update(_display, utcNow);

    internal void Update(WeatherDisplay? display, DateTimeOffset? utcNow = null)
    {
        var now = utcNow ?? DateTimeOffset.UtcNow;
        var configured = !string.IsNullOrWhiteSpace(_member.LocationKey);
        var snapshot = configured ? display?.Snapshot : null;
        var today = snapshot?.LocalDateAt(now);
        var expired = snapshot is not null && now - snapshot.UpdatedAt > CurrentWeatherLimit;
        var current = !expired && snapshot?.CurrentAt(now) is { HasData: true } reading ? reading : null;
        if (_rendered && _display == display && _today == today && _expired == expired && _reading == current) return;
        _rendered = true;
        _display = display;
        _reading = current;
        _today = today;
        _expired = expired;

        var stale = snapshot is not null && (expired || display?.IsStale == true);
        var hasForecast = snapshot is not null && today is { } localDay && snapshot.Days.Any(day => day.Date >= localDay && day.HasData);
        var location = _member.LocationLabel ?? snapshot?.LocationLabel ?? _member.LocationKey ?? string.Empty;
        var status = !configured ? Text("Configure") :
            display?.IsLoading != false ? Text("Pending") : Text("Unavailable");

        if (snapshot is not null && today is { } date && (current is not null || hasForecast))
        {
            if (_weatherLayout is null)
            {
                _weatherLayout = BuildWeatherLayout();
                _body.Children.Add(_weatherLayout);
            }
            _weatherLayout.Visibility = Visibility.Visible;
            _emptyLayout.Visibility = Visibility.Collapsed;
            UpdateWeather(snapshot, date, location, current);
            status = ConditionName(current?.Condition);
        }
        else
        {
            if (_weatherLayout is not null) _weatherLayout.Visibility = Visibility.Collapsed;
            _emptyLayout.Visibility = Visibility.Visible;
            _status.Text = !configured || _size != TileSizePreset.Small ? status :
                display?.IsLoading != false ? "…" : Missing;
            SetText(_emptyLocation, location);
        }

        UpdateDescription(snapshot, today, location, current, status, stale);
        UpdateMotion();
    }

    private Grid BuildWeatherLayout() => _size switch
    {
        TileSizePreset.Small => BuildSmallLayout(),
        TileSizePreset.Wide => BuildWideLayout(),
        TileSizePreset.Large => BuildLargeLayout(),
        _ => BuildMediumLayout(),
    };

    private Grid BuildSmallLayout()
    {
        var grid = Rows(null, 25);
        grid.Padding = new Thickness(1, 1, 1, 1);
        _currentGlyph = new WeatherGlyph(19, _palette, animate: true);
        Add(grid, _currentGlyph);
        Add(grid, Temperature(22, 14, TextAlignment.Center), row: 1);
        return grid;
    }

    private Grid BuildMediumLayout()
    {
        var grid = Rows(null, CreditHeight);
        grid.Padding = new Thickness(6, 5, 6, 5);
        Add(grid, BuildSummary(citySize: 17, temperatureSize: 33, unitSize: 16, glyphSize: 24));
        Add(grid, BuildCredit(), row: 1);
        return grid;
    }

    private Grid BuildSummary(double citySize, double temperatureSize, double unitSize, double glyphSize)
    {
        var summary = Rows(citySize + 6, null);
        _location = Label(citySize, strong: true);
        Add(summary, _location);
        Add(summary, BuildReading(temperatureSize, unitSize, glyphSize), row: 1);
        return summary;
    }

    private Grid BuildReading(double temperatureSize, double unitSize, double glyphSize)
    {
        var reading = Columns((double?)null);
        reading.ColumnSpacing = 2;
        reading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _currentGlyph = new WeatherGlyph(glyphSize, _palette, animate: true);
        Add(reading, Temperature(temperatureSize, unitSize));
        Add(reading, _currentGlyph, column: 1);
        return reading;
    }

    private Grid BuildWideLayout()
    {
        var grid = Rows(null, CreditHeight);
        grid.Padding = new Thickness(8, 5, 8, 5);
        var body = Columns(101, null);
        body.ColumnSpacing = 8;
        Add(body, BuildSummary(citySize: 18, temperatureSize: 35, unitSize: 17, glyphSize: SummaryGlyphSize));

        var preview = Rows(23, 23, null);
        var day = Label(16, strong: true, align: TextAlignment.Center);
        var glyph = new WeatherGlyph(22, _palette);
        var high = ForecastTemperature(16);
        var low = ForecastTemperature(16, secondary: true);
        var range = Columns(null, null);
        Add(range, high);
        Add(range, low, column: 1);
        Add(preview, day);
        Add(preview, glyph, row: 1);
        Add(preview, range, row: 2);
        _forecastCells.Add(new(1, day, glyph, high, low));
        Add(body, preview, column: 1);
        Add(grid, body);
        Add(grid, BuildCredit(), row: 1);
        return grid;
    }

    private Grid BuildLargeLayout()
    {
        var grid = Rows(28, 51, null, CreditHeight);
        grid.Padding = new Thickness(11, 8, 11, 8);
        _location = Label(21, strong: true);
        Add(grid, _location);
        Add(grid, BuildReading(43, 21, glyphSize: 39), row: 1);

        var threeDays = Rows(null, null, null);
        for (var row = 0; row < 3; row++)
        {
            var cell = Columns(null, 26, 42, 42);
            var day = Label(16);
            day.FontFamily = ClockMemberView.ClockFont;
            var glyph = new WeatherGlyph(22, _palette);
            var high = ForecastTemperature(17);
            var low = ForecastTemperature(17, secondary: true);
            Add(cell, day);
            Add(cell, glyph, column: 1);
            Add(cell, high, column: 2);
            Add(cell, low, column: 3);
            Add(threeDays, cell, row: row);
            _forecastCells.Add(new(row, day, glyph, high, low));
        }
        Add(grid, threeDays, row: 2);
        Add(grid, BuildCredit(), row: 3);
        return grid;
    }

    private TextBlock BuildCredit()
    {
        var source = Label(14, secondary: true, text: FooterSource);
        source.FontFamily = ClockMemberView.ClockFont;
        return source;
    }

    private TextBlock ForecastTemperature(double size, bool secondary = false)
    {
        var reading = Label(size, secondary, align: TextAlignment.Center);
        reading.FontFamily = ClockMemberView.ClockFont;
        return reading;
    }

    private TextBlock Temperature(double size, double unitSize, TextAlignment align = TextAlignment.Left)
    {
        var temperature = Label(size, strong: true, align: align);
        temperature.FontFamily = ClockMemberView.ClockFont;
        temperature.TextTrimming = TextTrimming.None;
        Typography.SetNumeralAlignment(temperature, FontNumeralAlignment.Tabular);
        _temperatureSize = size;
        _temperatureNumber = new Run();
        _temperatureUnit = new Run { FontSize = unitSize };
        temperature.Inlines.Add(_temperatureNumber);
        temperature.Inlines.Add(_temperatureUnit);
        return temperature;
    }

    private void UpdateWeather(WeatherSnapshot snapshot, DateOnly today, string location, WeatherCurrent? current)
    {
        var temperature = TemperatureText(current?.TemperatureCelsius, degrees: false);
        var longReading = temperature.Length >= 4;
        _temperatureNumber!.FontSize = longReading ? _size switch
        {
            TileSizePreset.Small => 17,
            TileSizePreset.Medium => 25,
            TileSizePreset.Wide => 29,
            _ => _temperatureSize,
        } : _size == TileSizePreset.Small && temperature.Length == 3 ? 21 : _temperatureSize;
        if (_size == TileSizePreset.Small)
            _temperatureUnit!.FontSize = longReading ? 13 : 14;
        _temperatureNumber.Text = temperature;
        _temperatureUnit!.Text = temperature == Missing ? string.Empty : Unit;
        _currentGlyph!.SetCondition(current?.Condition ?? WeatherCondition.Unknown);
        if (_size is TileSizePreset.Medium or TileSizePreset.Wide)
        {
            var typicalSize = _size == TileSizePreset.Medium ? 24 : SummaryGlyphSize;
            var compactGlyph = longReading || (_size == TileSizePreset.Medium && temperature.Length == 3);
            _currentGlyph.Width = _currentGlyph.Height = compactGlyph ? 19 : typicalSize;
        }
        SetText(_location, location);

        foreach (var cell in _forecastCells)
        {
            var date = today.AddDays(cell.Offset);
            var forecast = snapshot.Days.FirstOrDefault(day => day.Date == date);
            cell.Date.Text = cell.Offset switch
            {
                0 => Text("Today"),
                1 => Text("Tomorrow"),
                _ => date.ToString("ddd", _culture),
            };
            cell.Glyph.SetCondition(forecast?.Condition ?? WeatherCondition.Unknown);
            cell.High.Text = TemperatureText(forecast?.HighCelsius);
            cell.Low.Text = TemperatureText(forecast?.LowCelsius);
        }
    }

    private void UpdateDescription(WeatherSnapshot? snapshot, DateOnly? today, string location, WeatherCurrent? current,
        string status, bool stale)
    {
        var summary = new List<string>();
        if (location.Length > 0) summary.Add(location);
        if (snapshot?.LocationLabel is { Length: > 0 } resolved && !string.Equals(location, resolved, StringComparison.OrdinalIgnoreCase))
            summary.Add(resolved);
        summary.Add(status == Missing ? Text("Condition.Unknown") : status);
        if (current?.IsForecast == true) summary.Add(Text("Forecast"));
        if (snapshot is not null)
        {
            summary.Add(TemperatureText(current?.TemperatureCelsius, unit: true));
            var forecast = snapshot.Days.FirstOrDefault(day => day.Date == today);
            summary.Add(Format("High", TemperatureText(forecast?.HighCelsius, unit: true)));
            summary.Add(Format("Low", TemperatureText(forecast?.LowCelsius, unit: true)));
            if (_size == TileSizePreset.Large && current is not null)
            {
                summary.Add(Format("FeelsLike", TemperatureText(current.FeelsLikeCelsius, unit: true)));
                summary.Add(Format("Humidity", Percent(current.HumidityPercent)));
                summary.Add(Wind(current));
            }
        }
        summary.Add(_member.Provider switch
        {
            WeatherProvider.VisualCrossing => Text("Attribution.VisualCrossing"),
            WeatherProvider.Dwd => Text("Attribution.Dwd"),
            _ => Format("Source", ProviderName),
        });
        if (snapshot?.StationName is { Length: > 0 } station) summary.Add(Format("Station", station));
        if (snapshot is not null) summary.Add(Format("Updated", snapshot.LocalUpdatedAt.ToString("g", _culture)));
        if (stale) summary.Add(Text("Stale"));

        AccessibleName = string.Join(", ", summary);
        AutomationProperties.SetName(this, AccessibleName);
        if (snapshot is not null && today is { } localDay && (_size is TileSizePreset.Wide or TileSizePreset.Large))
        {
            var wide = _size == TileSizePreset.Wide;
            for (var offset = wide ? 1 : 0; offset < (wide ? 4 : 5); offset++)
            {
                var date = localDay.AddDays(offset);
                if (snapshot.Days.FirstOrDefault(day => day.Date == date) is not { } day) continue;
                summary.Add($"{date.ToString("ddd", _culture)} {CompactDate(date)} · {ConditionName(day.Condition)} · {Range(day)} · {Percent(day.PrecipitationProbabilityPercent)}");
            }
        }
        HoverText = string.Join(Environment.NewLine, summary);
        HoverTip.Set(this, HoverText, isTile: true);
    }

    private void UpdateMotion()
    {
        var eligible = _running && _loaded && _weatherLayout?.Visibility == Visibility.Visible && _currentGlyph?.HasMotion == true;
        if (eligible != _motionSubscribed && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && HasMotionPreferenceEvent)
        {
            if (eligible) SystemUi.AnimationsEnabledChanged += OnMotionPreferenceChanged;
            else SystemUi.AnimationsEnabledChanged -= OnMotionPreferenceChanged;
            _motionSubscribed = eligible;
        }
        _currentGlyph?.SetRunning(eligible && ReadMotionPreference());
    }

    private void OnMotionPreferenceChanged(UISettings sender, object args) => DispatcherQueue.TryEnqueue(UpdateMotion);

    private static bool ReadMotionPreference()
    {
        try { return SystemUi.AnimationsEnabled; }
        catch { return false; }
    }

    private string ProviderName => Text($"Provider.{_member.Provider}");

    private string FooterSource => _size == TileSizePreset.Medium ? ProviderName : _member.Provider switch
    {
        WeatherProvider.VisualCrossing => "Visual Crossing Weather",
        WeatherProvider.Dwd => "Deutscher Wetterdienst (DWD)",
        _ => ProviderName,
    };

    private string Unit => _member.TemperatureUnit == WeatherTemperatureUnit.Fahrenheit ? "°F" : "°C";

    private string Wind(WeatherCurrent? current)
    {
        var direction = current?.WindDirectionDegrees is { } bearing && double.IsFinite(bearing)
            ? Text("Direction." + WindDirections[(int)Math.Floor((bearing % 360 + 382.5) % 360 / 45)]) : Missing;
        var speed = current?.WindKilometersPerHour is { } wind && double.IsFinite(wind)
            ? $"{Rounded(wind)} km/h" : Missing;
        return direction == Missing && speed == Missing ? $"{Text("Wind")} {Missing}" : $"{Text("Wind")} {direction} {speed}";
    }

    private string TemperatureText(double? celsius, bool degrees = true, bool unit = false)
    {
        if (celsius is not { } value || !double.IsFinite(value)) return Missing;
        if (_member.TemperatureUnit == WeatherTemperatureUnit.Fahrenheit) value = value * 1.8 + 32;
        return double.IsFinite(value) ? Rounded(value) + (unit ? Unit : degrees ? "°" : string.Empty) : Missing;
    }

    private string Range(WeatherDay? day) => $"{TemperatureText(day?.HighCelsius)} / {TemperatureText(day?.LowCelsius)}";

    private string Percent(double? value) => value is { } number && double.IsFinite(number)
        ? (number / 100).ToString("P0", _culture) : Missing;

    private string Rounded(double value)
    {
        var rounded = Math.Round(value, MidpointRounding.AwayFromZero);
        var digits = Math.Abs(rounded).ToString("0", _culture);
        return rounded < 0 ? "−" + digits : digits;
    }

    private string CompactDate(DateOnly date)
    {
        var order = _culture.DateTimeFormat.MonthDayPattern;
        return date.ToString(order.IndexOf('d') < order.IndexOf('M') ? "d/M" : "M/d", _culture);
    }

    private static string ConditionName(WeatherCondition? condition) => condition is not null and not WeatherCondition.Unknown
        ? Text($"Condition.{condition}") : Missing;

    private static string Text(string key) => ProductStrings.Get("Weather." + key);

    private string Format(string key, string value) => string.Format(_culture, Text(key), value);

    private TextBlock Label(double size, bool secondary = false, bool strong = false,
        TextAlignment align = TextAlignment.Left, string? text = null) => new()
    {
        Text = text ?? string.Empty, FontSize = size, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        IsTextScaleFactorEnabled = false, LineHeight = size + 2, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        Foreground = secondary ? _secondaryInk : _ink, TextAlignment = align, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
    };

    private static void SetText(TextBlock? label, string value)
    {
        if (label is not null) label.Text = value;
    }

    private static Grid Rows(params double?[] heights)
    {
        var grid = new Grid();
        foreach (var height in heights) grid.RowDefinitions.Add(new RowDefinition { Height = Length(height) });
        return grid;
    }

    private static Grid Columns(params double?[] widths)
    {
        var grid = new Grid();
        foreach (var width in widths) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = Length(width) });
        return grid;
    }

    private static GridLength Length(double? value) => value is { } pixels ? new GridLength(pixels) : new GridLength(1, GridUnitType.Star);

    private static void Add(Grid grid, FrameworkElement element, int row = 0, int column = 0)
    {
        SetRow(element, row);
        SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private sealed record ForecastCell(int Offset, TextBlock Date, WeatherGlyph Glyph, TextBlock High, TextBlock Low);
}
