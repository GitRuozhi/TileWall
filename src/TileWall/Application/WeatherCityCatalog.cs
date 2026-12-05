using System.Text.Json;
using TileWall.Core.Components;
using TileWall.Core.Settings;
using TileWall.Core.Wall;

namespace TileWall.ApplicationModel;

internal sealed class WeatherCity
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Country { get; init; }
    public string CountryCode { get; init; } = string.Empty;
    public string AdminArea { get; init; } = string.Empty;
    public string AreaCode { get; init; } = string.Empty;
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public int Rank { get; init; }
    public int Population { get; init; }
    public IReadOnlyDictionary<string, string> Names { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> Aliases { get; init; } = [];
    public string? DefaultLanguage { get; init; }
    public IReadOnlyList<string> DwdStationIds { get; init; } = [];
    public string? UApiKey { get; init; }
    public IReadOnlyList<string> UApiAliases { get; init; } = [];
    public string? VisualCrossingKey { get; init; }
    public IReadOnlyList<string> VisualCrossingAliases { get; init; } = [];

    internal string Region => AdminArea.Length == 0 || AdminArea == Country ? Country : $"{AdminArea}, {Country}";

    internal string GetName(string languageTag) => Names.GetValueOrDefault(WallLanguages.ResolveSystemTag(languageTag), Name);
}

internal static class WeatherCityCatalog
{
    private const string ResourcePrefix = "TileWall.Assets.Weather.";
    private static readonly Lazy<Catalog> Data = new(LoadCities);
    private static readonly Lazy<string> Land = new(() =>
    {
        using var reader = new StreamReader(OpenAsset("land.path"));
        return reader.ReadToEnd();
    });

    // Equirectangular coordinates in a 360 x 180 extent.
    // X = longitude + 180, Y = 90 - latitude.
    internal static string LandPath => Land.Value;
    internal static IReadOnlyList<WeatherCity> Cities => Data.Value.Cities;

    internal static IReadOnlyList<WeatherCity> Search(string? query, string languageTag, int limit = 100)
    {
        if (limit <= 0) return [];
        if (query?.Trim() is not { Length: > 0 } text) return Cities.Take(limit).ToArray();
        if (!WeatherComponentRules.IsValidLocationText(text)) return [];
        var key = WeatherLocations.NameKey(text);
        if (key.Length == 0) return [];

        var terms = key.Split(' ');
        return Data.Value.Entries
            .Select(entry => (entry.City, Score: entry.Score(key, terms, languageTag)))
            .Where(result => result.Score >= 0)
            .OrderBy(result => result.Score)
            .Take(limit)
            .Select(result => result.City)
            .ToArray();
    }

    internal static WeatherCity? Find(WeatherProvider provider, string? locationKey, string? locationLabel = null)
    {
        // A saved label is for display. Only the persisted provider query can identify the location.
        if (locationKey is null || !WeatherComponentRules.IsValidLocationText(locationKey)) return null;
        var catalog = Data.Value;
        if (provider == WeatherProvider.Dwd)
            return DwdWeatherStations.Find(locationKey) is { } station ? catalog.Stations.GetValueOrDefault(station.Id) : null;

        var key = WeatherLocations.NameKey(locationKey);
        return provider switch
        {
            WeatherProvider.VisualCrossing => catalog.FindVisualCrossing(key),
            WeatherProvider.UApiPro => catalog.UApiQueries.GetValueOrDefault(key),
            _ => null,
        };
    }

    internal static bool TryResolve(WeatherProvider provider, WeatherCity city, string languageTag, out WeatherLocation location)
    {
        location = default;
        var key = provider switch
        {
            WeatherProvider.VisualCrossing => VisualCrossingQuery(city),
            WeatherProvider.UApiPro => city.UApiKey ?? DefaultQuery(city, provider),
            WeatherProvider.Dwd => city.DwdStationIds.FirstOrDefault(),
            _ => null,
        };
        if (key is null || !WeatherComponentRules.IsValidLocationText(key) || Find(provider, key)?.Id != city.Id)
            return false;

        var label = city.GetName(languageTag);
        if (!WeatherComponentRules.IsValidLocationText(label)) label = city.Name;
        if (!WeatherComponentRules.IsValidLocationText(label)) return false;
        location = new WeatherLocation(key, label);
        return true;
    }

    private static string? VisualCrossingQuery(WeatherCity city)
    {
        if ((city.VisualCrossingKey ?? DefaultQuery(city, WeatherProvider.VisualCrossing)) is { } mapped)
            return mapped;

        var country = city.CountryCode == "US" ? "USA" : city.Country;
        var area = city.AreaCode.Length > 0 ? city.AreaCode : city.AdminArea;
        var countryQuery = $"{city.Name},{country}";
        if (city.CountryCode is not ("US" or "CA") && Find(WeatherProvider.VisualCrossing, countryQuery)?.Id == city.Id)
            return countryQuery;
        return area.Length > 0 ? $"{city.Name},{area},{country}" : countryQuery;
    }

    private static string? DefaultQuery(WeatherCity city, WeatherProvider provider) =>
        city.DefaultLanguage is { } language ? WeatherLocations.GetDefault(provider, language).Key : null;

    private static Catalog LoadCities()
    {
        using var stream = OpenAsset("cities.json");
        var cities = JsonSerializer.Deserialize<WeatherCity[]>(stream, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("The embedded weather city catalog is empty.");
        return new Catalog(cities);
    }

    private static Stream OpenAsset(string filename) =>
        typeof(WeatherCityCatalog).Assembly.GetManifestResourceStream(ResourcePrefix + filename)
        ?? throw new InvalidOperationException($"Missing weather map asset '{filename}'.");

    private static string[] NameKeys(IEnumerable<string> names) => names
        .Select(WeatherLocations.NameKey)
        .Where(key => key.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    private static IEnumerable<string> CountryAliases(string countryCode) => countryCode switch
    {
        "US" => ["USA", "U.S.", "U.S.A.", "United States of America", "美国", "美國"],
        "GB" => ["UK", "U.K.", "Great Britain", "英国", "英國"],
        "CA" => ["加拿大"],
        "AU" => ["澳大利亚", "澳大利亞", "澳洲"],
        "CN" => ["中国", "中國"],
        "TW" => ["台湾", "台灣", "臺灣"],
        "HK" => ["香港"],
        "MO" => ["Macau", "澳门", "澳門"],
        "JP" => ["日本"],
        "KR" => ["Republic of Korea", "Korea, South", "韩国", "韓國", "대한민국", "한국"],
        "DE" => ["Deutschland", "德国", "德國"],
        "FR" => ["法国", "法國"],
        "ES" => ["España", "西班牙"],
        _ => [],
    };

    private static string[] RegionKeys(WeatherCity city)
    {
        var countries = NameKeys(CountryAliases(city.CountryCode).Prepend(city.Country));
        var areas = NameKeys([city.AdminArea, city.AreaCode]);
        return countries.Concat(areas)
            .Concat(from area in areas from country in countries select $"{area} {country}")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private sealed record SearchEntry(WeatherCity City, string[] Names, string[] Qualifiers, string[] SearchNames, string[] Words)
    {
        internal int Score(string key, string[] terms, string languageTag)
        {
            if (SearchNames.Contains(key, StringComparer.Ordinal))
                return WeatherLocations.NameKey(City.GetName(languageTag)) == key ? 0 : 1;
            if (SearchNames.Any(name => name.StartsWith(key, StringComparison.Ordinal))) return 2;
            if (SearchNames.Any(name => name.Contains(key, StringComparison.Ordinal))) return 3;
            return terms.All(term => Words.Any(word => word.StartsWith(term, StringComparison.Ordinal))) ? 4 : -1;
        }
    }

    private sealed class Catalog
    {
        private readonly Dictionary<string, List<SearchEntry>> _names = new(StringComparer.Ordinal);
        private readonly Dictionary<string, WeatherCity?> _visualCrossingQueries = new(StringComparer.Ordinal);

        internal Catalog(WeatherCity[] cities)
        {
            Cities = Array.AsReadOnly(cities);
            Entries = cities.Select(Add).ToArray();
        }

        internal IReadOnlyList<WeatherCity> Cities { get; }
        internal IReadOnlyList<SearchEntry> Entries { get; }
        internal Dictionary<string, WeatherCity> Stations { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, WeatherCity?> UApiQueries { get; } = new(StringComparer.Ordinal);

        internal WeatherCity? FindVisualCrossing(string key)
        {
            if (_visualCrossingQueries.TryGetValue(key, out var exact)) return exact;

            // A bare city name may also exist beyond the subset represented in the offline catalog.
            WeatherCity? match = null;
            for (var split = key.IndexOf(' '); split >= 0; split = key.IndexOf(' ', split + 1))
            {
                if (!_names.TryGetValue(key[..split], out var places)) continue;
                var qualifier = key[(split + 1)..];
                foreach (var place in places)
                {
                    if (!place.Qualifiers.Contains(qualifier, StringComparer.Ordinal)) continue;
                    if (match is not null && match != place.City) return null;
                    match = place.City;
                }
            }
            return match;
        }

        private SearchEntry Add(WeatherCity city)
        {
            foreach (var id in city.DwdStationIds) Stations.Add(id, city);
            var uApi = city.UApiAliases.Append(city.UApiKey).Append(DefaultQuery(city, WeatherProvider.UApiPro)).OfType<string>();
            AddQueries(UApiQueries, city, uApi);
            var visualCrossing = city.VisualCrossingAliases.Append(city.VisualCrossingKey)
                .Append(DefaultQuery(city, WeatherProvider.VisualCrossing)).OfType<string>();
            AddQueries(_visualCrossingQueries, city, visualCrossing);

            var names = city.Aliases.Prepend(city.Name).Concat(city.Names.Values);
            var stations = city.DwdStationIds.Select(DwdWeatherStations.Find).OfType<DwdWeatherStation>();
            var stationNames = stations.SelectMany(station => station.Aliases.Prepend(station.City).Prepend(station.Id));
            var qualifiers = RegionKeys(city);
            var searchNames = NameKeys(names.Concat(stationNames).Concat(uApi).Concat(visualCrossing));
            var words = searchNames.Concat(qualifiers).SelectMany(name => name.Split(' ')).Distinct(StringComparer.Ordinal).ToArray();
            var entry = new SearchEntry(city, NameKeys(names), qualifiers, searchNames, words);
            foreach (var name in entry.Names)
            {
                if (!_names.TryGetValue(name, out var places))
                    _names.Add(name, places = []);
                places.Add(entry);
            }
            return entry;
        }

        private static void AddQueries(Dictionary<string, WeatherCity?> index, WeatherCity city, IEnumerable<string> queries)
        {
            foreach (var key in NameKeys(queries))
                if (!index.TryAdd(key, city) && index[key] != city) index[key] = null;
        }
    }
}
