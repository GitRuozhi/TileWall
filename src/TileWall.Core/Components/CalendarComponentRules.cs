using TileWall.Core.Grid;
using TileWall.Core.Wall;

namespace TileWall.Core.Components;

public enum CalendarDayName { None, Qingming, Christmas }

public record struct CalendarWeek(int Year, int Number);

public static class CalendarComponentRules
{
    public const TileSizePreset DefaultSize = TileSizePreset.Large;
    public const string DefaultSecondaryCalendar = "ChineseLunarCalendar";
    private const int DaysPerWeek = 7;

    // One April day per year, derived from where the Sun's geocentric apparent ecliptic
    // longitude crosses 15° between consecutive midnights in UTC+8. The JPL Horizons
    // DE441 inputs are Sun (10), Earth geocenter (500@399), observer quantity 31.
    // https://ssd.jpl.nasa.gov/horizons/manual.html
    private const int FirstQingmingYear = 1901;
    private const string QingmingAprilDays =
        "5665566556" + "6555655565" + "5565556555" + "6555655565" + "5565555555" + // 1901–1950
        "5555555555" + "5555555555" + "5555545554" + "5554555455" + "5455545554" + // 1951–2000
        "5554555445" + "5445544554" + "4554455445" + "5445544554" + "4454445444" + // 2001–2050
        "5444544454" + "4454445444" + "5444444444" + "4444444444" + "4444444445";  // 2051–2100

    public static IReadOnlyList<TileSizePreset> SizePresets { get; } = Array.AsReadOnly<TileSizePreset>(
        [.. MemberSizeRules.TilePresets, TileSizePreset.ExtraLarge, TileSizePreset.Calendar6x8]);

    // Selectable Windows.Globalization identifiers. Windows can reject TaiwanLunarCalendar at runtime.
    public static IReadOnlyList<string> SecondaryCalendars { get; } = Array.AsReadOnly<string>(
        [DefaultSecondaryCalendar, "HebrewCalendar", "HijriCalendar", "JapaneseCalendar",
         "JulianCalendar", "KoreanCalendar", "PersianCalendar", "TaiwanCalendar", "TaiwanLunarCalendar",
         "ThaiCalendar", "UmAlQuraCalendar"]);

    public static GridRect Bounds(TileSizePreset preset) => preset switch
    {
        TileSizePreset.ExtraLarge => new(0, 0, 4, 6),
        TileSizePreset.Calendar6x8 => new(0, 0, 6, 8),
        _ => MemberSizeRules.TileBounds(preset),
    };

    public static TileSizePreset GetSize(GridSize size) => FindSize(size) ??
        throw new ArgumentOutOfRangeException(nameof(size));

    public static bool IsDualCalendar(TileSizePreset preset) =>
        preset is TileSizePreset.ExtraLarge or TileSizePreset.Calendar6x8;

    internal static bool IsSize(GridSize size) => FindSize(size) is not null;

    internal static bool HasValidContent(CalendarMember calendar) => calendar.Entry is null &&
        calendar.TargetInput is null && calendar.SourceShortcutPath is null && string.IsNullOrEmpty(calendar.TargetDisplayName) &&
        calendar.Images is { Kind: MemberImageSourceKind.None, Path: null, Media: null, ManagedGallery: null, IconSeries: null } &&
        calendar.Carousel is null &&
        // Older walls and wall packages can contain GregorianCalendar as a secondary selection.
        (calendar.SecondaryCalendar is null or "GregorianCalendar" ||
         SecondaryCalendars.Contains(calendar.SecondaryCalendar, StringComparer.Ordinal));

    public static IReadOnlyList<DateOnly?> WeekDates(DateOnly date, DayOfWeek firstDayOfWeek) =>
        DatesStartingAt(WeekStartDayNumber(date, firstDayOfWeek), DaysPerWeek);

    public static IReadOnlyList<DateOnly?> MonthDates(DateOnly month, DayOfWeek firstDayOfWeek) =>
        DatesStartingAt(WeekStartDayNumber(FirstOfMonth(month), firstDayOfWeek), 42);

    public static CalendarWeek WeekFor(DateOnly date, DayOfWeek firstDayOfWeek)
    {
        var firstWeekStart = WeekStartDayNumber(new DateOnly(date.Year, 1, 1), firstDayOfWeek);
        return new(date.Year, (date.DayNumber - firstWeekStart) / DaysPerWeek + 1);
    }

    public static int WeekCount(int year, DayOfWeek firstDayOfWeek) =>
        WeekFor(new DateOnly(year, 12, 31), firstDayOfWeek).Number;

    public static IReadOnlyList<DateOnly?> WeekDates(CalendarWeek week, DayOfWeek firstDayOfWeek) =>
        DatesStartingAt(WeekStartDayNumber(week, firstDayOfWeek), DaysPerWeek);

    public static CalendarWeek? ShiftWeek(CalendarWeek week, int direction, DayOfWeek firstDayOfWeek)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));

        var start = WeekStartDayNumber(week, firstDayOfWeek) + direction * DaysPerWeek;
        var end = start + DaysPerWeek - 1;
        if (end < DateOnly.MinValue.DayNumber || start > DateOnly.MaxValue.DayNumber) return null;

        var yearStart = new DateOnly(week.Year, 1, 1).DayNumber;
        var yearEnd = new DateOnly(week.Year, 12, 31).DayNumber;
        if (start <= yearEnd && end >= yearStart) return new(week.Year, week.Number + direction);

        // Select the new year's week at the entering edge of the row.
        var anchor = direction > 0 ? Math.Max(start, DateOnly.MinValue.DayNumber) :
            Math.Min(end, DateOnly.MaxValue.DayNumber);
        return WeekFor(DateOnly.FromDayNumber(anchor), firstDayOfWeek);
    }

    public static CalendarDayName GetDayName(DateOnly date)
    {
        if (date is { Month: 12, Day: 25 }) return CalendarDayName.Christmas;
        return date.Month == 4 && IsQingming(date) ? CalendarDayName.Qingming : CalendarDayName.None;
    }

    private static bool IsQingming(DateOnly date)
    {
        var yearIndex = date.Year - FirstQingmingYear;
        return yearIndex >= 0 && yearIndex < QingmingAprilDays.Length &&
            date.Day == QingmingAprilDays[yearIndex] - '0';
    }

    private static TileSizePreset? FindSize(GridSize size)
    {
        foreach (var preset in SizePresets)
            if (Bounds(preset).Size == size) return preset;
        return null;
    }

    private static DateOnly FirstOfMonth(DateOnly date) => new(date.Year, date.Month, 1);

    private static int WeekStartDayNumber(CalendarWeek week, DayOfWeek firstDayOfWeek)
    {
        if (week.Year is < 1 or > 9999 || week.Number < 1 || week.Number > WeekCount(week.Year, firstDayOfWeek))
            throw new ArgumentOutOfRangeException(nameof(week));

        return WeekStartDayNumber(new DateOnly(week.Year, 1, 1), firstDayOfWeek) + (week.Number - 1) * DaysPerWeek;
    }

    private static int WeekStartDayNumber(DateOnly date, DayOfWeek firstDayOfWeek)
    {
        if (!Enum.IsDefined(firstDayOfWeek)) throw new ArgumentOutOfRangeException(nameof(firstDayOfWeek));
        var leadingDays = ((int)date.DayOfWeek - (int)firstDayOfWeek + DaysPerWeek) % DaysPerWeek;
        return date.DayNumber - leadingDays;
    }

    private static IReadOnlyList<DateOnly?> DatesStartingAt(int start, int count)
    {
        var dates = new DateOnly?[count];
        for (var i = 0; i < count; i++)
        {
            var day = start + i;
            if (day >= DateOnly.MinValue.DayNumber && day <= DateOnly.MaxValue.DayNumber)
                dates[i] = DateOnly.FromDayNumber(day);
        }
        return dates;
    }
}
