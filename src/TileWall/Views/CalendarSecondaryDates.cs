using System.Globalization;
using System.Runtime.InteropServices;
using TileWall.Core.Components;
using TileWall.Resources;
using WindowsCalendar = Windows.Globalization.Calendar;

namespace TileWall.Views;

internal readonly record struct CalendarSecondaryDate(
    string? Text, string Description, string HeadingPeriod, bool StartsMonth = false, string? CompactMonth = null);

internal sealed class CalendarSecondaryDates
{
    internal const string DefaultIdentifier = CalendarComponentRules.DefaultSecondaryCalendar;
    private const string Clock = "24HourClock";
    private const string TimeZone = "UTC";
    private static readonly ChineseLunisolarCalendar ChineseLunar = new();
    private static readonly string[] LunarMonths =
        ["正月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "十一月", "十二月"];
    private static readonly string[] LunarDays =
    [
        "初一", "初二", "初三", "初四", "初五", "初六", "初七", "初八", "初九", "初十",
        "十一", "十二", "十三", "十四", "十五", "十六", "十七", "十八", "十九", "二十",
        "廿一", "廿二", "廿三", "廿四", "廿五", "廿六", "廿七", "廿八", "廿九", "三十",
    ];

    internal static IReadOnlyList<(string Identifier, string ResourceKey)> Available { get; } =
        Array.AsReadOnly(CalendarComponentRules.SecondaryCalendars.Where(identifier =>
            TryCreate(identifier, "en-US") is not null || TryCreate(identifier, "zh-TW") is not null)
            .Select(identifier => (identifier, $"Calendar.Secondary.{identifier}")).ToArray());

    private readonly WindowsCalendar _calendar;
    private readonly CultureInfo _culture;
    private readonly string _identifier;

    private CalendarSecondaryDates(WindowsCalendar calendar, string identifier, CultureInfo culture)
    {
        _calendar = calendar;
        _identifier = identifier;
        _culture = culture;
    }

    internal bool UsesChineseLunar => _identifier == DefaultIdentifier;

    internal bool UsesGregorianMonthDays =>
        _identifier is "JapaneseCalendar" or "KoreanCalendar" or "TaiwanCalendar" or "ThaiCalendar";

    internal string FormatHeading(string? firstPeriod, string? lastPeriod)
    {
        if (UsesGregorianMonthDays && firstPeriod is not null)
            return firstPeriod == lastPeriod ? firstPeriod : $"{firstPeriod}–{lastPeriod}";

        var name = ProductStrings.Get($"Calendar.Secondary.{_identifier}");
        if (firstPeriod is null) return name;
        var range = firstPeriod == lastPeriod ? firstPeriod : $"{firstPeriod}–{lastPeriod}";
        return $"{name} · {range}";
    }

    internal static string? GetEffectiveIdentifier(string? identifier)
    {
        var available = Available.FirstOrDefault(option => option.Identifier == (identifier ?? DefaultIdentifier));
        if (available.Identifier is not null) return available.Identifier;
        var defaultOption = Available.FirstOrDefault(option => option.Identifier == DefaultIdentifier);
        return defaultOption.Identifier ?? Available.FirstOrDefault().Identifier;
    }

    internal static CalendarSecondaryDates? Create(string? identifier, CultureInfo culture)
    {
        if (GetEffectiveIdentifier(identifier) is not { } effective) return null;
        var calendar = TryCreate(effective, culture.Name) ?? TryCreate(effective, "en-US") ?? TryCreate(effective, "zh-TW");
        return calendar is null ? null : new(calendar, effective, culture);
    }

    private static WindowsCalendar? TryCreate(string identifier, string language)
    {
        try
        {
            var calendar = new WindowsCalendar([language], identifier, Clock, TimeZone);
            return calendar.GetCalendarSystem() == identifier ? calendar : null;
        }
        catch (Exception exception) when (exception is ArgumentException or COMException)
        {
            return null;
        }
    }

    internal CalendarSecondaryDate? Format(DateOnly date)
    {
        var utc = date.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc);
        if (UsesChineseLunar && utc >= ChineseLunar.MinSupportedDateTime && utc <= ChineseLunar.MaxSupportedDateTime)
            return FormatChineseLunar(utc);

        try
        {
            // UTC noon represents the civil day independently of the machine's DST transitions.
            _calendar.SetDateTime(new DateTimeOffset(utc));
            if (DateOnly.FromDateTime(_calendar.GetDateTime().UtcDateTime) != date) return default;
            if (UsesGregorianMonthDays)
            {
                var year = FormatEraYear();
                return new(null, year, year);
            }
            var month = GetWindowsMonthName();
            var day = _calendar.DayAsString();
            var startsMonth = _calendar.Day == 1;
            return new(startsMonth ? GetWindowsMonthName(4) : day,
                $"{_calendar.YearAsString()} {month} {day}", month, startsMonth);
        }
        catch (Exception exception) when (exception is ArgumentException or COMException or OverflowException)
        {
            // Some Windows calendars cover only a subset of the Gregorian years.
            return default;
        }
    }

    private CalendarSecondaryDate FormatChineseLunar(DateTime date)
    {
        // Windows can convert lunar dates while rejecting MonthAsSoloString on the same instance.
        var year = ChineseLunar.GetYear(date);
        var ordinal = ChineseLunar.GetMonth(date);
        var leapOrdinal = ChineseLunar.GetLeapMonth(year);
        var month = leapOrdinal != 0 && ordinal >= leapOrdinal ? ordinal - 1 : ordinal;
        var day = ChineseLunar.GetDayOfMonth(date);
        var isLeapMonth = leapOrdinal == ordinal;
        var chinese = _culture.TwoLetterISOLanguageName == "zh";
        var leapPrefix = isLeapMonth ? (_culture.Name == "zh-TW" ? "閏" : "闰") : string.Empty;
        var monthName = chinese ? leapPrefix + LunarMonths[month - 1] : FormatNumberedMonth(month, isLeapMonth);
        var dayName = chinese ? LunarDays[day - 1] : day.ToString(_culture);
        var description = chinese ? $"{year}年{monthName}{dayName}" : $"{year} · {monthName} · {dayName}";
        var compactMonth = day == 1 ? FormatCompactLunarMonth(month, isLeapMonth, leapPrefix) : null;
        return new(day == 1 ? monthName : dayName, description, monthName, day == 1, compactMonth);
    }

    private string FormatCompactLunarMonth(int month, bool isLeapMonth, string leapPrefix) =>
        _culture.TwoLetterISOLanguageName switch
        {
            "zh" when isLeapMonth => $"{leapPrefix}{month}",
            "zh" when month == 12 => _culture.Name == "zh-TW" ? "臘月" : "腊月",
            "zh" => $"{month}月",
            "ja" when isLeapMonth => $"閏{month}",
            "ko" when isLeapMonth => $"윤{month}",
            "ja" => $"{month}月",
            "ko" => $"{month}월",
            "de" when isLeapMonth => $"S{month}",
            "fr" or "es" when isLeapMonth => $"M{month}b",
            _ when isLeapMonth => $"L{month}",
            _ => $"M{month}",
        };

    private string FormatNumberedMonth(int month, bool isLeapMonth = false)
    {
        var key = isLeapMonth ? "Calendar.Secondary.LunarLeapMonth" : "Calendar.Secondary.LunarMonth";
        return string.Format(_culture, ProductStrings.Get(key), month);
    }

    private string GetWindowsMonthName(int? idealLength = null)
    {
        try
        {
            var name = idealLength is { } length ? _calendar.MonthAsSoloString(length) : _calendar.MonthAsSoloString();
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        catch (Exception exception) when (exception is ArgumentException or COMException)
        {
            // Some Windows calendars can convert the date without providing month names.
        }
        return FormatNumberedMonth(_calendar.Month);
    }

    private string FormatEraYear()
    {
        var year = _calendar.YearAsString();
        if (_identifier == "JapaneseCalendar")
        {
            var era = _calendar.EraAsString();
            return _culture.Name == "ja-JP" ? $"{era}{(_calendar.Year == 1 ? "元" : year)}年" : $"{era} {year}";
        }
        if (_identifier == "TaiwanCalendar" && _culture.Name is "zh-CN" or "zh-TW")
        {
            // WinRT can return an empty era name for this calendar.
            var era = _calendar.EraAsString();
            if (string.IsNullOrWhiteSpace(era)) era = _culture.Name == "zh-TW" ? "民國" : "民国";
            return $"{era}{year}年";
        }
        return $"{ProductStrings.Get($"Calendar.Secondary.{_identifier}")} · {year}";
    }
}
