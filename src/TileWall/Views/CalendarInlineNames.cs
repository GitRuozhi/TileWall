using TileWall.Core.Settings;
using TileWall.Resources;

namespace TileWall.Views;

internal readonly record struct CalendarInlineName(string Full, string? Abbreviation = null)
{
    internal string Text => Abbreviation ?? Full;
}

internal static class CalendarInlineNames
{
    private const int FirstYear = 1901;
    private const int LastYear = 2100;

    internal static CalendarInlineName? GetName(DateOnly date, bool lunarTerms, string languageTag,
        bool abbreviateEastAsianHolidays = false)
    {
        var holiday = date switch
        {
            { Month: 1, Day: 1 } => "Calendar.NewYear",
            { Month: 12, Day: 25 } => "Calendar.Christmas",
            _ => null,
        };
        var tag = WallLanguages.ResolveSystemTag(languageTag);
        if (holiday is not null)
        {
            WallLanguages.TryParseTag(tag, out var language);
            var hasAbbreviation = tag is "en-US" or "de-DE" or "fr-FR" or "es-ES" ||
                abbreviateEastAsianHolidays && holiday == "Calendar.Christmas";
            var abbreviation = hasAbbreviation
                ? ProductStrings.Get($"{holiday}.Compact", language) : null;
            return new(ProductStrings.Get(holiday, language), abbreviation);
        }
        if (!lunarTerms || date.Year is < FirstYear or > LastYear) return null;

        var days = SolarDays[date.Year - FirstYear];
        var term = (date.Month - 1) * 2;
        if (date.Day != DecodeDay(days[term]))
        {
            term++;
            if (date.Day != DecodeDay(days[term])) return null;
        }
        return SolarName(tag, term);
    }

    private static int DecodeDay(char value) => value <= '9' ? value - '0' : value - 'a' + 10;

    private static CalendarInlineName SolarName(string tag, int term) => tag switch
    {
        "zh-CN" => new(SimplifiedChinese[term]),
        "zh-TW" => new(TraditionalChinese[term]),
        "ja-JP" => new(Japanese[term]),
        "ko-KR" => new(Korean[term]),
        "de-DE" => German[term],
        "fr-FR" => French[term],
        "es-ES" => Spanish[term],
        _ => English[term],
    };

    // January's Moderate Cold through December's Winter Solstice, two terms per month.
    private static readonly string[] SimplifiedChinese =
    [
        "小寒", "大寒", "立春", "雨水", "惊蛰", "春分", "清明", "谷雨",
        "立夏", "小满", "芒种", "夏至", "小暑", "大暑", "立秋", "处暑",
        "白露", "秋分", "寒露", "霜降", "立冬", "小雪", "大雪", "冬至",
    ];

    private static readonly string[] TraditionalChinese =
    [
        "小寒", "大寒", "立春", "雨水", "驚蟄", "春分", "清明", "穀雨",
        "立夏", "小滿", "芒種", "夏至", "小暑", "大暑", "立秋", "處暑",
        "白露", "秋分", "寒露", "霜降", "立冬", "小雪", "大雪", "冬至",
    ];

    private static readonly string[] Japanese =
    [
        "小寒", "大寒", "立春", "雨水", "啓蟄", "春分", "清明", "穀雨",
        "立夏", "小満", "芒種", "夏至", "小暑", "大暑", "立秋", "処暑",
        "白露", "秋分", "寒露", "霜降", "立冬", "小雪", "大雪", "冬至",
    ];

    private static readonly string[] Korean =
    [
        "소한", "대한", "입춘", "우수", "경칩", "춘분", "청명", "곡우",
        "입하", "소만", "망종", "하지", "소서", "대서", "입추", "처서",
        "백로", "추분", "한로", "상강", "입동", "소설", "대설", "동지",
    ];

    private static readonly CalendarInlineName[] English =
    [
        new("Minor cold", "L. cold"), new("Major cold", "H. cold"), new("Spring starts", "Spring"), new("Spring rains", "Rains"),
        new("Insects wake", "Insect"), new("Equinox", "Equin."), new("Qingming", "Qingm."), new("Grain rain", "Gr. rain"),
        new("Summer starts", "Summ."), new("Grain buds", "Buds"), new("Grain in ear", "Ears"), new("Solstice", "Solst."),
        new("Minor heat", "L. heat"), new("Major heat", "H. heat"), new("Autumn starts", "Aut."), new("Heat eases", "Cooling"),
        new("White dew", "W. dew"), new("Equinox", "Equin."), new("Cold dew", "C. dew"), new("Frost"),
        new("Winter starts", "Winter"), new("Light snow", "L. snow"), new("Heavy snow", "H. snow"), new("Solstice", "Solst."),
    ];

    private static readonly CalendarInlineName[] German =
    [
        new("Mäßige Kälte", "M. Kält."), new("Starke Kälte", "S. Kält."), new("Frühlingsstart", "Frühl."), new("Frühlingsregen", "Frl.reg."),
        new("Insekten wach", "Insekt."), new("Äquinoktium", "Äquin."), new("Qingming", "Qingm."), new("Getreideregen", "Kornr."),
        new("Sommerbeginn", "Somm."), new("Kornbildung", "Kornb."), new("Ährenzeit", "Ähren"), new("Sonnenwende", "Sonnw."),
        new("Mäßige Hitze", "M. Hitz."), new("Starke Hitze", "S. Hitz."), new("Herbstbeginn", "Herbst"), new("Hitzeende", "Abkühl."),
        new("Weißer Tau", "W. Tau"), new("Äquinoktium", "Äquin."), new("Kalter Tau", "K. Tau"), new("Reif"),
        new("Winterbeginn", "Winter"), new("Leichter Schnee", "L.Schn."), new("Starker Schnee", "S.Schn."), new("Sonnenwende", "Sonnw."),
    ];

    private static readonly CalendarInlineName[] French =
    [
        new("Petit froid", "P. froid"), new("Grand froid", "G. froid"), new("Début printemps", "Print."), new("Pluies printanières", "Pluies"),
        new("Réveil des insectes", "Insect."), new("Équinoxe", "Équin."), new("Qingming", "Qingm."), new("Pluie des grains", "Pl. gr."),
        new("Début été", "Été"), new("Grains naissants", "Grains"), new("Mise en épi", "Épi"), new("Solstice", "Solst."),
        new("Petite chaleur", "P. chal."), new("Grande chaleur", "G. chal."), new("Début automne", "Autom."), new("Fin des chaleurs", "Fraîch."),
        new("Rosée blanche", "R. bl."), new("Équinoxe", "Équin."), new("Rosée froide", "R. fr."), new("Givre"),
        new("Début hiver", "Hiver"), new("Petite neige", "P. neig."), new("Grande neige", "G. neig."), new("Solstice", "Solst."),
    ];

    private static readonly CalendarInlineName[] Spanish =
    [
        new("Frío menor", "F. leve"), new("Frío mayor", "F. int."), new("Inicio primavera", "Prim."), new("Lluvias primaverales", "Lluvias"),
        new("Despertar de insectos", "Insect."), new("Equinoccio", "Equin."), new("Qingming", "Qingm."), new("Lluvia de grano", "Ll. gr."),
        new("Inicio verano", "Verano"), new("Grano naciente", "Granos"), new("Grano en espiga", "Espiga"), new("Solsticio", "Solst."),
        new("Calor menor", "C. leve"), new("Calor mayor", "C. int."), new("Inicio otoño", "Otoño"), new("Fin del calor", "Refres."),
        new("Rocío blanco", "R. bl."), new("Equinoccio", "Equin."), new("Rocío frío", "R. frío"), new("Helada"),
        new("Inicio invierno", "Invier."), new("Nieve ligera", "N. leve"), new("Gran nevada", "N. int."), new("Solsticio", "Solst."),
    ];

    // Gregorian dates in Hong Kong (UTC+08:00), from the Hong Kong Observatory's 1901–2100
    // Gregorian–Lunar Calendar Conversion Table: https://www.hko.gov.hk/en/gts/time/conversion.htm
    // Each year has 24 day numbers, January through December, encoded with 0–9 then a–v for 10–31.
    private static readonly string[] SolarDays =
    [
        // 1901–1910
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5j6l6l6m7m8o8o8o9o8n8n",
        "6l5k7m6l7m7m8o9o9o9o8n8n",
        "7l5k6l5k6l6m7n8n8n9o8n7m",
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5j6l6l6m6m8o8o8o9o8n8n",
        "6l5k7m6l7m7m8o9o9o9o8n8n",
        "7l5k6l5k6l6m7n8n8n9o8n7m",
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5j6l6l6m6m8o8o8o9o8n8n",
        // 1911–1920
        "6l5k7m6l7m7m8o9o9o9o8n8n",
        "7l5k6l5k6l6m7n8n8n9o8n7m",
        "6k4j6l5l6m6m8n8o8o9o8n8m",
        "6l4j6l5l6m6m8o8o8o9o8n8n",
        "6l5k6m6l6m7m8o8o9o9o8n8n",
        "6l5k6l5k6l6m7n8n8n8o8m7m",
        "6k4j6l5l6l6m8n8o8n9o8n7m",
        "6l4j6l5l6m6m8o8o8o9o8n8m",
        "6l5k6m6l6m7m8o8o9o9o8n8n",
        "6l5k6l5k6l6m7n8n8n8o8m7m",
        // 1921–1930
        "6k4j6l5k6l6m8n8o8n9o8n7m",
        "6l4j6l5l6m6m8o8o8o9o8n8m",
        "6l5j6l6l6m7m8o8o9o9o8n8n",
        "6l5k6l5k6l6m7n8n8n8o8m7m",
        "6k4j6l5k6l6m8n8o8n9o8n7m",
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5j6l6l6m7m8o8o8o9o8n8n",
        "6l5k6l5k6l6l7n8n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        // 1931–1940
        "6l5j6l6l6m7m8o8o8o9o8n8n",
        "6l5k6l5k6l6l7n8n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5j6l6l6m6m8o8o8o9o8n8n",
        "6l5k6l5k6l6l7n8n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5j6l6l6m6m8o8o8o9o8n8n",
        "6l5k6l5k6l6l7n8n8n8n7m7m",
        // 1941–1950
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5j6l6l6m6m8o8o8o9o8n8n",
        "6l5k6l5k5l6l7n8n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n8o8m7m",
        "6k4j6l5l6m6m8n8o8n9o8n8m",
        "6l4j6l5l6m6m8o8o8o9o8n8n",
        "6l5k5l5k5l6l7n7n8n8n7m7m",
        "5k4j6l5k6l6m7n8n8n8o8m7m",
        "6k4j6l5k6l6m8n8o8n9o8n8m",
        // 1951–1960
        "6l4j6l5l6m6m8o8o8o9o8n8n",
        "6l5k5l5k5l6l7n7n8n8n7m7m",
        "5k4j6l5k6l6m7n8n8n8o8m7m",
        "6k4j6l5k6l6m8n8o8n9o8n7m",
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5k5k5k5l6l7n7n8n8n7m7m",
        "5k4j6l5k6l6m7n8n8n8o8m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5j5k5k5l6l7n7n7n8n7m7m",
        // 1961–1970
        "5k4j6l5k6l6l7n8n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5j5k5k5l6l7n7n7n8n7m7m",
        "5k4j6l5k6l6l7n8n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5j5k5k5l5l7n7n7n8n7m7m",
        "5k4j6l5k6l6l7n8n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        // 1971–1980
        "6l4j6l5l6m6m8n8o8o9o8n8m",
        "6l5j5k5k5l5l7n7n7n8n7m7m",
        "5k4j6l5k5l6l7n8n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j6l5l6m6m8n8o8n9o8n8m",
        "6l5j5k4k5l5l7n7n7n8n7m7m",
        "5k4j6l5k5l6l7n7n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n8o8n7m",
        "6l4j6l5l6l6m8n8o8n9o8n8m",
        "6l5j5k4k5l5l7n7n7n8n7m7m",
        // 1981–1990
        "5k4j6l5k5l6l7n7n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n8o8m7m",
        "6k4j6l5k6l6m8n8o8n9o8n8m",
        "6l4j5k4k5l5l7m7n7n8n7m7m",
        "5k4j5l5k5l6l7n7n8n8n7m7m",
        "5k4j6l5k6l6m7n8n8n8o8m7m",
        "6k4j6l5k6l6m7n8o8n9o8n7m",
        "6l4j5k4k5l5l7m7n7n8n7m7l",
        "5k4j5k5k5l6l7n7n7n8n7m7m",
        "5k4j6l5k6l6l7n8n8n8o8m7m",
        // 1991–2000
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j5k4k5l5l7m7n7n8n7m7l",
        "5k4i5k5k5l6l7n7n7n8n7m7m",
        "5k4j6l5k6l6l7n8n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j5k4k5l5l7m7n7n8n7m7l",
        "5k4i5k5k5l5l7n7n7n8n7m7m",
        "5k4j6l5k6l6l7n8n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j5k4k5l5l7m7n7n8n7m7l",
        // 2001–2010
        "5k4i5k5k5l5l7n7n7n8n7m7m",
        "5k4j6l5k6l6l7n8n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j5k4k5l5l7m7n7n8n7m7l",
        "5k4i5k5k5l5l7n7n7n8n7m7m",
        "5k4j6l5k5l6l7n7n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n9o8n7m",
        "6l4j5k4k5l5l7m7n7m8n7m7l",
        "5k4i5k4k5l5l7n7n7n8n7m7m",
        "5k4j6l5k5l6l7n7n8n8n7m7m",
        // 2011–2020
        "6k4j6l5k6l6m7n8n8n8o8n7m",
        "6l4j5k4k5k5l7m7n7m8n7m7l",
        "5k4i5k4k5l5l7m7n7n8n7m7m",
        "5k4j6l5k5l6l7n7n8n8n7m7m",
        "6k4j6l5k6l6m7n8n8n8o8m7m",
        "6k4j5k4j5k5l7m7n7m8n7m7l",
        "5k3i5k4k5l5l7m7n7n8n7m7m",
        "5k4j5l5k5l6l7n7n8n8n7m7m",
        "5k4j6l5k6l6l7n8n8n8o8m7m",
        "6k4j5k4j5k5l6m7m7m8n7m7l",
        // 2021–2030
        "5k3i5k4k5l5l7m7n7n8n7m7l",
        "5k4j5k5k5l6l7n7n7n8n7m7m",
        "5k4j6l5k6l6l7n8n8n8o8m7m",
        "6k4j5k4j5k5l6m7m7m8n7m6l",
        "5k3i5k4k5l5l7m7n7n8n7m7l",
        "5k4i5k5k5l5l7n7n7n8n7m7m",
        "5k4j6l5k6l6l7n8n8n8n7m7m",
        "6k4j5k4j5k5l6m7m7m8n7m6l",
        "5k3i5k4k5l5l7m7n7n8n7m7l",
        "5k4i5k5k5l5l7n7n7n8n7m7m",
        // 2031–2040
        "5k4j6l5k6l6l7n8n8n8n7m7m",
        "6k4j5k4j5k5l6m7m7m8n7m6l",
        "5k3i5k4k5l5l7m7n7n8n7m7l",
        "5k4i5k5k5l5l7n7n7n8n7m7m",
        "5k4j6l5k5l6l7n7n8n8n7m7m",
        "6k4j5k4j5k5l6m7m7m8n7m6l",
        "5k3i5k4k5l5l7m7n7n8n7m7l",
        "5k4i5k5k5l5l7n7n7n8n7m7m",
        "5k4j6l5k5l6l7n7n8n8n7m7m",
        "6k4j5k4j5k5l6m7m7m8n7m6l",
        // 2041–2050
        "5k3i5k4k5k5l7m7n7m8n7m7l",
        "5k4i5k4k5l5l7n7n7n8n7m7m",
        "5k4j6l5k5l6l7n7n8n8n7m7m",
        "6k4j5k4j5k5l6m7m7m7n7m6l",
        "5k3i5k4j5k5l7m7n7m8n7m7l",
        "5k4i5k4k5l5l7m7n7n8n7m7m",
        "5k4j6l5k5l6l7n7n8n8n7m7m",
        "6k4j5k4j5k5k6m7m7m7n7l6l",
        "5j3i5k4j5k5l6m7m7m8n7m7l",
        "5k3i5k4k5l5l7m7n7n8n7m7m",
        // 2051–2060
        "5k4j5k5k5l6l7n7n7n8n7m7m",
        "5k4j5k4j5k5k6m7m7m7n7l6l",
        "5j3i5k4j5k5l6m7m7m8n7m7l",
        "5k3i5k4k5l5l7m7n7n8n7m7m",
        "5k4j5k5k5l5l7n7n7n8n7m7m",
        "5k4j5k4j5k5k6m7m7m7n7l6l",
        "5j3i5k4j5k5l6m7m7m8n7m6l",
        "5k3i5k4k5l5l7m7n7n8n7m7l",
        "5k4j5k5k5l5l7n7n7n8n7m7m",
        "5k4j5k4j5k5k6m7m7m7m6l6l",
        // 2061–2070
        "5j3i5k4j5k5l6m7m7m8n7m6l",
        "5k3i5k4k5l5l7m7n7n8n7m7l",
        "5k4i5k5k5l5l7n7n7n8n7m7m",
        "5k4j5k4j5k5k6m7m7m7m6l6l",
        "5j3i5k4j5k5l6m7m7m8n7m6l",
        "5k3i5k4k5l5l7m7n7n8n7m7l",
        "5k4i5k5k5l5l7n7n7n8n7m7m",
        "5k4j5k4j4k5k6m6m7m7m6l6l",
        "5j3i5k4j5k5l6m7m7m8n7m6l",
        "5k3i5k4k5k5l7m7n7m8n7m7l",
        // 2071–2080
        "5k4i5k5k5l5l7n7n7n8n7m7m",
        "5k4j5k4j4k5k6m6m7m7m6l6l",
        "5j3i5k4j5k5l6m7m7m7n7m6l",
        "5k3i5k4k5k5l7m7n7m8n7m7l",
        "5k4i5k4k5l5l7m7n7n8n7m7m",
        "5k4j5k4j4k5k6m6m7m7m6l6l",
        "5j3i5k4j5k5l6m7m7m7n7m6l",
        "5k3i5k4j5k5l6m7n7m8n7m7l",
        "5k4i5k4k5l5l7m7n7n8n7m7m",
        "5k4j5k4j4k5k6m6m7m7m6l6l",
        // 2081–2090
        "5j3i5k4j5k5k6m7m7m7n7l6l",
        "5k3i5k4j5k5l6m7m7m8n7m7l",
        "5k3i5k4k5l5l7m7n7n8n7m7m",
        "5k4j4j4j4k5k6m6m6m7m6l6l",
        "4j3i5k4j5k5k6m7m7m7n7l6l",
        "5j3i5k4j5k5l6m7m7m8n7m7l",
        "5k3i5k4k5l5l7m7n7n8n7m7m",
        "5k4j4j4j4k4k6m6m6m7m6l6l",
        "4j3i5k4j5k5k6m7m7m7n7l6l",
        "5j3i5k4j5k5l6m7m7m8n7m6l",
        // 2091–2100
        "5k3i5k4k5l5l7m7n7n8n7m7l",
        "5k4j4j4j4k4k6m6m6m7m6l6l",
        "4j3i5k4j5k5k6m7m7m7m6l6l",
        "5j3i5k4j5k5l6m7m7m8n7m6l",
        "5k3i5k4k5l5l7m7n7n8n7m7l",
        "5k4i4j4j4k4k6m6m6m7m6l6l",
        "4j3i5k4j5k5k6m6m7m7m6l6l",
        "5j3i5k4j5k5l6m7m7m8n7m6l",
        "5k3i5k4k5l5l7m7n7n8n7m7l",
        "5k4i5k5k5l5l7n7n7n8n7m7m",
    ];
}
