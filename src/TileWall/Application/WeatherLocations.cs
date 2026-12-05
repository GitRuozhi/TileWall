using System.Globalization;
using System.Text;
using TileWall.Core.Components;
using TileWall.Core.Settings;
using TileWall.Core.Wall;

namespace TileWall.ApplicationModel;

internal readonly record struct WeatherLocation(string Key, string Label);

internal static class WeatherLocations
{
    internal static WeatherLocation GetDefault(WeatherProvider provider, string languageTag)
    {
        var (label, visualCrossing, uapiPro, station) = WallLanguages.ResolveSystemTag(languageTag) switch
        {
            "zh-CN" => ("北京", "Beijing,China", "北京", "54511"),
            "zh-TW" => ("台北", "Taipei,Taiwan", "台北", "58968"),
            "ja-JP" => ("東京", "Tokyo,Japan", "Tokyo", "47662"),
            "ko-KR" => ("서울", "Seoul,South Korea", "Seoul", "47108"),
            "de-DE" => ("Berlin", "Berlin,Germany", "Berlin", "10381"),
            "fr-FR" => ("Paris", "Paris,France", "Paris, France", "07149"),
            "es-ES" => ("Madrid", "Madrid,Spain", "Madrid", "08227"),
            _ => ("New York", "New York,NY,USA", "New York, NY", "72503"),
        };
        var key = provider switch
        {
            WeatherProvider.VisualCrossing => visualCrossing,
            WeatherProvider.UApiPro => uapiPro,
            WeatherProvider.Dwd => station,
            _ => throw new ArgumentOutOfRangeException(nameof(provider)),
        };
        return new WeatherLocation(key, label);
    }

    internal static bool TryResolve(WeatherProvider provider, string? input, out WeatherLocation location)
    {
        location = default;
        if (input?.Trim() is not { } label || !WeatherComponentRules.IsValidLocationText(label))
            return false;
        var key = label.Normalize(NormalizationForm.FormKC);
        if (!WeatherComponentRules.IsValidLocationText(key)) return false;
        if (provider == WeatherProvider.Dwd)
        {
            if (DwdWeatherStations.Find(key) is not { } station) return false;
            var stationNumber = string.Equals(station.Id, key, StringComparison.OrdinalIgnoreCase);
            location = new WeatherLocation(station.Id, stationNumber ? station.City : label);
            return true;
        }

        if ((provider == WeatherProvider.UApiPro && IsAdministrativeCode(key)) ||
            (provider is WeatherProvider.VisualCrossing or WeatherProvider.UApiPro && IsCityName(key)))
        {
            if (provider == WeatherProvider.VisualCrossing && !key.Contains(',') &&
                key.Any(character => !char.IsAscii(character)) && DwdWeatherStations.Find(key) is { } known)
            {
                // Anonymous Timeline rejects some short local spellings as ambiguous.
                // Qualify exact offline aliases without sending a separate lookup request.
                key = known.TimeZoneId switch
                {
                    "Asia/Shanghai" => $"{known.City},China",
                    "Asia/Taipei" => $"{known.City},Taiwan",
                    "Asia/Tokyo" => $"{known.City},Japan",
                    "Asia/Seoul" => $"{known.City},South Korea",
                    "Asia/Hong_Kong" => "Hong Kong,Hong Kong",
                    "Asia/Macau" => "Macau,Macau",
                    "America/New_York" when known.Id == "72503" => "New York,NY,USA",
                    _ => key,
                };
            }
            location = new WeatherLocation(key, label);
            return true;
        }
        return false;
    }

    internal static bool IsAdministrativeCode(string key) => key.Length == 6 && key.All(char.IsAsciiDigit);

    internal static string NameKey(string value)
    {
        var result = new StringBuilder(value.Length);
        var separator = false;
        foreach (var rune in value.Normalize(NormalizationForm.FormKD).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                if (separator && result.Length != 0) result.Append(' ');
                result.Append(Rune.ToUpperInvariant(rune).ToString());
                separator = false;
            }
            else if (Rune.GetUnicodeCategory(rune) is not
                (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark))
                separator = true;
        }
        return result.ToString();
    }

    private static bool IsCityName(string key)
    {
        var hasLetter = false;
        foreach (var rune in key.EnumerateRunes())
        {
            if (Rune.IsLetter(rune)) hasLetter = true;
            if (!Rune.IsLetterOrDigit(rune) && Rune.GetUnicodeCategory(rune) is not
                (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.SpaceSeparator) &&
                rune.Value is not (',' or '.' or '(' or ')' or '\'' or '’' or '-' or '‐' or '‑' or '–' or '·' or '・'))
                return false;
        }
        return hasLetter;
    }
}

internal sealed record DwdWeatherStation(string Id, string City, string TimeZoneId, params string[] Aliases);

internal static class DwdWeatherStations
{
    // Station numbers from the Deutscher Wetterdienst MOSMIX station catalog. This subset has a
    // verified civil time zone for each station. City aliases are matched entirely on this device.
    // https://www.dwd.de/DE/leistungen/met_verfahren_mosmix/mosmix_stationskatalog.cfg?view=nasPublication&nn=16102
    private static readonly DwdWeatherStation[] Stations =
    [
        new("54511", "Beijing", "Asia/Shanghai", "Peking", "Beijing, China", "北京", "北京市", "ZBAA"),
        new("58367", "Shanghai", "Asia/Shanghai", "Shanghai, China", "上海", "上海市", "ZSSS"),
        new("58362", "Shanghai Pudong", "Asia/Shanghai", "浦东", "浦東", "ZSPD"),
        new("58968", "Taipei", "Asia/Taipei", "Taibei", "Taipei, Taiwan", "台北", "台北市", "臺北", "臺北市", "RCTP"),
        new("47662", "Tokyo", "Asia/Tokyo", "Tokio", "Tokyo, Japan", "東京", "东京", "RJTD"),
        new("47671", "Tokyo Haneda", "Asia/Tokyo", "Haneda", "羽田", "RJTT"),
        new("47686", "Tokyo Narita Airport", "Asia/Tokyo", "Narita", "成田", "RJAA"),
        new("47108", "Seoul", "Asia/Seoul", "Seoul, South Korea", "서울", "서울특별시", "首尔", "首爾", "RKSL"),
        new("47110", "Seoul Gimpo Airport", "Asia/Seoul", "Gimpo", "김포", "RKSS"),
        new("10381", "Berlin", "Europe/Berlin", "Berlin, Germany", "Berlin-Dahlem", "柏林"),
        new("10385", "Berlin Brandenburg Airport", "Europe/Berlin", "Berlin-Brandenburg", "EDDB"),
        new("07149", "Paris", "Europe/Paris", "Paris, France", "巴黎", "Paris Orly", "LFPO"),
        new("07157", "Paris Charles de Gaulle Airport", "Europe/Paris", "LFPG"),
        new("08227", "Madrid", "Europe/Madrid", "Madrid, Spain", "马德里", "馬德里", "LETO"),
        new("08221", "Madrid Barajas Airport", "Europe/Madrid", "Madrid Barajas", "LEMD"),
        new("72503", "New York", "America/New_York", "NYC", "New York City", "New York, NY", "New York, NY, USA", "纽约", "紐約", "KLGA"),
        new("74486", "New York JFK Airport", "America/New_York", "KJFK"),
        new("59287", "Guangzhou", "Asia/Shanghai", "广州", "廣州", "ZGGG"),
        new("59493", "Shenzhen", "Asia/Shanghai", "深圳", "ZGSZ"),
        new("45007", "Hong Kong", "Asia/Hong_Kong", "Hongkong", "香港", "VHHH"),
        new("45011", "Macao", "Asia/Macau", "Macau", "澳门", "澳門", "VMMC"),
        new("58457", "Hangzhou", "Asia/Shanghai", "杭州", "ZSHC"),
        new("58238", "Nanjing", "Asia/Shanghai", "南京", "ZSNJ"),
        new("57494", "Wuhan", "Asia/Shanghai", "武汉", "武漢"),
        new("57516", "Chongqing", "Asia/Shanghai", "重庆", "重慶"),
        new("P0562", "Shenyang", "Asia/Shanghai", "沈阳", "瀋陽", "ZYTX"),
        new("48698", "Singapore", "Asia/Singapore", "Singapur", "新加坡", "WSSS"),
        new("48455", "Bangkok", "Asia/Bangkok", "曼谷"),
        new("48647", "Kuala Lumpur", "Asia/Kuala_Lumpur", "吉隆坡", "WMKK"),
        new("48820", "Hanoi", "Asia/Ho_Chi_Minh", "Hà Nội", "河内", "VVNB"),
        new("96741", "Jakarta", "Asia/Jakarta", "雅加达"),
        new("98425", "Manila", "Asia/Manila", "马尼拉", "RPLL"),
        new("42182", "New Delhi", "Asia/Kolkata", "Delhi", "新德里", "VIDD"),
        new("43057", "Mumbai", "Asia/Kolkata", "Bombay", "孟买"),
        new("41194", "Dubai", "Asia/Dubai", "迪拜", "OMDB"),
        new("03772", "London", "Europe/London", "London, UK", "London Heathrow", "Londres", "伦敦", "倫敦", "EGLL"),
        new("03160", "Edinburgh", "Europe/London", "Édimbourg", "EGPH"),
        new("03969", "Dublin", "Europe/Dublin", "EIDW"),
        new("06240", "Amsterdam", "Europe/Amsterdam", "EHAM"),
        new("11034", "Vienna", "Europe/Vienna", "Wien", "Vienne"),
        new("06660", "Zurich", "Europe/Zurich", "Zürich", "Zuerich"),
        new("11520", "Prague", "Europe/Prague", "Praha", "Prag"),
        new("12375", "Warsaw", "Europe/Warsaw", "Warszawa", "Warschau", "EPWA"),
        new("12840", "Budapest", "Europe/Budapest"),
        new("08181", "Barcelona", "Europe/Madrid", "LEBL"),
        new("08042", "Santiago de Compostela", "Europe/Madrid", "LEST"),
        new("08536", "Lisbon", "Europe/Lisbon", "Lisboa", "Lissabon", "LPPT"),
        new("16239", "Rome", "Europe/Rome", "Roma", "LIRA"),
        new("16716", "Athens", "Europe/Athens", "Athen", "Athína", "LGAT"),
        new("F9731", "Istanbul", "Europe/Istanbul", "LTFM"),
        new("01492", "Oslo", "Europe/Oslo", "Oslo-Blindern"),
        new("02464", "Stockholm", "Europe/Stockholm", "ESKN"),
        new("02975", "Helsinki", "Europe/Helsinki", "EFHF"),
        new("04030", "Reykjavík", "Atlantic/Reykjavik", "BIRK"),
        new("10147", "Hamburg", "Europe/Berlin", "EDDH"),
        new("P0489", "Hamburg Innenstadt", "Europe/Berlin", "Hamburg City"),
        new("10224", "Bremen", "Europe/Berlin", "EDDW"),
        new("10338", "Hannover", "Europe/Berlin", "Hanover", "EDDV"),
        new("10400", "Düsseldorf", "Europe/Berlin", "Duesseldorf", "EDDL"),
        new("10416", "Dortmund", "Europe/Berlin", "EDLW"),
        new("10471", "Leipzig", "Europe/Berlin"),
        new("10487", "Dresden", "Europe/Berlin", "Dresden-Stadt"),
        new("10513", "Cologne", "Europe/Berlin", "Köln", "Koeln", "Köln/Bonn", "EDDK"),
        new("10519", "Bonn", "Europe/Berlin", "Bonn-Roleber"),
        new("10637", "Frankfurt am Main", "Europe/Berlin", "Frankfurt", "Frankfurt/Main", "Frankfurt am Main Airport", "EDDF"),
        new("10738", "Stuttgart", "Europe/Berlin", "EDDS"),
        new("10729", "Mannheim", "Europe/Berlin"),
        new("10763", "Nuremberg", "Europe/Berlin", "Nürnberg", "Nuernberg", "EDDN"),
        new("10865", "Munich", "Europe/Berlin", "München", "Muenchen", "München Stadt"),
        new("10870", "Munich Airport", "Europe/Berlin", "EDDM"),
        new("71624", "Toronto", "America/Toronto", "CYYZ"),
        new("71892", "Vancouver", "America/Vancouver", "CYVR"),
        new("72509", "Boston", "America/New_York", "Boston, MA", "KBOS"),
        new("72530", "Chicago", "America/Chicago", "KORD"),
        new("72405", "Washington, DC", "America/New_York", "Washington DC", "KDCA"),
        new("72793", "Seattle", "America/Los_Angeles", "KSEA"),
        new("72494", "San Francisco", "America/Los_Angeles", "KSFO"),
        new("72295", "Los Angeles", "America/Los_Angeles", "KLAX"),
        new("76680", "Mexico City", "America/Mexico_City", "Ciudad de México", "CDMX"),
        new("80222", "Bogotá", "America/Bogota", "SKBO"),
        new("84628", "Lima", "America/Lima", "SPJC"),
        new("83743", "Rio de Janeiro", "America/Sao_Paulo"),
        new("83780", "São Paulo", "America/Sao_Paulo", "SBSP"),
        new("85577", "Santiago, Chile", "America/Santiago", "Santiago de Chile", "SCEL"),
        new("87585", "Buenos Aires", "America/Argentina/Buenos_Aires", "SABE"),
        new("63740", "Nairobi", "Africa/Nairobi", "HKJK"),
        new("68368", "Johannesburg", "Africa/Johannesburg", "FAOR"),
        new("94768", "Sydney", "Australia/Sydney"),
        new("94767", "Sydney Airport", "Australia/Sydney", "YSSY"),
        new("94868", "Melbourne", "Australia/Melbourne"),
        new("93119", "Auckland", "Pacific/Auckland", "NZAA"),
    ];

    private static readonly Dictionary<string, DwdWeatherStation?> ByName = BuildNames();

    internal static DwdWeatherStation? Find(string value) => ByName.GetValueOrDefault(WeatherLocations.NameKey(value));

    private static Dictionary<string, DwdWeatherStation?> BuildNames()
    {
        var names = new Dictionary<string, DwdWeatherStation?>(StringComparer.Ordinal);
        foreach (var station in Stations)
        {
            foreach (var name in station.Aliases.Prepend(station.City).Prepend(station.Id))
            {
                var key = WeatherLocations.NameKey(name);
                if (!names.TryAdd(key, station) && names[key] != station) names[key] = null;
            }
        }
        return names;
    }
}
