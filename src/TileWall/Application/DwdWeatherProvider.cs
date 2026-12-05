using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace TileWall.ApplicationModel;

internal static class DwdWeatherProvider
{
    private const string Endpoint = "https://opendata.dwd.de/weather/local_forecasts/mos/MOSMIX_L/single_stations/";
    private const int MaximumKmlSize = 2 * 1024 * 1024;
    private static readonly XNamespace Kml = "http://www.opengis.net/kml/2.2";
    private static readonly XNamespace Dwd = "https://opendata.dwd.de/weather/lib/pointforecast_dwd_extension_V1_0.xsd";

    internal static async Task<WeatherSnapshot> FetchAsync(HttpClient client, string stationId, CancellationToken cancellationToken)
    {
        if (DwdWeatherStations.Find(stationId) is not { } station ||
            !TimeZoneInfo.TryFindSystemTimeZoneById(station.TimeZoneId, out var timeZone))
            throw new InvalidDataException("The MOSMIX station requires a known time zone.");

        var uri = new Uri($"{Endpoint}{station.Id}/kml/MOSMIX_L_LATEST_{station.Id}.kmz");
        using var response = await client.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var archive = new ZipArchive(content, ZipArchiveMode.Read);
        if (archive.Entries.Count != 1 || archive.Entries[0].Length is <= 0 or > MaximumKmlSize ||
            !archive.Entries[0].Name.EndsWith(".kml", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The MOSMIX response did not contain one bounded KML file.");

        using var entry = archive.Entries[0].Open();
        using var reader = XmlReader.Create(entry, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumKmlSize,
        });
        var xml = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken).ConfigureAwait(false);
        return ReadForecast(xml, station, timeZone, DateTimeOffset.UtcNow);
    }

    private static WeatherSnapshot ReadForecast(XDocument xml, DwdWeatherStation station, TimeZoneInfo timeZone, DateTimeOffset now)
    {
        var document = xml.Root?.Element(Kml + "Document");
        var definition = document?.Element(Kml + "ExtendedData")?.Element(Dwd + "ProductDefinition");
        var placemark = document?.Elements(Kml + "Placemark").FirstOrDefault(element =>
            (string?)element.Element(Kml + "name") == station.Id);
        var data = placemark?.Element(Kml + "ExtendedData");
        var timeElements = definition?.Element(Dwd + "ForecastTimeSteps")?.Elements(Dwd + "TimeStep").ToArray();
        if (data is null || timeElements is null || timeElements.Length is <= 0 or > 264 ||
            ParseUtc((string?)definition?.Element(Dwd + "IssueTime")) is not { } issueTime)
            throw new InvalidDataException("The MOSMIX response did not identify the requested station and its forecast run.");

        var times = new DateTimeOffset[timeElements.Length];
        for (var i = 0; i < timeElements.Length; i++)
        {
            if (ParseUtc(timeElements[i].Value) is not { } time || (i > 0 && time <= times[i - 1]))
                throw new InvalidDataException("The MOSMIX response contains invalid forecast hours.");
            times[i] = time;
        }

        var temperatures = Series(data, "TTT", times.Length);
        var dewPoints = Series(data, "Td", times.Length);
        var winds = Series(data, "FF", times.Length);
        var directions = Series(data, "DD", times.Length);
        var weather = Series(data, "ww", times.Length);
        var clouds = Series(data, "Neff", times.Length);
        var precipitation = Series(data, "Rd00", times.Length);
        var alternatePrecipitation = Series(data, "wwPd", times.Length);
        var hourlyPrecipitation = Series(data, "wwP", times.Length);
        var hourlyAmount = Series(data, "RR1c", times.Length);
        var hours = new ForecastHour[times.Length];
        for (var i = 0; i < times.Length; i++)
        {
            hours[i] = new ForecastHour(TimeZoneInfo.ConvertTime(times[i], timeZone),
                InRange(temperatures[i] - 273.15, -120, 100), Condition(weather[i], clouds[i]),
                InRange(dewPoints[i] - 273.15, -120, 100), InRange(winds[i] * 3.6, 0, 500),
                InRange(directions[i], 0, 360), InRange(precipitation[i] ?? alternatePrecipitation[i], 0, 100),
                InRange(hourlyPrecipitation[i], 0, 100), InRange(hourlyAmount[i], 0, 1000));
        }

        var earliest = now.AddHours(-1);
        var latest = now.AddHours(25);
        var modelHours = hours.Where(hour => hour.Time >= earliest && hour.Time <= latest)
            .Select(hour => new WeatherModelHour(hour.Time, new WeatherCurrent(hour.Temperature, hour.Condition, IsForecast: true,
                HumidityPercent: RelativeHumidity(hour.Temperature, hour.DewPoint),
                WindKilometersPerHour: hour.WindSpeed, WindDirectionDegrees: hour.WindDirection)))
            .Where(hour => hour.Conditions.HasData).ToArray();
        var horizon = now.AddHours(WeatherSnapshot.MaximumForecastHours);
        var forecastHours = WeatherSnapshot.CollectForecastHours(hours.Where(hour => hour.Time > now && hour.Time <= horizon)
            .Select(hour => new WeatherHour(hour.Time, hour.Condition, hour.Temperature, hour.HourlyPrecipitation,
                HumidityPercent: RelativeHumidity(hour.Temperature, hour.DewPoint), WindKilometersPerHour: hour.WindSpeed,
                WindDirectionDegrees: hour.WindDirection, PrecipitationMillimeters: hour.PrecipitationAmount)), now);

        // Rd00/wwPd are rolling 24-hour probabilities. A sample ending at local midnight
        // represents the preceding local day only if that day also lasted 24 hours.
        var probabilities = hours.Where(hour => hour.DailyPrecipitation.HasValue && hour.Time.TimeOfDay == TimeSpan.Zero &&
                TimeZoneInfo.ConvertTime(hour.Time.AddHours(-24), timeZone).TimeOfDay == TimeSpan.Zero)
            .ToDictionary(hour => hour.Date.AddDays(-1), hour => hour.DailyPrecipitation);
        var days = hours.GroupBy(hour => hour.Date).Select(day =>
        {
            // Use the wind forecast closest to local noon as the day's representative reading.
            var wind = day.MinBy(hour => hour.WindSpeed.HasValue || hour.WindDirection.HasValue
                ? Math.Abs(hour.Time.TimeOfDay.TotalHours - 12) : double.PositiveInfinity);
            return new WeatherDay(day.Key, DayCondition(day), day.Max(hour => hour.Temperature),
                day.Min(hour => hour.Temperature), probabilities.GetValueOrDefault(day.Key), wind.WindSpeed, wind.WindDirection);
        });

        var description = ((string?)placemark?.Element(Kml + "description"))?.Trim();
        var name = description is { Length: > 0 and <= 120 } && !description.Any(char.IsControl) ? description : station.City;
        var localNow = TimeZoneInfo.ConvertTime(now, timeZone);
        return new WeatherSnapshot(station.City, TimeZoneInfo.ConvertTime(issueTime, timeZone), station.TimeZoneId, null,
            WeatherSnapshot.Upcoming(days, DateOnly.FromDateTime(localNow.DateTime)), $"{name} ({station.Id})",
            ModelHours: modelHours, ForecastHours: forecastHours);
    }

    private static double?[] Series(XElement data, string name, int count)
    {
        var element = data.Elements(Dwd + "Forecast").FirstOrDefault(forecast =>
            (string?)forecast.Attribute(Dwd + "elementName") == name);
        var values = element?.Element(Dwd + "value")?.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var result = new double?[count];
        if (values is null || values.Length != count) return result;
        for (var i = 0; i < values.Length; i++)
            if (double.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
                result[i] = value;
        return result;
    }

    private static DateTimeOffset? ParseUtc(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var timestamp) && timestamp.Year is >= 2000 and <= 2099 ? timestamp : null;

    private static double? InRange(double? value, double minimum, double maximum) =>
        value >= minimum && value <= maximum ? value : null;

    private static double? RelativeHumidity(double? temperature, double? dewPoint)
    {
        if (temperature is not { } t || dewPoint is not { } d) return null;
        // Magnus approximation from the model's two-metre temperature and dew point.
        static double Exponent(double celsius) => 17.62 * celsius / (243.12 + celsius);
        return Math.Min(100, 100 * Math.Exp(Exponent(d) - Exponent(t)));
    }

    // DWD MOSMIX significant weather (ww), table 5.1 in the product documentation.
    private static WeatherCondition Condition(double? code, double? cloudCover) => code switch
    {
        0 => WeatherCondition.Clear,
        1 or 2 => WeatherCondition.PartlyCloudy,
        3 => WeatherCondition.Cloudy,
        45 or 49 => WeatherCondition.Fog,
        51 or 53 or 55 => WeatherCondition.Drizzle,
        56 or 57 or 66 or 67 => WeatherCondition.FreezingRain,
        61 or 63 or 65 or 80 or 81 or 82 => WeatherCondition.Rain,
        68 or 69 or 83 or 84 => WeatherCondition.Sleet,
        71 or 73 or 75 or 85 or 86 => WeatherCondition.Snow,
        95 => WeatherCondition.Thunderstorm,
        _ => cloudCover switch
        {
            >= 0 and < 12.5 => WeatherCondition.Clear,
            >= 12.5 and < 87.5 => WeatherCondition.PartlyCloudy,
            >= 87.5 and <= 100 => WeatherCondition.Cloudy,
            _ => WeatherCondition.Unknown,
        },
    };

    private static WeatherCondition DayCondition(IEnumerable<ForecastHour> day) =>
        day.OrderByDescending(hour => Significance(hour.Condition))
            .ThenBy(hour => Math.Abs(hour.Time.TimeOfDay.TotalHours - 12)).First().Condition;

    private static int Significance(WeatherCondition condition) => condition switch
    {
        WeatherCondition.Thunderstorm => 7,
        WeatherCondition.FreezingRain => 6,
        WeatherCondition.Snow or WeatherCondition.Sleet => 5,
        WeatherCondition.Rain => 4,
        WeatherCondition.Drizzle => 3,
        WeatherCondition.Fog => 2,
        WeatherCondition.Clear or WeatherCondition.PartlyCloudy or WeatherCondition.Cloudy => 1,
        _ => 0,
    };

    private readonly record struct ForecastHour(DateTimeOffset Time, double? Temperature, WeatherCondition Condition,
        double? DewPoint, double? WindSpeed, double? WindDirection, double? DailyPrecipitation,
        double? HourlyPrecipitation, double? PrecipitationAmount)
    {
        internal DateOnly Date => DateOnly.FromDateTime(Time.DateTime);
    }
}
