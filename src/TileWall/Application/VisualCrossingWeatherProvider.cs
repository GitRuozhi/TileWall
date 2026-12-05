using System.Text.Json;

namespace TileWall.ApplicationModel;

internal static class VisualCrossingWeatherProvider
{
    private const string Endpoint = "https://weather.visualcrossing.com/VisualCrossingWebServices/rest/services/timeline/";

    internal static async Task<WeatherSnapshot> FetchAsync(HttpClient client, string location, bool includeHourly,
        CancellationToken cancellationToken)
    {
        var sections = includeHourly ? "days,hours,current" : "days,current";
        var hourlyElements = includeHourly ? ",precip,tzoffset" : string.Empty;
        var uri = new Uri(Endpoint + Uri.EscapeDataString(location) +
            $"/today/next4days?unitGroup=metric&include={sections}&contentType=json&lang=en&iconSet=icons2" +
            "&elements=datetime,datetimeEpoch,temp,tempmax,tempmin,feelslike,humidity,windspeed,winddir,precipprob," +
            "icon,conditions,source,sunrise,sunset" + hourlyElements);
        using var response = await WeatherJson.FetchAsync(client, uri, cancellationToken).ConfigureAwait(false);
        var json = response.RootElement;
        var now = DateTimeOffset.UtcNow;
        var zoneId = WeatherJson.Text(json, "timezone") ?? string.Empty;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone)) zoneId = string.Empty;
        var offset = Offset(json);
        var localNow = now.ToOffset(zone?.GetUtcOffset(now) ?? offset ?? TimeSpan.Zero);

        var conditions = WeatherJson.Property(json, "currentConditions");
        var updated = WeatherJson.Epoch(conditions, "datetimeEpoch") ?? now;
        updated = updated.ToOffset(Offset(conditions) ?? zone?.GetUtcOffset(updated) ?? offset ?? TimeSpan.Zero);
        var current = new WeatherCurrent(
            WeatherJson.Number(conditions, "temp", -120, 100),
            Condition(conditions),
            IsForecast: WeatherJson.Text(conditions, "source") is "fcst" or "histfcst",
            FeelsLikeCelsius: WeatherJson.Number(conditions, "feelslike", -150, 100),
            HumidityPercent: WeatherJson.Number(conditions, "humidity", 0, 100),
            WindKilometersPerHour: WeatherJson.Number(conditions, "windspeed", 0, 500),
            WindDirectionDegrees: WeatherJson.Number(conditions, "winddir", 0, 360));

        var days = new List<WeatherDay>();
        var hours = includeHourly ? new List<WeatherHour>() : null;
        if (WeatherJson.Property(json, "days") is { ValueKind: JsonValueKind.Array } forecast)
        {
            foreach (var item in forecast.EnumerateArray())
            {
                if (WeatherJson.Date(item, "datetime") is not { } date) continue;
                days.Add(new WeatherDay(date, Condition(item), WeatherJson.Number(item, "tempmax", -120, 100),
                    WeatherJson.Number(item, "tempmin", -120, 100), WeatherJson.Number(item, "precipprob", 0, 100),
                    WeatherJson.Number(item, "windspeed", 0, 500), WeatherJson.Number(item, "winddir", 0, 360),
                    WeatherJson.Time(item, "sunrise"), WeatherJson.Time(item, "sunset")));
                if (hours is not null && WeatherJson.Property(item, "hours") is { ValueKind: JsonValueKind.Array } hourly)
                    ReadHours(hourly, zone, Offset(item) ?? offset, hours);
            }
        }

        var label = WeatherJson.Text(json, "resolvedAddress") ?? WeatherJson.Text(json, "address") ?? location;
        return new WeatherSnapshot(label, updated, zoneId, current.HasData ? current : null,
            WeatherSnapshot.Upcoming(days, DateOnly.FromDateTime(localNow.DateTime)),
            ReportedLocalTime: zone is null && offset is null && Offset(conditions) is null ? updated.DateTime : null,
            ForecastHours: hours is null ? null : WeatherSnapshot.CollectForecastHours(hours, now));
    }

    private static void ReadHours(JsonElement hourly, TimeZoneInfo? zone, TimeSpan? offset, List<WeatherHour> hours)
    {
        foreach (var item in hourly.EnumerateArray())
        {
            if (WeatherJson.Epoch(item, "datetimeEpoch") is not { } instant ||
                (Offset(item) ?? zone?.GetUtcOffset(instant) ?? offset) is not { } localOffset)
                continue;
            hours.Add(new WeatherHour(instant.ToOffset(localOffset), Condition(item), WeatherJson.Number(item, "temp", -120, 100),
                WeatherJson.Number(item, "precipprob", 0, 100), WeatherJson.Number(item, "feelslike", -150, 100),
                WeatherJson.Number(item, "humidity", 0, 100), WeatherJson.Number(item, "windspeed", 0, 500),
                WeatherJson.Number(item, "winddir", 0, 360), WeatherJson.Number(item, "precip", 0, 1000)));
        }
    }

    private static TimeSpan? Offset(JsonElement item) => WeatherJson.Number(item, "tzoffset", -14, 14) is { } hours
        ? TimeSpan.FromMinutes(Math.Round(hours * 60)) : null;

    private static WeatherCondition Condition(JsonElement item)
    {
        var description = WeatherJson.Text(item, "conditions") ?? string.Empty;
        if (description.Contains("freezing", StringComparison.OrdinalIgnoreCase)) return WeatherCondition.FreezingRain;
        if (description.Contains("sleet", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("rain and snow", StringComparison.OrdinalIgnoreCase)) return WeatherCondition.Sleet;
        if (description.Contains("drizzle", StringComparison.OrdinalIgnoreCase)) return WeatherCondition.Drizzle;
        return WeatherJson.Text(item, "icon") switch
        {
            "clear-day" or "clear-night" => WeatherCondition.Clear,
            "partly-cloudy-day" or "partly-cloudy-night" => WeatherCondition.PartlyCloudy,
            "cloudy" => WeatherCondition.Cloudy,
            "fog" => WeatherCondition.Fog,
            "rain" or "showers-day" or "showers-night" => WeatherCondition.Rain,
            "snow" or "snow-showers-day" or "snow-showers-night" => WeatherCondition.Snow,
            "thunder-rain" or "thunder-showers-day" or "thunder-showers-night" => WeatherCondition.Thunderstorm,
            "wind" => WeatherCondition.Wind,
            _ => WeatherCondition.Unknown,
        };
    }
}
