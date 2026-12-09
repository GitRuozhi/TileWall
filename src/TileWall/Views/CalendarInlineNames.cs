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
            var hasAbbreviation = tag is not ("zh-CN" or "zh-TW" or "ja-JP" or "ko-KR") ||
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
        "pt-BR" => BrazilianPortuguese[term],
        "ru-RU" => Russian[term],
        "pl-PL" => Polish[term],
        "it-IT" => Italian[term],
        "tr-TR" => Turkish[term],
        "vi-VN" => Vietnamese[term],
        "id-ID" => Indonesian[term],
        "th-TH" => Thai[term],
        "ms-MY" => Malay[term],
        "fil-PH" => Filipino[term],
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

    private static readonly CalendarInlineName[] BrazilianPortuguese =
    [
        new("Frio moderado", "F. leve"), new("Frio intenso", "F. int."),
        new("Início da primavera", "Prim."), new("Chuvas da primavera", "Chuvas"),
        new("Despertar dos insetos", "Insetos"), new("Equinócio da primavera", "Equin."),
        new("Qingming", "Qingm."), new("Chuva dos grãos", "Ch. gr."),
        new("Início do verão", "Verão"), new("Formação dos grãos", "Grãos"),
        new("Formação das espigas", "Espigas"), new("Solstício de verão", "Solst."),
        new("Calor moderado", "C. leve"), new("Calor intenso", "C. int."),
        new("Início do outono", "Outono"), new("Fim do calor", "Refresc."),
        new("Orvalho branco", "O. br."), new("Equinócio de outono", "Equin."),
        new("Orvalho frio", "O. frio"), new("Primeira geada", "Geada"),
        new("Início do inverno", "Invern."), new("Neve leve", "N. leve"),
        new("Neve intensa", "N. int."), new("Solstício de inverno", "Solst."),
    ];

    private static readonly CalendarInlineName[] Russian =
    [
        new("Малые холода", "М. хол."), new("Сильные холода", "С. хол."),
        new("Начало весны", "Весна"), new("Весенние дожди", "Дожди"),
        new("Пробуждение насекомых", "Насек."), new("Весеннее равноденствие", "Равнод."),
        new("Цинмин"), new("Дожди для злаков", "Д. зл."),
        new("Начало лета", "Лето"), new("Налив зерна", "Налив"),
        new("Колошение злаков", "Колосья"), new("Летнее солнцестояние", "Солнц."),
        new("Умеренная жара", "У. жара"), new("Сильная жара", "С. жара"),
        new("Начало осени", "Осень"), new("Спад жары", "Спад"),
        new("Белая роса", "Б. роса"), new("Осеннее равноденствие", "Равнод."),
        new("Холодная роса", "Х. роса"), new("Первые заморозки", "Мороз"),
        new("Начало зимы", "Зима"), new("Лёгкий снег", "Л. снег"),
        new("Сильный снег", "С. снег"), new("Зимнее солнцестояние", "Солнц."),
    ];

    private static readonly CalendarInlineName[] Polish =
    [
        new("Lekki mróz", "L. mróz"), new("Silny mróz", "S. mróz"),
        new("Początek wiosny", "Wiosna"), new("Wiosenne deszcze", "Deszcze"),
        new("Budzenie się owadów", "Owady"), new("Równonoc wiosenna", "Równon."),
        new("Qingming", "Qingm."), new("Deszcz dla zbóż", "Deszcz"),
        new("Początek lata", "Lato"), new("Formowanie się ziaren", "Ziarna"),
        new("Kłoszenie zbóż", "Kłosy"), new("Przesilenie letnie", "Przesil."),
        new("Lekki upał", "L. upał"), new("Silny upał", "S. upał"),
        new("Początek jesieni", "Jesień"), new("Koniec upałów", "Ochłod."),
        new("Biała rosa", "B. rosa"), new("Równonoc jesienna", "Równon."),
        new("Zimna rosa", "Z. rosa"), new("Pierwszy szron", "Szron"),
        new("Początek zimy", "Zima"), new("Lekki śnieg", "L. śn."),
        new("Obfity śnieg", "O. śn."), new("Przesilenie zimowe", "Przesil."),
    ];

    private static readonly CalendarInlineName[] Italian =
    [
        new("Freddo moderato", "F. mod."), new("Freddo intenso", "F. int."),
        new("Inizio della primavera", "Primav."), new("Piogge primaverili", "Piogge"),
        new("Risveglio degli insetti", "Insetti"), new("Equinozio di primavera", "Equin."),
        new("Qingming", "Qingm."), new("Pioggia per il grano", "P. grano"),
        new("Inizio dell’estate", "Estate"), new("Formazione dei chicchi", "Chicchi"),
        new("Formazione delle spighe", "Spighe"), new("Solstizio d’estate", "Solst."),
        new("Caldo moderato", "C. mod."), new("Caldo intenso", "C. int."),
        new("Inizio dell’autunno", "Autunno"), new("Fine del caldo", "F. caldo"),
        new("Rugiada bianca", "R. bian."), new("Equinozio d’autunno", "Equin."),
        new("Rugiada fredda", "R. fred."), new("Prima brina", "Brina"),
        new("Inizio dell’inverno", "Inverno"), new("Neve leggera", "N. legg."),
        new("Neve abbondante", "N. abb."), new("Solstizio d’inverno", "Solst."),
    ];

    private static readonly CalendarInlineName[] Turkish =
    [
        new("Hafif soğuk", "H. soğuk"), new("Şiddetli soğuk", "Ş. soğuk"),
        new("İlkbaharın başlangıcı", "İlkbah."), new("Bahar yağmurları", "Yağmur"),
        new("Böceklerin uyanışı", "Böcekler"), new("İlkbahar ekinoksu", "Ekinoks"),
        new("Qingming", "Qingm."), new("Tahıl yağmuru", "T. yağm."),
        new("Yazın başlangıcı", "Yaz"), new("Tanelerin oluşması", "Taneler"),
        new("Başakların çıkması", "Başak"), new("Yaz gündönümü", "Gündön."),
        new("Hafif sıcak", "H. sıcak"), new("Şiddetli sıcak", "Ş. sıcak"),
        new("Sonbaharın başlangıcı", "Sonbah."), new("Sıcakların sonu", "Serinlik"),
        new("Beyaz çiy", "B. çiy"), new("Sonbahar ekinoksu", "Ekinoks"),
        new("Soğuk çiy", "S. çiy"), new("İlk kırağı", "Kırağı"),
        new("Kışın başlangıcı", "Kış"), new("Hafif kar", "H. kar"),
        new("Yoğun kar", "Y. kar"), new("Kış gündönümü", "Gündön."),
    ];

    private static readonly CalendarInlineName[] Vietnamese =
    [
        new("Tiểu hàn"), new("Đại hàn"),
        new("Lập xuân"), new("Vũ thủy"),
        new("Kinh trập"), new("Xuân phân"),
        new("Thanh minh"), new("Cốc vũ"),
        new("Lập hạ"), new("Tiểu mãn"),
        new("Mang chủng"), new("Hạ chí"),
        new("Tiểu thử"), new("Đại thử"),
        new("Lập thu"), new("Xử thử"),
        new("Bạch lộ"), new("Thu phân"),
        new("Hàn lộ"), new("Sương giáng"),
        new("Lập đông"), new("Tiểu tuyết"),
        new("Đại tuyết"), new("Đông chí"),
    ];

    private static readonly CalendarInlineName[] Indonesian =
    [
        new("Dingin sedang", "D. sedang"), new("Dingin ekstrem", "D. kuat"),
        new("Awal musim semi", "Semi"), new("Hujan musim semi", "Hujan"),
        new("Serangga mulai aktif", "Serangga"), new("Ekuinoks Maret", "Ekuin."),
        new("Qingming", "Qingm."), new("Hujan untuk biji-bijian", "H. biji"),
        new("Awal musim panas", "Panas"), new("Biji-bijian mulai terbentuk", "Biji"),
        new("Bulir mulai muncul", "Bulir"), new("Solstis Juni", "Solstis"),
        new("Panas sedang", "P. sedang"), new("Panas terik", "P. terik"),
        new("Awal musim gugur", "Gugur"), new("Akhir hawa panas", "Sejuk"),
        new("Embun putih", "E. putih"), new("Ekuinoks September", "Ekuin."),
        new("Embun dingin", "E. dingin"), new("Embun beku pertama", "E. beku"),
        new("Awal musim dingin", "Dingin"), new("Salju ringan", "S. ringan"),
        new("Salju lebat", "S. lebat"), new("Solstis Desember", "Solstis"),
    ];

    private static readonly CalendarInlineName[] Thai =
    [
        new("หนาวปานกลาง", "หนาว"), new("หนาวจัด"),
        new("เริ่มฤดูใบไม้ผลิ", "ใบไม้ผลิ"), new("ฝนฤดูใบไม้ผลิ", "ฝน"),
        new("แมลงตื่นจากจำศีล", "แมลงตื่น"), new("วสันตวิษุวัต", "วิษุวัต"),
        new("ชิงหมิง"), new("ฝนหล่อเลี้ยงธัญพืช", "ฝนเลี้ยงพืช"),
        new("เริ่มฤดูร้อน", "เข้าฤดูร้อน"), new("เมล็ดธัญพืชเริ่มก่อตัว", "เมล็ดก่อตัว"),
        new("ธัญพืชเริ่มออกรวง", "ออกรวง"), new("ครีษมายัน", "มายัน"),
        new("ร้อนปานกลาง", "ร้อน"), new("ร้อนจัด"),
        new("เริ่มฤดูใบไม้ร่วง", "ใบไม้ร่วง"), new("สิ้นช่วงอากาศร้อน", "คลายร้อน"),
        new("น้ำค้างขาว", "ค้างขาว"), new("ศารทวิษุวัต", "วิษุวัต"),
        new("น้ำค้างเย็น", "ค้างเย็น"), new("เริ่มมีน้ำค้างแข็ง", "ค้างแข็ง"),
        new("เริ่มฤดูหนาว", "เข้าฤดูหนาว"), new("หิมะตกเบา", "หิมะเบา"),
        new("หิมะตกหนัก", "หิมะหนัก"), new("เหมายัน", "มายัน"),
    ];

    private static readonly CalendarInlineName[] Malay =
    [
        new("Sejuk sederhana", "S. sed."), new("Sejuk melampau", "S. teruk"),
        new("Awal musim bunga", "Bunga"), new("Hujan musim bunga", "Hujan"),
        new("Serangga kembali aktif", "Serangga"), new("Ekuinoks musim bunga", "Ekuin."),
        new("Qingming", "Qingm."), new("Hujan untuk bijirin", "H. bijirin"),
        new("Awal musim panas", "Panas"), new("Bijirin mula terbentuk", "Bijirin"),
        new("Bulir bijirin mula muncul", "Bulir"), new("Solstis musim panas", "Solstis"),
        new("Panas sederhana", "P. sed."), new("Panas terik", "P. terik"),
        new("Awal musim luruh", "Luruh"), new("Akhir cuaca panas", "Reda"),
        new("Embun putih", "E. putih"), new("Ekuinoks musim luruh", "Ekuin."),
        new("Embun sejuk", "E. sejuk"), new("Fros pertama", "Fros"),
        new("Awal musim sejuk", "Sejuk"), new("Salji ringan", "S. ringan"),
        new("Salji lebat", "S. lebat"), new("Solstis musim sejuk", "Solstis"),
    ];

    private static readonly CalendarInlineName[] Filipino =
    [
        new("Katamtamang lamig", "K. lamig"), new("Matinding lamig", "M. lamig"),
        new("Simula ng tagsibol", "Sibol"), new("Mga ulan sa tagsibol", "Ulan"),
        new("Paggising ng mga insekto", "Insekto"), new("Ekwinoks ng tagsibol", "Ekwin."),
        new("Qingming", "Qingm."), new("Ulan para sa mga butil", "U. butil"),
        new("Simula ng tag-init", "Tag-init"), new("Pagbuo ng mga butil", "Butil"),
        new("Paglitaw ng mga uhay", "Uhay"), new("Solstisyo ng tag-init", "Solst."),
        new("Katamtamang init", "K. init"), new("Matinding init", "M. init"),
        new("Simula ng taglagas", "Taglagas"), new("Paghupa ng init", "Hupa"),
        new("Puting hamog", "P. hamog"), new("Ekwinoks ng taglagas", "Ekwin."),
        new("Malamig na hamog", "M. hamog"), new("Unang nagyelong hamog", "Yelo"),
        new("Simula ng taglamig", "Lamig"), new("Banayad na niyebe", "B. niyebe"),
        new("Malakas na pag-ulan ng niyebe", "M. niyebe"), new("Solstisyo ng taglamig", "Solst."),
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
