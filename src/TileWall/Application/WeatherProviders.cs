using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using TileWall.Core.Wall;

namespace TileWall.ApplicationModel;

internal enum WeatherCondition
{
    Unknown,
    Clear,
    PartlyCloudy,
    Cloudy,
    Fog,
    Drizzle,
    Rain,
    FreezingRain,
    Sleet,
    Snow,
    Thunderstorm,
    Wind,
}

internal sealed record WeatherCurrent(
    double? TemperatureCelsius,
    WeatherCondition Condition,
    bool IsForecast,
    double? FeelsLikeCelsius = null,
    double? HumidityPercent = null,
    double? WindKilometersPerHour = null,
    double? WindDirectionDegrees = null)
{
    [JsonIgnore]
    internal bool HasData => TemperatureCelsius.HasValue || Condition != WeatherCondition.Unknown ||
        FeelsLikeCelsius.HasValue || HumidityPercent.HasValue ||
        WindKilometersPerHour.HasValue || WindDirectionDegrees.HasValue;
}

internal sealed record WeatherDay(
    DateOnly Date,
    WeatherCondition Condition,
    double? HighCelsius,
    double? LowCelsius,
    double? PrecipitationProbabilityPercent,
    double? WindKilometersPerHour = null,
    double? WindDirectionDegrees = null,
    TimeOnly? Sunrise = null,
    TimeOnly? Sunset = null)
{
    [JsonIgnore]
    internal bool HasData => Condition != WeatherCondition.Unknown || HighCelsius.HasValue ||
        LowCelsius.HasValue || PrecipitationProbabilityPercent.HasValue || WindKilometersPerHour.HasValue ||
        WindDirectionDegrees.HasValue || Sunrise.HasValue || Sunset.HasValue;
}

internal sealed record WeatherModelHour(DateTimeOffset Time, WeatherCurrent Conditions);

internal sealed record WeatherHour(
    DateTimeOffset Time,
    WeatherCondition Condition,
    double? TemperatureCelsius,
    double? PrecipitationProbabilityPercent,
    double? FeelsLikeCelsius = null,
    double? HumidityPercent = null,
    double? WindKilometersPerHour = null,
    double? WindDirectionDegrees = null,
    double? PrecipitationMillimeters = null)
{
    [JsonIgnore]
    internal bool HasData => Condition != WeatherCondition.Unknown || TemperatureCelsius.HasValue ||
        PrecipitationProbabilityPercent.HasValue || FeelsLikeCelsius.HasValue || HumidityPercent.HasValue ||
        WindKilometersPerHour.HasValue || WindDirectionDegrees.HasValue || PrecipitationMillimeters.HasValue;
}

internal sealed record WeatherSnapshot(
    string LocationLabel,
    DateTimeOffset UpdatedAt,
    string TimeZoneId,
    WeatherCurrent? Current,
    IReadOnlyList<WeatherDay> Days,
    string? StationName = null,
    DateTime? ReportedLocalTime = null,
    IReadOnlyList<WeatherModelHour>? ModelHours = null,
    IReadOnlyList<WeatherHour>? ForecastHours = null)
{
    // Retain a few extra hours where supplied to cover the interval between refreshes.
    internal const int MaximumForecastHours = 27;

    [JsonIgnore]
    internal DateTime LocalUpdatedAt => ReportedLocalTime ?? UpdatedAt.DateTime;

    internal DateOnly LocalDateAt(DateTimeOffset now) => DateOnly.FromDateTime(LocalDateTimeAt(now));

    internal DateTime LocalDateTimeAt(DateTimeOffset now)
    {
        if (LocalOffsetAt(now) is { } offset) return now.ToOffset(offset).DateTime;

        var localTime = LocalUpdatedAt;
        var elapsed = now > UpdatedAt ? now - UpdatedAt : TimeSpan.Zero;
        return elapsed <= DateTime.MaxValue - localTime ? localTime + elapsed : DateTime.MaxValue;
    }

    internal TimeSpan? LocalOffsetAt(DateTimeOffset now)
    {
        if (!string.IsNullOrEmpty(TimeZoneId) && TimeZoneInfo.TryFindSystemTimeZoneById(TimeZoneId, out var zone))
            return zone.GetUtcOffset(now);
        return ReportedLocalTime.HasValue ? null : UpdatedAt.Offset;
    }

    internal WeatherCurrent? CurrentAt(DateTimeOffset now)
    {
        if (ModelHours is null) return Current;
        var closest = ModelHours.MinBy(hour => Math.Abs((hour.Time - now).Ticks));
        return closest is { } sample && Math.Abs((sample.Time - now).TotalMinutes) < 60
            ? sample.Conditions : null;
    }

    internal static WeatherDay[] Upcoming(IEnumerable<WeatherDay> days, DateOnly today) =>
        days.Where(day => day.Date >= today && day.HasData).DistinctBy(day => day.Date)
            .OrderBy(day => day.Date).Take(5).ToArray();

    internal WeatherHour[] ForecastHoursAt(DateTimeOffset now) =>
        ForecastHours is null ? [] : UpcomingHours(ForecastHours, now, 24);

    internal static WeatherHour[] CollectForecastHours(IEnumerable<WeatherHour> hours, DateTimeOffset now) =>
        UpcomingHours(hours, now, MaximumForecastHours);

    private static WeatherHour[] UpcomingHours(IEnumerable<WeatherHour> hours, DateTimeOffset now, int count)
    {
        var cutoff = now.AddHours(count);
        return hours.Where(hour => hour.Time > now && hour.Time <= cutoff && hour.HasData)
            .DistinctBy(hour => hour.Time).OrderBy(hour => hour.Time).Take(count).ToArray();
    }
}

internal sealed class WeatherProviders : IDisposable
{
    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    })
    {
        MaxResponseContentBufferSize = 512 * 1024,
    };

    internal async Task<WeatherSnapshot> FetchAsync(WeatherProvider provider, string locationKey, bool includeHourly,
        CancellationToken cancellationToken)
    {
        if (!WeatherLocations.TryResolve(provider, locationKey, out var location))
            throw new ArgumentException("An explicit weather location is required.", nameof(locationKey));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        WeatherSnapshot snapshot = provider switch
        {
            WeatherProvider.VisualCrossing => await VisualCrossingWeatherProvider.FetchAsync(_client, location.Key, includeHourly,
                timeout.Token).ConfigureAwait(false),
            WeatherProvider.UApiPro => await UApiProWeatherProvider.FetchAsync(_client, location.Key, includeHourly,
                timeout.Token).ConfigureAwait(false),
            WeatherProvider.Dwd => await DwdWeatherProvider.FetchAsync(_client, location.Key, timeout.Token).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(provider)),
        };
        timeout.Token.ThrowIfCancellationRequested();
        if (snapshot.Current is null && snapshot.ModelHours is not { Count: > 0 } && snapshot.Days.Count == 0 &&
            snapshot.ForecastHours is not { Count: > 0 })
            throw new InvalidDataException("The weather provider returned no usable data.");
        return snapshot;
    }

    public void Dispose() => _client.Dispose();
}

internal static class WeatherJson
{
    private static readonly string[] ClockFormats = ["HH:mm:ss", "HH:mm"];

    internal static async Task<JsonDocument> FetchAsync(HttpClient client, Uri uri, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal static JsonElement Property(JsonElement json, string property) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(property, out var value) ? value : default;

    internal static string? Text(JsonElement json, string property)
    {
        var value = Property(json, property);
        if (value.ValueKind != JsonValueKind.String || value.GetString()?.Trim() is not { Length: > 0 and <= 256 } text ||
            text.Any(char.IsControl))
            return null;
        return text;
    }

    internal static double? Number(JsonElement json, string property, double min, double max)
    {
        var value = Property(json, property);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ||
            value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out number))
            return number >= min && number <= max ? number : null;
        return null;
    }

    internal static DateOnly? Date(JsonElement json, string property) =>
        DateOnly.TryParseExact(Text(json, property), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    internal static TimeOnly? Time(JsonElement json, string property)
    {
        var text = Text(json, property);
        if (TimeOnly.TryParseExact(text, ClockFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return time;
        return DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var datedTime) ? TimeOnly.FromDateTime(datedTime) : null;
    }

    internal static DateTimeOffset? Epoch(JsonElement json, string property) =>
        Number(json, property, 946684800, 4102444799) is { } epoch && epoch == Math.Truncate(epoch)
            ? DateTimeOffset.FromUnixTimeSeconds((long)epoch) : null;
}
