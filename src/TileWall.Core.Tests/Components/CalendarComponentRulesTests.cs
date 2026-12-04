using TileWall.Core.Components;
using TileWall.Core.Entries;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Components;

public sealed class CalendarComponentRulesTests
{
    [Theory]
    [InlineData(1902, 6)]
    [InlineData(2023, 5)]
    [InlineData(2024, 4)]
    [InlineData(2026, 5)]
    [InlineData(2100, 5)]
    public void QingmingOccursOnTheSolarTermsLocalCalendarDate(int year, int aprilDay)
    {
        var date = new DateOnly(year, 4, aprilDay);
        Assert.Equal(CalendarDayName.Qingming, CalendarComponentRules.GetDayName(date));
        Assert.Equal(CalendarDayName.None, CalendarComponentRules.GetDayName(date.AddDays(-1)));
        Assert.Equal(CalendarDayName.None, CalendarComponentRules.GetDayName(date.AddDays(1)));
    }

    [Theory]
    [InlineData(12, 25, CalendarDayName.Christmas)]
    [InlineData(12, 24, CalendarDayName.None)]
    [InlineData(2, 29, CalendarDayName.None)]
    public void FixedAndOrdinaryDatesUseTheExpectedName(int month, int day, CalendarDayName expected) =>
        Assert.Equal(expected, CalendarComponentRules.GetDayName(new DateOnly(2024, month, day)));

    [Theory]
    [InlineData(DayOfWeek.Sunday, 28, 25)]
    [InlineData(DayOfWeek.Monday, 29, 26)]
    public void WeekAndSixRowMonthAlignToTheRequestedFirstDay(DayOfWeek firstDay, int januaryDay, int februaryDay)
    {
        var leapDay = new DateOnly(2024, 2, 29);
        var month = CalendarComponentRules.MonthDates(leapDay, firstDay);
        var week = CalendarComponentRules.WeekDates(leapDay, firstDay);

        Assert.Equal(42, month.Count);
        Assert.Equal(7, week.Count);
        Assert.Equal(new DateOnly(2024, 1, januaryDay), month[0]);
        Assert.Equal(new DateOnly(2024, 2, februaryDay), week[0]);
        Assert.Equal(29, month.Count(date => date?.Month == 2));
        Assert.Contains(leapDay, week);
        Assert.True(week[^1] > leapDay);
        Assert.Equal(3, month[^1]!.Value.Month);
    }

    [Fact]
    public void MonthAtCalendarRangeBoundaryRetainsItsGridWithBlankCells()
    {
        var first = CalendarComponentRules.MonthDates(DateOnly.MinValue, DayOfWeek.Sunday);
        var last = CalendarComponentRules.MonthDates(DateOnly.MaxValue, DayOfWeek.Sunday);
        Assert.Null(first[0]);
        Assert.Equal(DateOnly.MinValue, first[1]);
        Assert.Contains(DateOnly.MaxValue, last);
        Assert.Null(last[^1]);
    }

    [Theory]
    [InlineData(2024, DayOfWeek.Monday, 53, 30)]
    [InlineData(2024, DayOfWeek.Tuesday, 54, 31)]
    [InlineData(2025, DayOfWeek.Thursday, 53, 25)]
    public void WeekOfYearCountsTheRowsContainingJanuaryFirstThroughDecemberLast(
        int year, DayOfWeek firstDay, int expectedWeeks, int lastWeekStartDay)
    {
        var firstDate = new DateOnly(year, 1, 1);
        var lastDate = new DateOnly(year, 12, 31);
        var firstWeek = CalendarComponentRules.WeekFor(firstDate, firstDay);
        var lastWeek = CalendarComponentRules.WeekFor(lastDate, firstDay);
        var firstDates = CalendarComponentRules.WeekDates(firstWeek, firstDay);
        var lastDates = CalendarComponentRules.WeekDates(lastWeek, firstDay);

        Assert.Equal(new CalendarWeek(year, 1), firstWeek);
        Assert.Equal(new CalendarWeek(year, expectedWeeks), lastWeek);
        Assert.Equal(expectedWeeks, CalendarComponentRules.WeekCount(year, firstDay));
        Assert.Equal(firstDay, firstDates[0]!.Value.DayOfWeek);
        Assert.Contains(firstDate, firstDates);
        Assert.Equal(7, lastDates.Count);
        Assert.Equal(new DateOnly(year, 12, lastWeekStartDay), lastDates[0]);
        Assert.Contains(lastDate, lastDates);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CalendarComponentRules.WeekDates(new CalendarWeek(year, expectedWeeks + 1), firstDay));
    }

    [Fact]
    public void WeekNavigationMovesPastOverlappingYearRowsInBothDirections()
    {
        const DayOfWeek firstDay = DayOfWeek.Monday;
        var beforeOverlap = new CalendarWeek(2024, 52);

        var lastWeek = Assert.NotNull(CalendarComponentRules.ShiftWeek(beforeOverlap, 1, firstDay));
        Assert.Equal(new CalendarWeek(2024, 53), lastWeek);
        var afterOverlap = Assert.NotNull(CalendarComponentRules.ShiftWeek(lastWeek, 1, firstDay));
        Assert.Equal(new CalendarWeek(2025, 2), afterOverlap);
        Assert.Equal(new DateOnly(2025, 1, 6), CalendarComponentRules.WeekDates(afterOverlap, firstDay)[0]);

        var firstWeek = Assert.NotNull(CalendarComponentRules.ShiftWeek(afterOverlap, -1, firstDay));
        Assert.Equal(new CalendarWeek(2025, 1), firstWeek);
        Assert.Equal<DateOnly?>(CalendarComponentRules.WeekDates(lastWeek, firstDay),
            CalendarComponentRules.WeekDates(firstWeek, firstDay));
        Assert.Equal<CalendarWeek?>(beforeOverlap, CalendarComponentRules.ShiftWeek(firstWeek, -1, firstDay));
    }

    [Fact]
    public void WeekNavigationStopsAtTheCalendarRangeBoundaries()
    {
        const DayOfWeek firstDay = DayOfWeek.Sunday;
        var firstWeek = CalendarComponentRules.WeekFor(DateOnly.MinValue, firstDay);
        var lastWeek = CalendarComponentRules.WeekFor(DateOnly.MaxValue, firstDay);
        var firstDates = CalendarComponentRules.WeekDates(firstWeek, firstDay);
        var lastDates = CalendarComponentRules.WeekDates(lastWeek, firstDay);

        Assert.Null(firstDates[0]);
        Assert.Equal(DateOnly.MinValue, firstDates[1]);
        Assert.Equal(DateOnly.MaxValue, lastDates[^2]);
        Assert.Null(lastDates[^1]);
        Assert.Null(CalendarComponentRules.ShiftWeek(firstWeek, -1, firstDay));
        Assert.Null(CalendarComponentRules.ShiftWeek(lastWeek, 1, firstDay));
        Assert.Equal<CalendarWeek?>(firstWeek with { Number = 2 }, CalendarComponentRules.ShiftWeek(firstWeek, 1, firstDay));
        Assert.Equal<CalendarWeek?>(lastWeek with { Number = lastWeek.Number - 1 },
            CalendarComponentRules.ShiftWeek(lastWeek, -1, firstDay));
    }

    [Theory]
    [InlineData(TileSizePreset.Small, 1, 1)]
    [InlineData(TileSizePreset.Medium, 2, 2)]
    [InlineData(TileSizePreset.Wide, 4, 2)]
    [InlineData(TileSizePreset.Large, 4, 4)]
    [InlineData(TileSizePreset.ExtraLarge, 4, 6)]
    [InlineData(TileSizePreset.Calendar6x8, 6, 8)]
    public void AllCalendarSizesPassSharedValidation(TileSizePreset preset, int width, int height)
    {
        var calendar = new CalendarMember { Id = "calendar", LocalBounds = new(0, 0, width, height) };
        Assert.True(MemberSizeRules.IsValid(calendar));
        Assert.Equal(calendar.LocalBounds, CalendarComponentRules.Bounds(preset));
        Assert.Equal(preset, CalendarComponentRules.GetSize(calendar.LocalBounds.Size));
    }

    [Theory]
    [InlineData(TileSizePreset.ExtraLarge)]
    [InlineData(TileSizePreset.Calendar6x8)]
    public void DualCalendarSizesAreUnavailableForOrdinaryTilesAndCurrentClocks(TileSizePreset preset)
    {
        var bounds = CalendarComponentRules.Bounds(preset);
        Assert.True(CalendarComponentRules.IsDualCalendar(preset));
        Assert.False(MemberSizeRules.IsValid(new TileMember { Id = "tile", LocalBounds = bounds }));
        Assert.False(ClockComponentRules.IsCurrentSize(bounds.Size));
        Assert.Throws<ArgumentOutOfRangeException>(() => MemberSizeRules.TileBounds(preset));

        var wall = WallDocument.Empty(1, 8);
        var settings = wall.Settings with { DefaultTileSize = preset };
        Assert.Contains("SETTINGS_ENUM", WallLayoutEngine.Validate(wall with { Settings = settings }));
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(2, 4)]
    [InlineData(4, 3)]
    [InlineData(6, 7)]
    [InlineData(8, 1)]
    public void OtherRectanglesAreRejectedByTheAddAction(int width, int height)
    {
        var calendar = new CalendarMember { Id = "calendar", LocalBounds = new(0, 0, width, height) };
        var proposal = WallLayoutEngine.TryApply(WallDocument.Empty(1, 8),
            new AddMemberAction(0, calendar, null, NewGroupId: "group"), 1000, 1000);
        Assert.False(proposal.Success);
    }

    [Fact]
    public void ACalendarCannotHaveALaunchEntry()
    {
        var calendar = new CalendarMember
        {
            Id = "calendar", LocalBounds = new(0, 0, 4, 4),
            Entry = new("calendar", "Objects/calendar/entry.url", ManagedEntryKind.Url),
        };
        var proposal = WallLayoutEngine.TryApply(WallDocument.Empty(1, 8),
            new AddMemberAction(0, calendar, null, NewGroupId: "group"), 1000, 1000);
        Assert.False(proposal.Success);
        Assert.Contains("CALENDAR_COMPONENT", proposal.Detail);
    }

    [Theory]
    [InlineData("")]
    [InlineData("JapaneseLunarCalendar")]
    public void InvalidSecondaryCalendarIsRejected(string calendarId)
    {
        var calendar = new CalendarMember
        {
            Id = "calendar", LocalBounds = CalendarComponentRules.Bounds(TileSizePreset.ExtraLarge),
            SecondaryCalendar = calendarId,
        };
        var proposal = WallLayoutEngine.TryApply(WallDocument.Empty(1, 8),
            new AddMemberAction(0, calendar, null, NewGroupId: "group"), 1000, 1000);
        Assert.False(proposal.Success);
        Assert.Contains("CALENDAR_COMPONENT", proposal.Detail);
    }
}
