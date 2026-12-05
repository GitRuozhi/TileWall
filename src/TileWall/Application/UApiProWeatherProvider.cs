using System.Globalization;
using System.Text.Json;

namespace TileWall.ApplicationModel;

internal static class UApiProWeatherProvider
{
    private const string Endpoint = "https://uapis.cn/api/v1/misc/weather";
    private static readonly string[] LocalTimeFormats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm"];

    internal static async Task<WeatherSnapshot> FetchAsync(HttpClient client, string location, bool includeHourly,
        CancellationToken cancellationToken)
    {
        var parameter = WeatherLocations.IsAdministrativeCode(location) ? "adcode" : "city";
        var hourlyParameter = includeHourly ? "&hourly=true" : string.Empty;
        var uri = new Uri($"{Endpoint}?{parameter}={Uri.EscapeDataString(location)}&lang=zh&extended=true&forecast=true{hourlyParameter}");
        using var response = await WeatherJson.FetchAsync(client, uri, cancellationToken).ConfigureAwait(false);
        var json = response.RootElement;
        var now = DateTimeOffset.UtcNow;
        var city = WeatherJson.Text(json, "city");
        var province = WeatherJson.Text(json, "province");
        var district = WeatherJson.Text(json, "district");
        var label = string.Join(" · ", new[] { province, city, district }.OfType<string>().Distinct(StringComparer.Ordinal));

        var report = WeatherJson.Text(json, "report_time");
        var explicitReport = OffsetTime(report);
        var localReport = explicitReport is null ? LocalTime(report) : null;
        var zoneId = WeatherJson.Text(json, "timezone") ?? string.Empty;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone))
        {
            zoneId = KnownZone(location, WeatherJson.Text(json, "adcode"));
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out zone)) zoneId = string.Empty;
        }
        var clock = ResolveClock(now, localReport, zone, explicitReport);
        var today = DateOnly.FromDateTime(clock.LocalNow);

        var current = Current(json);
        var (todayHigh, todayLow) = TemperatureRange(json);
        var days = new List<WeatherDay>();
        if (WeatherJson.Property(json, "forecast") is { ValueKind: JsonValueKind.Array } forecast)
        {
            foreach (var item in forecast.EnumerateArray())
            {
                if (WeatherJson.Date(item, "date") is not { } date) continue;
                var (high, low) = TemperatureRange(item);
                if (date == today)
                {
                    high ??= todayHigh;
                    low ??= todayLow;
                    if (high < low) (high, low) = (null, null);
                }

                var condition = TextCondition(WeatherJson.Text(item, "weather_day"));
                if (condition == WeatherCondition.Unknown)
                    condition = TextCondition(WeatherJson.Text(item, "weather_night"));
                days.Add(new WeatherDay(date, condition, high, low, WeatherJson.Number(item, "pop", 0, 100),
                    WeatherJson.Number(item, "wind_speed_day", 0, 500), WindDirection(item, "wind_dir_day"),
                    WeatherJson.Time(item, "sunrise"), WeatherJson.Time(item, "sunset")));
            }
        }
        if (!days.Any(day => day.Date == today && day.HasData))
            days.Add(new WeatherDay(today, WeatherCondition.Unknown, todayHigh, todayLow, null));

        return new WeatherSnapshot(label.Length == 0 ? location : label, clock.UpdatedAt, zoneId,
            current.HasData ? current : null, WeatherSnapshot.Upcoming(days, today),
            ReportedLocalTime: clock.UnzonedReport,
            ForecastHours: includeHourly ? ReadHours(json, zone, now) : null);
    }

    private static WeatherHour[] ReadHours(JsonElement json, TimeZoneInfo? zone, DateTimeOffset now)
    {
        if (WeatherJson.Property(json, "hourly_forecast") is not { ValueKind: JsonValueKind.Array } hourly ||
            hourly.GetArrayLength() > 48)
            return [];

        var rows = hourly.EnumerateArray().Select(item =>
        {
            var text = WeatherJson.Text(item, "time");
            var instant = OffsetTime(text);
            return (Item: item, Instant: instant, Local: instant is null ? LocalTime(text) : null);
        }).ToArray();
        var hours = new List<WeatherHour>(rows.Length);
        foreach (var (item, instant, local) in rows)
        {
            var time = instant;
            if (instant is { } absolute && zone is not null) time = TimeZoneInfo.ConvertTime(absolute, zone);
            if (time is null && local is { } localTime && zone is not null && !zone.IsInvalidTime(localTime))
            {
                if (zone.IsAmbiguousTime(localTime))
                {
                    // Two repetitions in the source's chronological series identify the two offset periods.
                    if (rows.Count(row => row.Local == localTime) != 2) continue;
                    var offsets = zone.GetAmbiguousTimeOffsets(localTime);
                    var first = !hours.Any(hour => hour.Time.DateTime == localTime);
                    time = new DateTimeOffset(localTime, first ? offsets.Max() : offsets.Min());
                }
                else time = new DateTimeOffset(localTime, zone.GetUtcOffset(localTime));
            }

            if (time is not { Year: >= 2000 and <= 2099 } forecastTime) continue;
            hours.Add(new WeatherHour(forecastTime, Condition(item), Temperature(item, "temperature"),
                WeatherJson.Number(item, "pop", 0, 100), WeatherJson.Number(item, "feels_like", -150, 100),
                WeatherJson.Number(item, "humidity", 0, 100), WeatherJson.Number(item, "wind_speed", 0, 500),
                WindDirection(item, "wind_direction"), WeatherJson.Number(item, "precip", 0, 1000)));
        }

        return WeatherSnapshot.CollectForecastHours(hours, now);
    }

    private static WeatherCurrent Current(JsonElement data) =>
        new(Temperature(data, "temperature"), Condition(data), IsForecast: false,
            FeelsLikeCelsius: WeatherJson.Number(data, "feels_like", -150, 100),
            HumidityPercent: WeatherJson.Number(data, "humidity", 0, 100),
            WindKilometersPerHour: WeatherJson.Number(data, "wind_speed", 0, 500),
            WindDirectionDegrees: WindDirection(data, "wind_direction"));

    private static WeatherCondition Condition(JsonElement data)
    {
        var condition = IconCondition(WeatherJson.Text(data, "weather_icon"));
        if (condition == WeatherCondition.Unknown)
            condition = IconCondition(WeatherJson.Text(data, "weather_code") ??
                WeatherJson.Number(data, "weather_code", 100, 999)?.ToString(CultureInfo.InvariantCulture));
        return condition == WeatherCondition.Unknown ? TextCondition(WeatherJson.Text(data, "weather")) : condition;
    }

    private static string KnownZone(string location, string? adcode)
    {
        if (DwdWeatherStations.Find(location) is { } station) return station.TimeZoneId;
        var code = adcode ?? location;
        if (!WeatherLocations.IsAdministrativeCode(code)) return string.Empty;
        if (code.StartsWith("71", StringComparison.Ordinal)) return "Asia/Taipei";
        if (code.StartsWith("81", StringComparison.Ordinal)) return "Asia/Hong_Kong";
        if (code.StartsWith("82", StringComparison.Ordinal)) return "Asia/Macau";
        return code.AsSpan(0, 2).SequenceCompareTo("11") >= 0 && code.AsSpan(0, 2).SequenceCompareTo("65") <= 0
            ? "Asia/Shanghai" : string.Empty;
    }

    private static (DateTime LocalNow, DateTimeOffset UpdatedAt, DateTime? UnzonedReport) ResolveClock(
        DateTimeOffset now, DateTime? localReport, TimeZoneInfo? zone, DateTimeOffset? explicitReport)
    {
        if (zone is not null)
        {
            var localNow = TimeZoneInfo.ConvertTime(now, zone);
            var updated = localNow;
            if (explicitReport is { } absolute) updated = TimeZoneInfo.ConvertTime(absolute, zone);
            else if (localReport is { } report && !zone.IsInvalidTime(report))
                updated = new DateTimeOffset(report, zone.GetUtcOffset(report));
            return (localNow.DateTime, updated, null);
        }
        if (explicitReport is { } timestamp)
            return (now.ToOffset(timestamp.Offset).DateTime, timestamp, null);

        var unzonedLocalTime = localReport ?? now.DateTime;
        return (unzonedLocalTime, now, unzonedLocalTime);
    }

    private static DateTimeOffset? OffsetTime(string? time) =>
        time is { Length: > 10 } && (time.EndsWith('Z') || time.AsSpan(10).IndexOfAny('+', '-') >= 0) &&
        DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var timestamp)
            ? timestamp : null;

    private static DateTime? LocalTime(string? time) =>
        DateTime.TryParseExact(time, LocalTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
            ? timestamp : null;

    private static double? Temperature(JsonElement item, string property) => WeatherJson.Number(item, property, -120, 100);

    private static (double? High, double? Low) TemperatureRange(JsonElement data)
    {
        var high = Temperature(data, "temp_max");
        var low = Temperature(data, "temp_min");
        return high < low ? (null, null) : (high, low);
    }

    private static double? WindDirection(JsonElement item, string property) =>
        WeatherJson.Number(item, property, 0, 360) ??
        (WeatherJson.Text(item, property)?.Replace("风", "", StringComparison.Ordinal) switch
        {
            "北" or "N" => 0,
            "北东北" or "北北东" or "NNE" => 22.5,
            "东北" or "NE" => 45,
            "东东北" or "ENE" => 67.5,
            "东" or "E" => 90,
            "东东南" or "ESE" => 112.5,
            "东南" or "SE" => 135,
            "南东南" or "南南东" or "SSE" => 157.5,
            "南" or "S" => 180,
            "南西南" or "南南西" or "SSW" => 202.5,
            "西南" or "SW" => 225,
            "西西南" or "WSW" => 247.5,
            "西" or "W" => 270,
            "西西北" or "WNW" => 292.5,
            "西北" or "NW" => 315,
            "北西北" or "北北西" or "NNW" => 337.5,
            _ => null,
        });

    private static WeatherCondition IconCondition(string? icon) => icon switch
    {
        "100" or "150" => WeatherCondition.Clear,
        "101" or "102" or "103" or "151" or "152" or "153" => WeatherCondition.PartlyCloudy,
        "104" => WeatherCondition.Cloudy,
        "200" or "201" or "202" or "203" or "204" or "205" or "206" or "207" or "208" or "209" or "210" or "211"
            or "212" or "213" => WeatherCondition.Wind,
        "302" or "303" or "304" => WeatherCondition.Thunderstorm,
        "313" => WeatherCondition.FreezingRain,
        "309" => WeatherCondition.Drizzle,
        "300" or "301" or "305" or "306" or "307" or "308" or "310" or "311" or "312" or "314" or "315" or "316"
            or "317" or "318" or "350" or "351" or "399" => WeatherCondition.Rain,
        "404" or "405" or "406" or "456" => WeatherCondition.Sleet,
        "400" or "401" or "402" or "403" or "407" or "408" or "409" or "410" or "457" or "499" => WeatherCondition.Snow,
        "500" or "501" or "502" or "509" or "510" or "511" or "512" or "513" or "514" or "515" => WeatherCondition.Fog,
        _ => WeatherCondition.Unknown,
    };

    private static WeatherCondition TextCondition(string? value)
    {
        if (value is null) return WeatherCondition.Unknown;
        if (value.Contains('雷')) return WeatherCondition.Thunderstorm;
        if (value.Contains("冻雨", StringComparison.Ordinal) || value.Contains("凍雨", StringComparison.Ordinal))
            return WeatherCondition.FreezingRain;
        if (value.Contains("雨夹雪", StringComparison.Ordinal) || value.Contains("雨夾雪", StringComparison.Ordinal))
            return WeatherCondition.Sleet;
        if (value.Contains('雪')) return WeatherCondition.Snow;
        if (value.Contains("毛毛雨", StringComparison.Ordinal) || value.Contains("细雨", StringComparison.Ordinal))
            return WeatherCondition.Drizzle;
        if (value.Contains('雨')) return WeatherCondition.Rain;
        if (value.Contains('雾') || value.Contains('霾')) return WeatherCondition.Fog;
        if (value.Contains('阴')) return WeatherCondition.Cloudy;
        if (value.Contains("多云", StringComparison.Ordinal)) return WeatherCondition.PartlyCloudy;
        if (value.Contains('晴')) return WeatherCondition.Clear;
        return value.Contains('风') ? WeatherCondition.Wind : WeatherCondition.Unknown;
    }
}
