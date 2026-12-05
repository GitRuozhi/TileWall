using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using TileWall.ApplicationModel;
using TileWall.Core.Wall;
using Windows.UI.ViewManagement;

namespace TileWall.Views;

internal sealed partial class WeatherPagesDialog
{
    private const string Missing = "—";
    private static readonly string[] WindDirections = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];
    private readonly WeatherGlyph.Palette _glyphPalette = new();
    private ListView? _tabList;
    private TextBlock? _tabsCaption;
    private Button? _cityButton;
    private TextBlock? _localTime;
    private ScrollViewer? _reading;
    private ScrollViewer? _hourScroll;
    private (WeatherMember Member, WeatherDisplay? Display, long Minute)? _readingStamp;
    private DateTimeOffset? _selectedHour;
    private bool _rebuildingTabs;

    private Grid BuildDetail()
    {
        _readingStamp = null;
        _selectedHour = null;
        _hourScroll = null;
        _tabList = new ListView { SelectionMode = ListViewSelectionMode.Single };
        _tabsCaption = Caption(T("Tiles"), 14, strong: true);
        AutomationProperties.SetAutomationId(_tabList, "weather-tile-tabs");
        AutomationProperties.SetName(_tabList, _tabsCaption.Text);
        var sidebar = new Grid { RowSpacing = 8 };
        sidebar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        sidebar.RowDefinitions.Add(new() { Height = Star() });
        sidebar.Children.Add(_tabsCaption);
        Place(sidebar, _tabList, row: 1);
        _reading = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        AutomationProperties.SetAutomationId(_reading, "weather-reading");
        _cityButton = new Button { HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 540 };
        _cityButton.Click += (_, _) => ShowMap();
        AutomationProperties.SetAutomationId(_cityButton, "weather-open-map");
        _localTime = Caption(string.Empty, 13, wrap: true);
        var heading = new StackPanel { Spacing = 5, Children = { _cityButton, _localTime } };
        var reader = new Grid { RowSpacing = 10 };
        reader.RowDefinitions.Add(new() { Height = GridLength.Auto });
        reader.RowDefinitions.Add(new() { Height = Star() });
        Place(reader, heading);
        Place(reader, _reading, row: 1);
        var detail = Columns(18, new GridLength(0.27, GridUnitType.Star), new GridLength(0.73, GridUnitType.Star));
        detail.ColumnDefinitions[0].MaxWidth = 208;
        detail.ColumnDefinitions[0].MinWidth = 126;
        Place(detail, sidebar);
        Place(detail, reader, column: 1);
        detail.Loaded += (_, _) => RefreshGlyphPalette(detail.ActualTheme);
        detail.ActualThemeChanged += (_, _) => RefreshGlyphPalette(detail.ActualTheme);

        RefreshTabLabels();
        _tabList.SelectionChanged += (_, _) =>
        {
            if (_rebuildingTabs || _tabList.SelectedItem is not ListViewItem { Tag: string id } || id == _activeId) return;
            _activeId = id;
            _selectedHour = null;
            _hourScroll = null;
            _reading.ChangeView(null, 0, null, disableAnimation: true);
            _demandChanged();
            RefreshReading();
        };
        return detail;
    }

    private void RefreshTabLabels()
    {
        if (_tabList is null || _tabsCaption is null) return;
        _tabsCaption.Text = T("Tiles");
        AutomationProperties.SetName(_tabList, _tabsCaption.Text);
        var members = _tabs.Select(tab => (_findMember(tab.Member.Id), tab.GroupTitle))
            .Where(tab => tab.Item1 is not null).Select(tab => (Member: tab.Item1!, tab.GroupTitle)).ToArray();
        var counts = members.GroupBy(tab => (CityName(tab.Member), tab.Member.Provider))
            .ToDictionary(group => group.Key, group => group.Count());
        var numbers = new Dictionary<(string, WeatherProvider), int>();
        _rebuildingTabs = true;
        try
        {
            _tabList.Items.Clear();
            foreach (var (member, group) in members)
            {
                var city = CityName(member);
                var provider = ProviderName(member);
                var key = (city, member.Provider);
                var subtitle = provider;
                if (counts[key] > 1)
                {
                    int index = numbers[key] = numbers.GetValueOrDefault(key) + 1;
                    subtitle = string.IsNullOrWhiteSpace(group)
                        ? $"{provider} · #{index}" : $"{provider} · {group} · #{index}";
                }
                var row = new StackPanel { Spacing = 2, Children = { Caption(city, strong: true), Caption(subtitle, 12) } };
                var item = new ListViewItem { Content = row, Tag = member.Id, Padding = new Thickness(10, 7, 8, 7) };
                AutomationProperties.SetName(item, $"{city} · {subtitle}");
                AutomationProperties.SetAutomationId(item, "weather-tab-" + member.Id);
                ActionIcon.SetTip(item, $"{city} · {subtitle}");
                _tabList.Items.Add(item);
                if (member.Id == _activeId) _tabList.SelectedItem = item;
            }
        }
        finally { _rebuildingTabs = false; }
    }

    internal void RefreshReading()
    {
        if (_reading is null || _localTime is null || _cityButton is null || DetailMember is not { } member) return;
        var now = DateTimeOffset.UtcNow;
        var display = _displayFor(member);
        var snapshot = display?.Snapshot;
        _localTime.Text = snapshot is null ? string.Empty : Format("LocalTime", snapshot.LocalDateTimeAt(now).ToString("g", Culture));
        _localTime.Visibility = snapshot is null ? Visibility.Collapsed : Visibility.Visible;
        var stamp = (member, display, now.UtcTicks / TimeSpan.TicksPerMinute);
        if (_readingStamp == stamp) return;
        if (_readingStamp?.Member != member)
        {
            ActionIcon.Set(_cityButton, CityName(member), "\uE707");
            var label = Format("ChooseCityFor", CityName(member));
            ActionIcon.SetTip(_cityButton, label);
            AutomationProperties.SetName(_cityButton, label);
        }
        _readingStamp = stamp;
        var restoredHours = _hourScroll?.HorizontalOffset ?? 0;
        _hourScroll = null;
        _reading.Content = BuildReading(member, display, now, restoredHours);
    }

    private StackPanel BuildReading(WeatherMember member, WeatherDisplay? display, DateTimeOffset now, double horizontalOffset)
    {
        var content = new StackPanel { Spacing = 17, Margin = new Thickness(0, 0, 10, 4) };
        var snapshot = display?.Snapshot;
        if (member.LocationKey is null)
        {
            content.Children.Add(Caption(T("ChooseCityHint"), wrap: true));
            return content;
        }

        if (display is { IsLoading: true })
            content.Children.Add(Caption(T("Pending"), wrap: true));
        if (snapshot is null && display is not { IsLoading: true })
            content.Children.Add(Caption(T("Unavailable"), wrap: true));
        if (display is { IsStale: true })
            content.Children.Add(Caption(T("ShowingCache"), wrap: true));

        content.Children.Add(BuildCurrent(member, snapshot, now));
        content.Children.Add(BuildHours(member, snapshot, now, horizontalOffset));
        content.Children.Add(BuildDays(member, snapshot, now));
        return content;
    }

    private FrameworkElement BuildCurrent(WeatherMember member, WeatherSnapshot? snapshot, DateTimeOffset now)
    {
        var values = snapshot?.CurrentAt(now);
        var today = snapshot?.LocalDateAt(now);
        var day = snapshot?.Days.FirstOrDefault(item => item.Date == today);
        var current = new StackPanel { Spacing = 7 };
        var summary = Columns(14, GridLength.Auto, Star());
        Place(summary, Glyph(values?.Condition, 64));
        var description = ConditionName(values?.Condition);
        var name = values?.IsForecast == true ? $"{description} · {T("Forecast")}" : description;
        Place(summary, new StackPanel
        {
            Children = { Caption(Temperature(member, values?.TemperatureCelsius, withUnit: true), 43, strong: true),
                Caption(name, 15, wrap: true) },
        }, column: 1);
        var readings = new StackPanel
        {
            Spacing = 5, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                Caption($"{Format("High", Temperature(member, day?.HighCelsius))}   {Format("Low", Temperature(member, day?.LowCelsius))}", wrap: true),
                Caption($"{Format("FeelsLike", Temperature(member, values?.FeelsLikeCelsius))}   ·   {Format("Humidity", Percent(values?.HumidityPercent))}", wrap: true),
                Caption($"{T("Wind")}   {Wind(values?.WindDirectionDegrees, values?.WindKilometersPerHour)}", wrap: true),
            },
        };
        var hero = Columns(20, GridLength.Auto, Star());
        Place(hero, summary);
        Place(hero, readings, column: 1);
        current.Children.Add(hero);

        if (member.Provider == WeatherProvider.VisualCrossing)
        {
            current.Children.Add(new HyperlinkButton
            {
                Content = Caption(T("Attribution.VisualCrossing"), 12, wrap: true),
                NavigateUri = new Uri("https://www.visualcrossing.com/"), Padding = new Thickness(0),
            });
        }
        else
            current.Children.Add(Caption(Format("Source", member.Provider == WeatherProvider.Dwd
                ? T("Attribution.Dwd") : ProviderName(member)), 12, wrap: true));
        if (snapshot is not null)
            current.Children.Add(Caption(Format("Updated", snapshot.LocalUpdatedAt.ToString("g", Culture)), 12, wrap: true));
        if (snapshot?.StationName is { Length: > 0 } station)
            current.Children.Add(Caption(Format("Station", station), 12, wrap: true));
        return current;
    }

    private FrameworkElement BuildHours(WeatherMember member, WeatherSnapshot? snapshot, DateTimeOffset now, double horizontalOffset)
    {
        var section = Section("Next24Hours");
        var samples = snapshot?.ForecastHoursAt(now) ?? [];
        if (samples.Length < 24)
            section.Children.Add(Caption(Format("HourCoverage", samples.Length), 13, wrap: true));
        var offset = snapshot?.LocalOffsetAt(now);
        if (offset is null && samples.Length == 0) return section;

        const long step = TimeSpan.TicksPerHour;
        var phase = samples.Length > 0 ? samples.GroupBy(hour => hour.Time.UtcTicks % step)
            .MaxBy(group => group.Count())!.Key : (step - offset!.Value.Ticks % step) % step;
        var first = ((now.UtcTicks - phase) / step + 1) * step + phase;
        var rows = new WeatherHour?[24];
        foreach (var sample in samples)
        {
            var slot = (int)Math.Round((sample.Time.UtcTicks - first) / (double)step);
            // Irregular provider entries still appear at their reported time when the corresponding slot is vacant.
            if (slot == -1) slot = 0;
            if (slot == rows.Length) slot = rows.Length - 1;
            if (slot >= 0 && slot < rows.Length && (rows[slot] is null || sample.Time.UtcTicks == first + slot * step))
                rows[slot] = sample;
        }

        var cells = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var selectedDetails = Caption(string.Empty, 13, wrap: true);
        DateOnly? lastDay = null;
        for (var index = 0; index < rows.Length; index++)
        {
            var hour = rows[index];
            var instant = new DateTimeOffset(first + index * step, TimeSpan.Zero);
            var time = hour?.Time ?? instant.ToOffset(snapshot?.LocalOffsetAt(instant) ?? offset ?? samples[0].Time.Offset);
            var date = DateOnly.FromDateTime(time.DateTime);
            var dateLabel = lastDay != date ? time.ToString("d", Culture) : string.Empty;
            lastDay = date;
            var values = new StackPanel
            {
                Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = dateLabel, FontSize = 11, Height = 14 },
                    Caption(time.ToString("t", Culture), 13, strong: true), Glyph(hour?.Condition, 29),
                    Caption(Temperature(member, hour?.TemperatureCelsius), 19, strong: true),
                    Caption(Percent(hour?.PrecipitationProbabilityPercent), 12),
                },
            };
            foreach (var text in values.Children.OfType<TextBlock>()) text.TextAlignment = TextAlignment.Center;
            var cell = new Button { Content = values, Width = 103, Padding = new Thickness(4, 7, 4, 7) };
            var detailText = HourDetails(member, hour, time);
            AutomationProperties.SetName(cell, detailText);
            AutomationProperties.SetAutomationId(cell, $"weather-hour-{index}");
            ActionIcon.SetTip(cell, detailText);
            cell.Click += (_, _) =>
            {
                _selectedHour = time;
                selectedDetails.Text = detailText;
            };
            if (_selectedHour == time || _selectedHour is null && index == 0)
                selectedDetails.Text = detailText;
            cells.Children.Add(cell);
        }
        if (selectedDetails.Text.Length == 0 && cells.Children[0] is Button firstCell)
            selectedDetails.Text = AutomationProperties.GetName(firstCell);

        var scroll = new ScrollViewer
        {
            Content = cells, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        if (horizontalOffset > 0)
            scroll.Loaded += (_, _) => scroll.ChangeView(horizontalOffset, null, null, disableAnimation: true);
        _hourScroll = scroll;
        AutomationProperties.SetAutomationId(scroll, "weather-hourly-forecast");
        AutomationProperties.SetLiveSetting(selectedDetails, AutomationLiveSetting.Polite);
        section.Children.Add(scroll);
        section.Children.Add(selectedDetails);
        return section;
    }

    private string HourDetails(WeatherMember member, WeatherHour? hour, DateTimeOffset time)
    {
        var leading = $"{time.ToString("g", Culture)}  UTC{time:zzz}   ·   {ConditionName(hour?.Condition)}   ·   {Temperature(member, hour?.TemperatureCelsius)}   ·   {T("Precipitation")} {Percent(hour?.PrecipitationProbabilityPercent)}";
        if (hour is null) return leading;
        var extra = new List<string>();
        if (hour.FeelsLikeCelsius is not null) extra.Add(Format("FeelsLike", Temperature(member, hour.FeelsLikeCelsius)));
        if (hour.HumidityPercent is not null) extra.Add(Format("Humidity", Percent(hour.HumidityPercent)));
        if (hour.WindDirectionDegrees is not null || hour.WindKilometersPerHour is not null)
            extra.Add($"{T("Wind")} {Wind(hour.WindDirectionDegrees, hour.WindKilometersPerHour)}");
        if (hour.PrecipitationMillimeters is { } amount)
            extra.Add(Format("PrecipitationAmount", amount.ToString("0.#", Culture)));
        return extra.Count == 0 ? leading : leading + "\n" + string.Join("   ·   ", extra);
    }

    private FrameworkElement BuildDays(WeatherMember member, WeatherSnapshot? snapshot, DateTimeOffset now)
    {
        var section = Section("FiveDayForecast");
        if (snapshot is null)
        {
            section.Children.Add(Caption(Missing));
            return section;
        }

        var today = snapshot.LocalDateAt(now);
        var days = WeatherSnapshot.Upcoming(snapshot.Days, today).ToDictionary(day => day.Date);
        var headers = DailyColumns();
        Place(headers, Caption(T("HighLow"), 12), column: 3);
        Place(headers, Caption(T("Precipitation"), 12), column: 4);
        section.Children.Add(headers);
        for (var index = 0; index < 5; index++)
        {
            var date = today.AddDays(index);
            var day = days.GetValueOrDefault(date);
            var row = DailyColumns();
            var dayLabel = index switch { 0 => T("Today"), 1 => T("Tomorrow"), _ => date.ToString("ddd", Culture) };
            Place(row, new StackPanel { Children = { Caption(dayLabel), Caption(date.ToString("d", Culture), 11) } });
            Place(row, Glyph(day?.Condition, 25), column: 1);
            Place(row, Caption(ConditionName(day?.Condition), 13), column: 2);
            Place(row, Caption($"{Temperature(member, day?.HighCelsius)} / {Temperature(member, day?.LowCelsius)}", strong: true), column: 3);
            var precipitation = Caption(Percent(day?.PrecipitationProbabilityPercent), 13);
            ActionIcon.SetTip(precipitation, T("Precipitation"));
            AutomationProperties.SetName(precipitation, $"{T("Precipitation")} {precipitation.Text}");
            Place(row, precipitation, column: 4);
            section.Children.Add(row);
            var extra = new List<string>();
            if (day?.WindDirectionDegrees is not null || day?.WindKilometersPerHour is not null)
                extra.Add($"{T("Wind")} {Wind(day.WindDirectionDegrees, day.WindKilometersPerHour)}");
            if (day?.Sunrise is { } sunrise) extra.Add(Format("Sunrise", sunrise.ToString("t", Culture)));
            if (day?.Sunset is { } sunset) extra.Add(Format("Sunset", sunset.ToString("t", Culture)));
            if (extra.Count > 0)
            {
                var supplement = Caption(string.Join("   ·   ", extra), 12, wrap: true);
                supplement.Margin = new Thickness(87, 0, 0, 5);
                section.Children.Add(supplement);
            }
        }
        return section;
    }

    private static Grid DailyColumns() => Columns(8, Pixels(79), Pixels(28), Star(), Pixels(98), Pixels(65));

    private static StackPanel Section(string key)
    {
        var header = Caption(T(key), 18, strong: true);
        AutomationProperties.SetHeadingLevel(header, AutomationHeadingLevel.Level2);
        return new StackPanel { Spacing = 7, Children = { header } };
    }

    private WeatherGlyph Glyph(WeatherCondition? condition, double size)
    {
        var glyph = new WeatherGlyph(size, _glyphPalette);
        AutomationProperties.SetAccessibilityView(glyph, AccessibilityView.Raw);
        glyph.SetCondition(condition ?? WeatherCondition.Unknown);
        return glyph;
    }

    private void RefreshGlyphPalette(ElementTheme theme)
    {
        var high = new AccessibilitySettings().HighContrast;
        bool dark = theme == ElementTheme.Dark;
        var foreground = high ? new UISettings().GetColorValue(UIColorType.Foreground) : dark ? Colors.White : Colors.Black;
        _glyphPalette.Apply(foreground, dark, high);
    }

    private static string Percent(double? value) => value is { } number ? (number / 100).ToString("P0", Culture) : Missing;

    private static string ConditionName(WeatherCondition? condition) => condition is null or WeatherCondition.Unknown
        ? Missing : T($"Condition.{condition}");

    private static string Temperature(WeatherMember member, double? celsius, bool withUnit = false)
    {
        if (celsius is not { } value) return Missing;
        bool fahrenheit = member.TemperatureUnit == WeatherTemperatureUnit.Fahrenheit;
        if (fahrenheit) value = value * 1.8 + 32;
        var number = Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", Culture);
        return number + (withUnit ? fahrenheit ? "°F" : "°C" : "°");
    }

    private static string Wind(double? degrees, double? kmh)
    {
        var direction = degrees is { } bearing
            ? T("Direction." + WindDirections[(int)Math.Floor((bearing % 360 + 382.5) % 360 / 45)]) : string.Empty;
        var speed = kmh is { } wind ? $"{wind.ToString("0", Culture)} km/h" : string.Empty;
        return (direction, speed) switch
        {
            ("", "") => Missing,
            ("", _) => speed,
            (_, "") => direction,
            _ => $"{direction} {speed}",
        };
    }
}
