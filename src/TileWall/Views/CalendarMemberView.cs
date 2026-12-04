using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using TileWall.Core.Components;
using TileWall.Core.Settings;
using TileWall.Core.Wall;
using TileWall.Resources;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using Colors = Microsoft.UI.Colors;

namespace TileWall.Views;

internal readonly record struct CalendarBrowsePosition(DateOnly? SelectedDate);

internal sealed class CalendarBrowseSession
{
    private readonly Dictionary<string, CalendarBrowsePosition> _positions = new(StringComparer.Ordinal);

    internal event Action<string, CalendarBrowsePosition>? Changed;

    internal CalendarBrowsePosition PositionFor(string memberId) => _positions.GetValueOrDefault(memberId);

    internal void SetPosition(string memberId, CalendarBrowsePosition position)
    {
        if (position == PositionFor(memberId)) return;
        if (position == default) _positions.Remove(memberId);
        else _positions[memberId] = position;
        Changed?.Invoke(memberId, position);
    }

    internal void ResetExcept(string? keepMemberId)
    {
        if (_positions.Count == 0) return;
        foreach (var memberId in _positions.Keys.Where(id => id != keepMemberId).ToArray())
            SetPosition(memberId, default);
    }
}

internal sealed class CalendarMemberView : Grid
{
    private static readonly AccessibilitySettings Accessibility = new();
    private static readonly UISettings ColorsFromSystem = new();
    private static readonly SolidColorBrush Transparent = new(Colors.Transparent);
    private const int WeekLength = 7;
    private const int MonthRows = 6;
    private const int LastYear = 9999;
    private const double AdjacentMonthOpacity = 0.25;
    private const double DayRowHeight = 24;
    private const double DateGridInset = 7;
    private const double WeekdayGap = 4;
    private const double FixedDetailLineHeight = 17;
    private const double FixedCollisionLineHeight = 15;

    private readonly CalendarMember _member;
    private readonly WallMetrics _metrics;
    private readonly WallVisualStyle _style;
    private readonly TileSizePreset _size;
    private readonly bool _interactive;
    private readonly DayOfWeek _firstDayOfWeek;
    private readonly DateTimeFormatInfo _gregorianFormat;
    private readonly CalendarSecondaryDates? _secondaryDates;
    private readonly SolidColorBrush _ink = new(Colors.Black);
    private readonly SolidColorBrush _accent = new(Colors.Black);
    private readonly SolidColorBrush _accentInk = new(Colors.White);
    private readonly SolidColorBrush _inputError = new(Colors.Firebrick);
    private readonly SolidColorBrush _tileBackground = new(Colors.Transparent);
    private readonly List<(Button Button, DateField Field, int Direction)> _navigation = [];
    private readonly Dictionary<DateField, Button> _jumpButtons = [];
    private readonly List<DayCell> _days = [];
    private readonly List<(int Direction, DayCell[] Cells)> _surroundingWeeks = [];
    private readonly Button? _dragSurface;
    private readonly TextBlock? _date, _weekday, _dayName, _year, _month, _week;
    private DateOnly _today;
    private DateEditor? _editing;
    private Grid? _weekdayHeadings;
    private TextBlock? _rangeHint;
    private TextBlock? _secondaryHeading;
    private TextBlock? _secondaryTextMeasure;
    private Border? _dayNameBadge;

    private DayOfWeek FirstDayOfWeek => _firstDayOfWeek;
    private DateOnly SelectedDate => Position.SelectedDate ?? _today;
    private CalendarWeek DisplayedWeek => CalendarComponentRules.WeekFor(SelectedDate, FirstDayOfWeek);
    private bool IsDualCalendar => CalendarComponentRules.IsDualCalendar(_size);
    private bool UsesFixedSecondaryText => _size == TileSizePreset.Calendar6x8;
    private double FontSizeIncrease => UsesFixedSecondaryText ? 2 : 0;
    private double GridFontSize => 16 + FontSizeIncrease;
    private double SecondaryFontSize => UsesFixedSecondaryText ? 14 : 10;

    internal CalendarMemberView(CalendarMember member, WallMetrics metrics, WallVisualStyle style, bool interactive,
        bool canDrag, DateOnly today, CalendarBrowsePosition position)
    {
        _member = member;
        _metrics = metrics;
        _style = style;
        _interactive = interactive;
        _today = today;
        Position = position;
        _size = CalendarComponentRules.GetSize(member.LocalBounds.Size);
        _firstDayOfWeek = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        var culture = CultureInfo.GetCultureInfo(WallLanguages.ResolveTag(ProductStrings.Language));
        _gregorianFormat = GetGregorianFormat(culture);
        if (IsDualCalendar)
            _secondaryDates = CalendarSecondaryDates.Create(member.SecondaryCalendar, culture);
        Language = culture.Name;
        FlowDirection = culture.TextInfo.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        Width = metrics.WidthOf(member.LocalBounds.Width);
        Height = metrics.HeightOf(member.LocalBounds.Height);
        CornerRadius = WallCornerStyle.TileCorners(style);
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, Width, Height) };
        Background = _tileBackground;
        IsHitTestVisible = interactive;

        if (canDrag)
        {
            var gripBody = new Grid { CornerRadius = CornerRadius, Background = Transparent };
            _dragSurface = new Button
            {
                Content = gripBody, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                CornerRadius = CornerRadius, HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch, Background = Transparent,
            };
            AutomationProperties.SetAutomationId(_dragSurface, $"member-{member.Id}");
            AutomationProperties.SetName(_dragSurface, ProductStrings.Get("Wall.Calendar"));
            DragInteraction = WallMemberVisualFactory.ConfigureInteraction(_dragSurface, gripBody, CornerRadius);
            Children.Add(_dragSurface);
        }

        switch (_size)
        {
            case TileSizePreset.Small:
                _date = Label(16);
                Children.Add(BuildCalendarGraphic(_date));
                break;
            case TileSizePreset.Medium:
                _year = Label(12);
                _date = Label(36);
                _weekday = Label(12);
                _dayName = Label(12);
                Children.Add(BuildMedium(_year, _date, _weekday, _dayName));
                break;
            default:
                _year = Label(GridFontSize);
                _month = Label(GridFontSize);
                _week = Label(GridFontSize);
                Children.Add(BuildGrid(BuildHeading(_year, _month, _week)));
                break;
        }

        ActualThemeChanged += (_, _) => RefreshAppearance();
        if (_interactive) Unloaded += (_, _) => EndDateEdit();
        RefreshAppearance();
        UpdateDisplay();
    }

    internal WallMemberVisualFactory.ButtonInteraction? DragInteraction { get; }
    internal CalendarBrowsePosition Position { get; private set; }
    internal event Action<CalendarBrowsePosition>? PositionChanged;

    internal bool FocusDragSurface() => _dragSurface?.Focus(FocusState.Programmatic) == true;

    internal static DateOnly LocalDate(DateTimeOffset instant) => DateOnly.FromDateTime(instant.ToLocalTime().DateTime);

    internal CalendarMemberView CloneForDrag() => new(_member, _metrics, _style, interactive: false, canDrag: false, _today, Position);

    internal static bool ContainsInput(DependencyObject? source)
    {
        Control? control = null;
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is CalendarMemberView calendar)
                return control is not null && !ReferenceEquals(control, calendar._dragSurface);
            if (node is Button or TextBox) control = (Control)node;
        }
        return false;
    }

    internal static string? SourceMemberId(DependencyObject? source)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is CalendarMemberView calendar) return calendar._member.Id;
        return null;
    }

    internal void RefreshDate(DateOnly today)
    {
        if (today == _today) return;
        _today = today;
        UpdateDisplay();
    }

    internal void SetPosition(CalendarBrowsePosition position)
    {
        if (position == Position) return;
        Position = position;
        UpdateDisplay();
    }

    internal void EndDateEdit(bool restoreFocus = false)
    {
        if (_editing is not { } editor) return;
        _editing = null;
        ShowRangeHint();
        editor.Button.Visibility = Visibility.Visible;
        if (restoreFocus) editor.Button.Focus(FocusState.Programmatic);
        editor.Input.Visibility = Visibility.Collapsed;
    }

    private void ChangePosition(CalendarBrowsePosition position)
    {
        if (position == Position) return;
        SetPosition(position);
        PositionChanged?.Invoke(position);
    }

    internal void RefreshAppearance()
    {
        var contrast = Accessibility.HighContrast;
        var dark = ActualTheme == ElementTheme.Dark;
        var background = MemberBackgroundRules.GetColor(_member.Visual, dark);
        _tileBackground.Color = contrast ? ColorsFromSystem.GetColorValue(UIColorType.Background) :
            Color.FromArgb((byte)Math.Round(background.A * background.Opacity), background.R, background.G, background.B);
        _ink.Color = contrast ? ColorsFromSystem.GetColorValue(UIColorType.Foreground) :
            _member.Visual.BackgroundMode == MemberBackgroundMode.Color ? ContrastingInk(_tileBackground.Color) :
            dark ? Colors.White : Colors.Black;
        _accent.Color = contrast ? _ink.Color : WallSurface.SystemAccentColor();
        _accentInk.Color = contrast ? _tileBackground.Color : ContrastingInk(_accent.Color);
        _inputError.Color = contrast ? _ink.Color : dark ? Colors.LightCoral : Colors.Firebrick;
    }

    private static DateTimeFormatInfo GetGregorianFormat(CultureInfo culture)
    {
        if (culture.Calendar is GregorianCalendar) return culture.DateTimeFormat;
        if (culture.OptionalCalendars.FirstOrDefault(calendar => calendar is GregorianCalendar) is not { } gregorian)
            return DateTimeFormatInfo.InvariantInfo;
        var format = (DateTimeFormatInfo)culture.DateTimeFormat.Clone();
        format.Calendar = gregorian;
        return format;
    }

    private static Color ContrastingInk(Color color) =>
        (color.R * 299 + color.G * 587 + color.B * 114) > 149_000 ? Colors.Black : Colors.White;

    private Grid BuildCalendarGraphic(TextBlock? day = null)
    {
        var smallIcon = day is null;
        var graphic = new Grid
        {
            Width = smallIcon ? 14 : 33, Height = smallIcon ? 12 : 31,
            Margin = new Thickness(0, 2, 0, 0), IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        graphic.RowDefinitions.Add(new() { Height = new GridLength(smallIcon ? 4 : 8) });
        graphic.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var outline = new Border
        {
            BorderBrush = _ink, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(smallIcon ? Math.Min(2, WallCornerStyle.Radius(_style)) : WallCornerStyle.Radius(_style)),
        };
        SetRowSpan(outline, 2);
        graphic.Children.Add(outline);
        graphic.Children.Add(new Border { Background = _ink, Height = 1, VerticalAlignment = VerticalAlignment.Bottom });
        var rings = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = smallIcon ? 4 : 13, Margin = new Thickness(0, -3, 0, 0),
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center,
        };
        for (var index = 0; index < 2; index++)
            rings.Children.Add(new Border { Background = _ink, Width = smallIcon ? 1 : 2, Height = smallIcon ? 4 : 6 });
        graphic.Children.Add(rings);
        if (day is not null)
        {
            SetRow(day, 1);
            graphic.Children.Add(day);
        }
        return graphic;
    }

    private StackPanel BuildMedium(TextBlock year, TextBlock date, TextBlock weekday, TextBlock dayName)
    {
        date.HorizontalAlignment = HorizontalAlignment.Right;
        date.Margin = new Thickness(6, 0, 6, 0);
        year.HorizontalAlignment = HorizontalAlignment.Right;
        weekday.HorizontalAlignment = HorizontalAlignment.Right;
        weekday.Margin = new Thickness(0, 0, 6, 0);
        var graphic = BuildCalendarGraphic();
        graphic.HorizontalAlignment = HorizontalAlignment.Left;
        var yearLine = new Grid
        {
            Margin = new Thickness(6, 0, 6, 0),
            Children = { graphic, year },
        };
        dayName.Foreground = _accentInk;
        _dayNameBadge = new Border
        {
            Child = dayName, Background = _accent, CornerRadius = WallCornerStyle.Corners(_style),
            Padding = new Thickness(2, 0, 2, 0), Margin = new Thickness(3, 0, 1, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        return new StackPanel
        {
            IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                yearLine, date, new Grid { Height = 18, Children = { weekday, _dayNameBadge } },
            },
        };
    }

    private Grid BuildGrid(Grid heading)
    {
        var fullMonth = ShowsFullMonth;
        var dualCalendar = IsDualCalendar;
        var fontSizeIncrease = FontSizeIncrease;
        var horizontalInset = DateGridInset + fontSizeIncrease;
        var verticalInset = dualCalendar ? 8 + fontSizeIncrease : 0;
        var headingHeight = 24 + fontSizeIncrease;
        var secondaryHeadingHeight = dualCalendar ? SecondaryFontSize + 4 : 0;
        var weekdaysHeight = 16 + fontSizeIncrease;
        var dualWeekdayGap = dualCalendar ? 5 : 0;
        var days = new Grid
        {
            Margin = new Thickness(horizontalInset, verticalInset, horizontalInset, verticalInset),
            VerticalAlignment = VerticalAlignment.Center,
        };
        days.RowDefinitions.Add(new() { Height = new GridLength(headingHeight) });
        var weekdaysRow = dualCalendar ? 2 : 1;
        if (dualCalendar)
        {
            days.RowDefinitions.Add(new() { Height = new GridLength(secondaryHeadingHeight) });
            _secondaryHeading = Label(SecondaryFontSize);
            _secondaryHeading.Opacity = 0.88;
            var secondaryHeading = FitDateText(_secondaryHeading, secondaryHeadingHeight);
            secondaryHeading.MaxWidth = Math.Max(0, Width - 2 * horizontalInset);
            SetColumnSpan(secondaryHeading, WeekLength);
            AddAt(days, secondaryHeading, 1, 0);
        }
        days.RowDefinitions.Add(new() { Height = new GridLength(weekdaysHeight) });
        if (dualCalendar)
            days.RowDefinitions.Add(new() { Height = new GridLength(dualWeekdayGap) });
        if (!fullMonth)
        {
            days.RowDefinitions.Add(new() { Height = new GridLength(WeekdayGap) });
            days.RowDefinitions.Add(new() { Height = new GridLength(DayRowHeight / 2) });
        }
        var dateRows = fullMonth ? MonthRows : 1;
        var dateRowHeight = dualCalendar ? Math.Max(0,
            (Height - 2 * verticalInset - headingHeight - secondaryHeadingHeight - weekdaysHeight - dualWeekdayGap) / MonthRows)
            : DayRowHeight;
        for (var row = 0; row < dateRows; row++)
            days.RowDefinitions.Add(new() { Height = new GridLength(dateRowHeight) });
        if (!fullMonth) days.RowDefinitions.Add(new() { Height = new GridLength(DayRowHeight / 2) });

        SetColumnSpan(heading, WeekLength);
        days.Children.Add(heading);

        var weekdays = new Grid();
        var shortestNamesAreDistinct = _gregorianFormat.ShortestDayNames.Distinct(StringComparer.Ordinal).Count() == WeekLength;
        for (var column = 0; column < WeekLength; column++)
        {
            days.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            weekdays.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            var weekday = (DayOfWeek)(((int)FirstDayOfWeek + column) % WeekLength);
            var label = Label(10 + fontSizeIncrease);
            label.Text = shortestNamesAreDistinct ? _gregorianFormat.GetShortestDayName(weekday)
                : _gregorianFormat.GetAbbreviatedDayName(weekday);
            label.Opacity = 0.82;
            AddAt(weekdays, label, 0, column);
        }
        SetColumnSpan(weekdays, WeekLength);
        AddAt(days, weekdays, weekdaysRow, 0);
        if (_interactive)
        {
            _weekdayHeadings = weekdays;
            _rangeHint = Label(10 + fontSizeIncrease);
            _rangeHint.Foreground = _inputError;
            _rangeHint.Visibility = Visibility.Collapsed;
            SetColumnSpan(_rangeHint, WeekLength);
            AddAt(days, _rangeHint, weekdaysRow, 0);
        }

        var firstDateRow = dualCalendar || !fullMonth ? 4 : 2;
        if (!fullMonth)
        {
            AddSurroundingWeek(days, firstDateRow - 1, -1);
            AddSurroundingWeek(days, firstDateRow + 1, 1);
        }
        for (var index = 0; index < dateRows * WeekLength; index++)
        {
            var number = Label(GridFontSize);
            var secondary = dualCalendar ? Label(SecondaryFontSize) : null;
            var dayName = dualCalendar ? Label(SecondaryFontSize) : null;
            RowDefinition? datePadding = null;
            var marker = secondary is not null && dayName is not null
                ? DayMarker(BuildDualDate(number, secondary, dayName, dateRowHeight, out datePadding), dualCalendar: true)
                : DayMarker(number);
            var cell = new DayCell(marker, number, _interactive ? SmallButton(marker) : null, secondary, dayName, datePadding);
            if (cell.Button is { } button)
            {
                if (dualCalendar)
                {
                    button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    button.VerticalContentAlignment = VerticalAlignment.Stretch;
                }
                AutomationProperties.SetAutomationId(button, $"calendar-day-{_member.Id}-{index}");
                button.Click += (_, _) => { if (cell.Date is { } date) SelectDate(date); };
            }
            _days.Add(cell);
            AddAt(days, cell.Button is { } input ? input : marker, firstDateRow + index / WeekLength, index % WeekLength);
        }
        return days;
    }

    private void AddSurroundingWeek(Grid days, int row, int direction)
    {
        var width = Math.Max(0, Width - 2 * DateGridInset);
        var halfHeight = DayRowHeight / 2;
        var viewport = new Canvas
        {
            Width = width, Height = halfHeight, IsHitTestVisible = false,
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, halfHeight) },
        };
        var week = new Grid { Width = width, Height = DayRowHeight };
        Canvas.SetTop(week, direction < 0 ? -halfHeight : 0);
        viewport.Children.Add(week);
        SetColumnSpan(viewport, WeekLength);
        AddAt(days, viewport, row, 0);

        var cells = new DayCell[WeekLength];
        for (var column = 0; column < WeekLength; column++)
        {
            week.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            var number = Label(GridFontSize);
            var marker = DayMarker(number);
            cells[column] = new DayCell(marker, number, null);
            AddAt(week, marker, 0, column);
        }
        _surroundingWeeks.Add((direction, cells));
    }

    private bool ShowsFullMonth => _size == TileSizePreset.Large || IsDualCalendar;

    private Border DayMarker(FrameworkElement content, bool dualCalendar = false) => new()
    {
        Child = content, Width = dualCalendar ? double.NaN : 24,
        Height = dualCalendar ? double.NaN : 22, IsHitTestVisible = false,
        Margin = dualCalendar ? new Thickness(0, 1, 0, 1) : new Thickness(0),
        CornerRadius = WallCornerStyle.Corners(_style), BorderThickness = new Thickness(1),
    };

    private Grid BuildDualDate(TextBlock number, TextBlock secondary, TextBlock dayName, double rowHeight,
        out RowDefinition? fixedDatePadding)
    {
        var contentHeight = Math.Max(0, rowHeight - 4); // Border and vertical margin.
        var numberHeight = 18 + FontSizeIncrease;
        var secondaryHeight = UsesFixedSecondaryText ? FixedDetailLineHeight : 12;
        var hasSecondaryDates = _secondaryDates is { UsesGregorianMonthDays: false };
        var topPadding = Math.Max(0, (contentHeight - numberHeight - (hasSecondaryDates ? secondaryHeight : 0)) / 2);
        var detailsHeight = Math.Max(0, contentHeight - topPadding - numberHeight);
        var date = new Grid();
        var padding = new RowDefinition { Height = new GridLength(topPadding) };
        date.RowDefinitions.Add(padding);
        fixedDatePadding = UsesFixedSecondaryText ? padding : null;
        date.RowDefinitions.Add(new() { Height = new GridLength(numberHeight) });
        date.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        number.LineHeight = numberHeight;
        number.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        AddAt(date, number, 1, 0);
        if (UsesFixedSecondaryText)
        {
            secondary.TextTrimming = dayName.TextTrimming = TextTrimming.None;
            secondary.LineStackingStrategy = dayName.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            secondary.LineHeight = FixedDetailLineHeight;
            dayName.LineHeight = FixedCollisionLineHeight;
            AddAt(date, new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Top,
                Children = { secondary, dayName },
            }, 2, 0);
            return date;
        }

        var details = new Grid();
        details.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        details.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var secondaryText = FitDateText(secondary, secondaryHeight);
        secondaryText.VerticalAlignment = VerticalAlignment.Top;
        AddAt(details, secondaryText, 0, 0);
        AddAt(details, FitDateText(dayName, Math.Min(secondaryHeight, detailsHeight / 2)), 1, 0);
        AddAt(date, details, 2, 0);
        return date;
    }

    private static Viewbox FitDateText(TextBlock label, double maxHeight = 10)
    {
        label.TextTrimming = TextTrimming.None;
        return new Viewbox { Child = label, MaxHeight = maxHeight, StretchDirection = StretchDirection.DownOnly };
    }

    private string FitFixedSecondaryText(string full, string? abbreviation = null, string? compact = null)
    {
        var width = Math.Floor((Width - 2 * (DateGridInset + FontSizeIncrease)) / WeekLength) - 2;
        if (Fits(full)) return full;
        if (abbreviation is not null && abbreviation != full && Fits(abbreviation)) return abbreviation;
        if (compact is not null && compact != full && compact != abbreviation && Fits(compact)) return compact;

        var text = compact ?? abbreviation ?? full;
        var starts = StringInfo.ParseCombiningCharacters(text);
        for (var index = starts.Length - 1; index > 0; index--)
        {
            var shortened = text[..starts[index]].TrimEnd(' ', '.', '…') + "…";
            if (Fits(shortened)) return shortened;
        }
        return Fits("…") ? "…" : string.Empty;

        bool Fits(string text)
        {
            var label = _secondaryTextMeasure ??= Label(SecondaryFontSize);
            label.Language = Language;
            label.Text = text;
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return label.DesiredSize.Width <= width;
        }
    }

    private Grid BuildHeading(TextBlock year, TextBlock month, TextBlock week)
    {
        var dualCalendar = IsDualCalendar;
        var heading = new Grid
        {
            HorizontalAlignment = dualCalendar ? HorizontalAlignment.Stretch : HorizontalAlignment.Center,
            FlowDirection = FlowDirection.LeftToRight,
        };
        var space = dualCalendar ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        GridLength[] widths = [new(18 + FontSizeIncrease), new(13 + FontSizeIncrease), space,
            GridLength.Auto, space, new(13 + FontSizeIncrease), new(18 + FontSizeIncrease)];
        foreach (var width in widths) heading.ColumnDefinitions.Add(new() { Width = width });

        var date = new Grid();
        int[] dateWidths = dualCalendar ? [36, 6, 20, 6, 6, 20, 16, 6] : [36, 7, 23, 7, 7, 22, 18, 7];
        foreach (var width in dateWidths)
            date.ColumnDefinitions.Add(new() { Width = new GridLength(width + FontSizeIncrease) });
        AddHeadingField(date, year, DateField.Year, 0);
        AddHeadingField(date, month, DateField.Month, 2);
        AddHeadingField(date, week, DateField.Week, 5);
        var weekStepper = new Grid();
        weekStepper.RowDefinitions.Add(new());
        weekStepper.RowDefinitions.Add(new());
        AddAt(weekStepper, Navigation(DateField.Week, 1, WeekChevron(up: true)), 0, 0);
        AddAt(weekStepper, Navigation(DateField.Week, -1, WeekChevron(up: false)), 1, 0);
        AddAt(date, weekStepper, 0, 6);
        foreach (var (column, glyph) in new[] { (1, "-"), (3, "-"), (4, "("), (7, ")") })
        {
            var separator = Label(GridFontSize);
            separator.Text = glyph;
            AddAt(date, separator, 0, column);
        }

        AddAt(heading, Navigation(DateField.Year, -1, "<<"), 0, 0);
        AddAt(heading, Navigation(DateField.Month, -1, "<"), 0, 1);
        AddAt(heading, date, 0, 3);
        AddAt(heading, Navigation(DateField.Month, 1, ">"), 0, 5);
        AddAt(heading, Navigation(DateField.Year, 1, ">>"), 0, 6);
        return heading;
    }

    private Polyline WeekChevron(bool up) => new()
    {
        Points = new PointCollection { new(1, up ? 4.5 : 1.5), new(5, up ? 1 : 5), new(9, up ? 4.5 : 1.5) },
        Width = 10, Height = 6, Stroke = _ink, StrokeThickness = 1.5,
        StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false, RenderTransform = new TranslateTransform { Y = up ? 3 : -3 },
    };

    private void AddHeadingField(Grid heading, TextBlock label, DateField field, int column)
    {
        if (!_interactive)
        {
            AddAt(heading, label, 0, column);
            return;
        }

        var name = ProductStrings.Get($"Calendar.{field}");
        var button = SmallButton(label);
        AutomationProperties.SetAutomationId(button, $"calendar-jump-{field}-{_member.Id}");
        ActionIcon.SetTip(button, $"{ProductStrings.Get("Calendar.Jump")} · {name}");
        _jumpButtons.Add(field, button);

        var input = new TextBox
        {
            Visibility = Visibility.Collapsed, MaxLength = field == DateField.Year ? 4 : 2,
            MinWidth = 0, MinHeight = 0, Padding = new Thickness(1, 0, 1, 0), BorderThickness = new Thickness(1),
            TextAlignment = TextAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            FontFamily = ClockMemberView.ClockFont, FontSize = GridFontSize, FontWeight = FontWeights.Light,
            InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Number } } },
        };
        AutomationProperties.SetAutomationId(input, $"calendar-jump-input-{field}-{_member.Id}");
        AutomationProperties.SetName(input, name);
        var editor = new DateEditor(field, button, input);
        button.Click += (_, _) => BeginDateEdit(editor);
        input.LostFocus += (_, _) => { if (ReferenceEquals(_editing, editor)) EndDateEdit(); };
        input.TextChanged += (_, _) =>
        {
            input.ClearValue(Control.BorderBrushProperty);
            AutomationProperties.SetHelpText(input, string.Empty);
            ShowRangeHint();
        };
        input.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) ApplyDateEdit(editor);
            else if (e.Key == VirtualKey.Escape) EndDateEdit(restoreFocus: true);
            else return;
            e.Handled = true;
        };
        AddAt(heading, button, 0, column);
        AddAt(heading, input, 0, column);
    }

    private FrameworkElement Navigation(DateField field, int direction, string glyph)
    {
        var icon = Label(GridFontSize);
        icon.LineHeight = GridFontSize;
        icon.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        icon.Text = glyph;
        return Navigation(field, direction, icon);
    }

    private FrameworkElement Navigation(DateField field, int direction, FrameworkElement icon)
    {
        if (!_interactive) return icon;

        var action = $"{(direction < 0 ? "Previous" : "Next")}{field}";
        var button = SmallButton(icon);
        var description = ProductStrings.Get($"Calendar.{action}");
        AutomationProperties.SetAutomationId(button, $"calendar-{action}-{_member.Id}");
        AutomationProperties.SetName(button, description);
        ActionIcon.SetTip(button, description);
        button.Click += (_, _) =>
        {
            if (ShiftDate(field, direction) is { } date) SelectDate(date);
        };
        _navigation.Add((button, field, direction));
        return button;
    }

    private void BeginDateEdit(DateEditor editor)
    {
        EndDateEdit();
        var current = SelectedDate;
        var input = editor.Input;
        input.ClearValue(Control.BorderBrushProperty);
        AutomationProperties.SetHelpText(input, string.Empty);
        input.Text = editor.Field switch
        {
            DateField.Year => current.Year.ToString("D4", CultureInfo.InvariantCulture),
            DateField.Month => current.Month.ToString("D2", CultureInfo.InvariantCulture),
            _ => DisplayedWeek.Number.ToString("D2", CultureInfo.InvariantCulture),
        };
        _editing = editor;
        input.Visibility = Visibility.Visible;
        if (!input.Focus(FocusState.Programmatic))
        {
            EndDateEdit();
            return;
        }
        editor.Button.Visibility = Visibility.Collapsed;
        input.SelectAll();
    }

    private void ApplyDateEdit(DateEditor editor)
    {
        var current = SelectedDate;
        var maximum = editor.Field switch
        {
            DateField.Year => LastYear,
            DateField.Month => 12,
            _ => CalendarComponentRules.WeekCount(current.Year, FirstDayOfWeek),
        };
        if (!int.TryParse(editor.Input.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number < 1 || number > maximum)
        {
            var message = ProductStrings.Get($"Calendar.Invalid{editor.Field}");
            if (editor.Field == DateField.Week) message = string.Format(CultureInfo.CurrentCulture, message, maximum);
            editor.Input.BorderBrush = _inputError;
            AutomationProperties.SetHelpText(editor.Input, message);
            ShowRangeHint(maximum);
            editor.Input.SelectAll();
            return;
        }

        var target = editor.Field switch
        {
            DateField.Year => current.AddYears(number - current.Year),
            DateField.Month => current.AddMonths(number - current.Month),
            _ => DateForWeek(new(current.Year, number)),
        };
        EndDateEdit(restoreFocus: true);
        SelectDate(target);
    }

    private void ShowRangeHint(int? maximum = null)
    {
        if (_rangeHint is not { } hint || _weekdayHeadings is not { } weekdays) return;
        weekdays.Visibility = maximum is null ? Visibility.Visible : Visibility.Collapsed;
        hint.Text = maximum is { } value ? $"1–{value}" : string.Empty;
        hint.Visibility = maximum is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private Button SmallButton(FrameworkElement content) => new()
    {
        Content = content, Background = Transparent, BorderBrush = Transparent, BorderThickness = new Thickness(0),
        Padding = new Thickness(0), MinWidth = 0, MinHeight = 0, CornerRadius = WallCornerStyle.Corners(_style),
        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
    };

    private TextBlock Label(double size)
    {
        var label = new TextBlock
        {
            FontFamily = ClockMemberView.ClockFont, FontSize = size, FontWeight = FontWeights.Light,
            Foreground = _ink, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false,
        };
        Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
        return label;
    }

    private static void AddAt(Grid grid, FrameworkElement element, int row, int column)
    {
        SetRow(element, row);
        SetColumn(element, column);
        grid.Children.Add(element);
    }

    private DateOnly? ShiftDate(DateField field, int direction)
    {
        var current = SelectedDate;
        if (field == DateField.Week)
        {
            if (CalendarComponentRules.ShiftWeek(DisplayedWeek, direction, FirstDayOfWeek) is not { } week) return null;
            var dayNumber = current.DayNumber + direction * WeekLength;
            return dayNumber >= DateOnly.MinValue.DayNumber && dayNumber <= DateOnly.MaxValue.DayNumber
                ? DateOnly.FromDayNumber(dayNumber) : DateForWeek(week);
        }
        var months = field == DateField.Year ? direction * 12 : direction;
        return CanMoveMonth(current, months) ? current.AddMonths(months) : null;
    }

    private DateOnly DateForWeek(CalendarWeek week)
    {
        var dates = CalendarComponentRules.WeekDates(week, FirstDayOfWeek);
        var weekdayColumn = ((int)SelectedDate.DayOfWeek - (int)FirstDayOfWeek + WeekLength) % WeekLength;
        var closestColumn = Enumerable.Range(0, WeekLength)
            .Where(column => dates[column]?.Year == week.Year)
            .MinBy(column => Math.Abs(column - weekdayColumn));
        return dates[closestColumn]!.Value;
    }

    private void SelectDate(DateOnly date) =>
        ChangePosition(new(date == _today ? null : date));

    private static bool CanMoveMonth(DateOnly month, int delta) =>
        ((month.Year - 1) * 12 + month.Month - 1 + delta) is >= 0 and < (LastYear * 12);

    private void UpdateDisplay()
    {
        if (_date is not null)
        {
            _date.Text = _today.ToString(_size == TileSizePreset.Small ? "%d" : "M-d", _gregorianFormat);
            if (_year is not null) _year.Text = _today.ToString("yyyy", _gregorianFormat);
            if (_weekday is { } weekday && _dayName is { } dayName && _dayNameBadge is { } badge)
                UpdateMediumDayName(weekday, dayName, badge);
            return;
        }

        var fullMonth = ShowsFullMonth;
        var selected = SelectedDate;
        var week = DisplayedWeek;
        var dates = fullMonth ? CalendarComponentRules.MonthDates(selected, FirstDayOfWeek) :
            CalendarComponentRules.WeekDates(week, FirstDayOfWeek);
        SetHeading(_year!, DateField.Year, selected.ToString("yyyy", _gregorianFormat));
        SetHeading(_month!, DateField.Month, selected.ToString("MM", _gregorianFormat));
        SetHeading(_week!, DateField.Week, week.Number.ToString("D2", CultureInfo.InvariantCulture));
        foreach (var (button, field, direction) in _navigation)
            button.IsEnabled = ShiftDate(field, direction) is not null;
        foreach (var (direction, cells) in _surroundingWeeks)
        {
            var neighboringDates = CalendarComponentRules.ShiftWeek(week, direction, FirstDayOfWeek) is { } neighbor
                ? CalendarComponentRules.WeekDates(neighbor, FirstDayOfWeek) : null;
            for (var index = 0; index < cells.Length; index++)
                UpdateDayCell(cells[index], neighboringDates?[index], selected, surrounding: true);
        }
        string? firstPeriod = null, lastPeriod = null;
        for (var index = 0; index < _days.Count; index++)
        {
            var day = dates[index];
            var alternate = day is { } date ? _secondaryDates?.Format(date) : null;
            UpdateDayCell(_days[index], day, selected, surrounding: false, alternate);
            if (UsesFixedSecondaryText && (index + 1) % WeekLength == 0)
            {
                // A two-label day uses both detail lines. Shift its whole week together.
                var weekStart = index + 1 - WeekLength;
                var collision = Enumerable.Range(weekStart, WeekLength)
                    .Any(dayIndex => _days[dayIndex].DayName?.Visibility == Visibility.Visible);
                for (var dayIndex = weekStart; dayIndex <= index; dayIndex++)
                    _days[dayIndex].SetFixedPadding(collision);
            }
            if (alternate is { } formatted && day?.Month == selected.Month)
            {
                firstPeriod ??= formatted.HeadingPeriod;
                lastPeriod = formatted.HeadingPeriod;
            }
        }
        if (_secondaryHeading is { } heading)
            heading.Text = _secondaryDates?.FormatHeading(firstPeriod, lastPeriod) ?? string.Empty;
    }

    private void UpdateDayCell(DayCell cell, DateOnly? date, DateOnly selected, bool surrounding,
        CalendarSecondaryDate? alternate = null)
    {
        cell.Date = date;
        cell.Number.Text = date?.ToString("%d", _gregorianFormat) ?? string.Empty;
        var isToday = date == _today;
        var isSelected = date == selected;
        cell.Marker.Background = isToday ? _accent : Transparent;
        var selectionInk = isToday ? _accentInk : _ink;
        cell.Marker.BorderBrush = isSelected ? selectionInk : Transparent;
        cell.Number.Foreground = isToday ? _accentInk : _ink;
        var opacity = date?.Month != selected.Month ? AdjacentMonthOpacity : surrounding ? 0.62 : 1;
        cell.Number.Opacity = isToday || isSelected ? 1 : opacity;
        string? secondaryDescription = null;
        if (cell.Secondary is { } secondary && cell.DayName is { } dayName)
        {
            var name = date is { } namedDay
                ? CalendarInlineNames.GetName(namedDay, _secondaryDates?.UsesChineseLunar == true, Language,
                    abbreviateEastAsianHolidays: UsesFixedSecondaryText)
                : null;
            var displayName = name?.Text;
            var showBoth = name is not null && alternate?.StartsMonth == true;
            var alternateText = alternate?.Text;
            string? alternateTip = null;
            if (UsesFixedSecondaryText)
            {
                if (name is { } eventName)
                    displayName = FitFixedSecondaryText(eventName.Full, eventName.Abbreviation);
                if ((showBoth || name is null) && alternate is { Text: { } alternateLabel } alternateDay)
                {
                    var full = alternateDay.StartsMonth ? alternateDay.HeadingPeriod : alternateLabel;
                    alternateText = FitFixedSecondaryText(full, alternateLabel, alternateDay.CompactMonth);
                    if (alternateText != full) alternateTip = alternateDay.StartsMonth ? full : alternateDay.Description;
                }
                // An era-only cell centers the day number and has half the remaining space below it.
                secondary.LineHeight = showBoth || _secondaryDates?.UsesGregorianMonthDays != false
                    ? FixedCollisionLineHeight : FixedDetailLineHeight;
            }
            secondary.Text = (showBoth ? alternateText : displayName ?? alternateText) ?? string.Empty;
            dayName.Text = (showBoth ? displayName : null) ?? string.Empty;
            secondary.Visibility = secondary.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            dayName.Visibility = showBoth ? Visibility.Visible : Visibility.Collapsed;
            secondaryDescription = alternate is { } formatted && name is { } named
                ? $"{named.Full}, {formatted.Description}" : name?.Full ?? alternate?.Description;
            if (cell.Button is { } dayButton)
            {
                var eventTip = name is { } shortName && displayName != shortName.Full ? shortName.Full : null;
                var tip = alternateTip is not null && eventTip is not null ? $"{alternateTip} · {eventTip}" : alternateTip ?? eventTip;
                ActionIcon.SetTip(dayButton, tip);
            }
            secondary.Foreground = cell.Number.Foreground;
            secondary.Opacity = cell.Number.Opacity * (name is not null && !showBoth || isToday ? 1 : 0.78);
            dayName.Foreground = cell.Number.Foreground;
            dayName.Opacity = cell.Number.Opacity;
        }
        if (cell.Button is not { } button) return;
        button.IsEnabled = date is not null;
        var primaryDescription = date?.ToString("D", _gregorianFormat) ?? string.Empty;
        AutomationProperties.SetName(button, string.IsNullOrEmpty(secondaryDescription) ? primaryDescription :
            $"{primaryDescription}, {secondaryDescription}");
        var status = isToday ? ProductStrings.Get("Calendar.Today") : string.Empty;
        if (isSelected)
        {
            var selectedText = ProductStrings.Get("Calendar.Selected");
            status = isToday ? $"{status}, {selectedText}" : selectedText;
        }
        AutomationProperties.SetItemStatus(button, status);
    }

    private void UpdateMediumDayName(TextBlock weekday, TextBlock dayName, Border badge)
    {
        weekday.Text = _gregorianFormat.GetAbbreviatedDayName(_today.DayOfWeek);
        weekday.Visibility = Visibility.Visible;
        dayName.Text = CalendarComponentRules.GetDayName(_today) switch
        {
            CalendarDayName.Qingming => ProductStrings.Get("Calendar.Qingming"),
            CalendarDayName.Christmas => ProductStrings.Get("Calendar.Christmas"),
            _ => string.Empty,
        };
        var hasDayName = dayName.Text.Length > 0;
        badge.Visibility = hasDayName ? Visibility.Visible : Visibility.Collapsed;
        if (!hasDayName) return;

        var unconstrained = new Size(double.PositiveInfinity, double.PositiveInfinity);
        weekday.Measure(unconstrained);
        badge.Measure(unconstrained);
        if (weekday.DesiredSize.Width + badge.DesiredSize.Width + 3 > Width)
            weekday.Visibility = Visibility.Collapsed;
    }

    private void SetHeading(TextBlock label, DateField field, string value)
    {
        label.Text = value;
        if (_jumpButtons.TryGetValue(field, out var button))
            AutomationProperties.SetName(button, $"{ProductStrings.Get($"Calendar.{field}")} {value}");
    }

    private enum DateField { Year, Month, Week }

    private sealed record DateEditor(DateField Field, Button Button, TextBox Input);

    private sealed class DayCell(Border marker, TextBlock number, Button? button, TextBlock? secondary = null,
        TextBlock? dayName = null, RowDefinition? fixedPadding = null)
    {
        private readonly RowDefinition? _fixedPadding = fixedPadding;
        private readonly GridLength _normalPadding = fixedPadding?.Height ?? new GridLength(0);
        internal Border Marker { get; } = marker;
        internal TextBlock Number { get; } = number;
        internal Button? Button { get; } = button;
        internal TextBlock? Secondary { get; } = secondary;
        internal TextBlock? DayName { get; } = dayName;
        internal DateOnly? Date { get; set; }

        internal void SetFixedPadding(bool collision)
        {
            if (_fixedPadding is not null)
                _fixedPadding.Height = collision ? new GridLength(0) : _normalPadding;
        }
    }
}
