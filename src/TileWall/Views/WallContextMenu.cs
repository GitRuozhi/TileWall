using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TileWall.Core.Components;
using TileWall.Core.Grid;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Resources;
using MenuAction = TileWall.Core.Settings.WallContextMenuActions;

namespace TileWall.Views;

internal sealed record WallMenuItemDefinition(MenuAction Id, string ResourceKey, string Glyph)
{
    internal IReadOnlyList<WallMenuItemDefinition> Children { get; init; } = [];
    internal GridSize? Size { get; init; }
    internal string? CalendarIdentifier { get; init; }
    internal WeatherProvider? WeatherProvider { get; init; }
    internal WeatherTemperatureUnit? WeatherUnit { get; init; }
}

internal sealed record WallMenuCommand(Action Execute, bool IsEnabled = true, string? HelpResourceKey = null,
    bool LogClick = false, bool? IsChecked = null);

internal static class WallContextMenu
{
    private static readonly WallMenuItemDefinition CalendarSize = TileSizeAction(CalendarComponentRules.SizePresets);
    private static readonly WallMenuItemDefinition Remove = new(MenuAction.Remove, "Wall.Remove", ActionIcon.Delete);
    internal static bool ShowWeatherEntries => false;

    internal static MenuFlyout Create()
    {
        var menu = new MenuFlyout();
        if (VisualStyles.Rounded)
            menu.MenuFlyoutPresenterStyle = (Style)Application.Current.Resources[typeof(MenuFlyoutPresenter)];
        return menu;
    }

    internal static IReadOnlyList<WallMenuItemDefinition> WallActions { get; } =
    [
        new(MenuAction.NewTile, "Menu.New", ActionIcon.Add),
        new(MenuAction.AddComponent, "Menu.AddComponent", ActionIcon.Add)
        {
            Children = [new(MenuAction.NewClock, "Wall.TimeAndDate", ActionIcon.Clock),
                new(MenuAction.NewCalendar, "Wall.Calendar", ActionIcon.Calendar),
                new(MenuAction.NewSearch, "Search.Component", ActionIcon.Search),
                WeatherSource(WeatherProvider.VisualCrossing),
                WeatherSource(WeatherProvider.UApiPro),
                WeatherSource(WeatherProvider.Dwd),
                new(MenuAction.NewRecentlyUsedGroup, "WallContextMenu.AddRecentlyUsedGroup.Text", ActionIcon.Tiles),
                new(MenuAction.NewRecentlyAddedGroup, "Wall.RecentlyAddedGroup.Title", ActionIcon.Tiles)],
        },
        new(MenuAction.Import, "Wall.Import", ActionIcon.Share),
        new(MenuAction.Settings, "Wall.Settings", ActionIcon.Settings),
    ];

    internal static IReadOnlyList<WallMenuItemDefinition> SearchActions { get; } =
    [
        new(MenuAction.Size, "Wall.Size", ActionIcon.PresetWide)
        {
            Children =
            [
                new(MenuAction.SearchCompact, "Search.Compact", ActionIcon.PresetMedium) { Size = new(4, 1) },
                new(MenuAction.SearchFullWidth, "Search.FullWidth", ActionIcon.PresetWide) { Size = new(8, 1) },
            ],
        },
        new(MenuAction.Remove, "Wall.Remove", ActionIcon.Delete),
    ];

    internal static IReadOnlyList<WallMenuItemDefinition> MemberActions { get; } =
    [
        new(MenuAction.NextImage, "Wall.NextImage", ActionIcon.Next),
        new(MenuAction.Admin, "Wall.Admin", "\uE7EF"),
        new(MenuAction.Location, "Wall.Location", ActionIcon.Browse),
        TileSizeAction(MemberSizeRules.TilePresets),
        new(MenuAction.Edit, "Wall.Edit", ActionIcon.Edit),
        new(MenuAction.PinToWall, "Wall.PinToWall", ActionIcon.Add),
        new(MenuAction.Remove, "Wall.Remove", ActionIcon.Delete),
    ];

    internal static IReadOnlyList<WallMenuItemDefinition> RecentMemberActions { get; } = MemberActions
        .Where(action => action.Id is not (MenuAction.Size or MenuAction.Remove))
        .Select(action => action.Id == MenuAction.Edit ? action with { ResourceKey = "Wall.EditSourceTile" } : action)
        .ToArray();

    internal static IReadOnlyList<WallMenuItemDefinition> ClockActions { get; } =
    [
        TileSizeAction(ClockComponentRules.SizePresets),
        new(MenuAction.Remove, "Wall.Remove", ActionIcon.Delete),
    ];

    private static WallMenuItemDefinition WeatherSource(WeatherProvider provider) =>
        new(MenuAction.NewWeather, $"Weather.Add.{provider}", "\uE753") { WeatherProvider = provider };

    internal static IReadOnlyList<WallMenuItemDefinition> WeatherActions { get; } =
    [
        new(MenuAction.WeatherLocation, "Weather.ChangeLocation", ActionIcon.Edit),
        new(MenuAction.WeatherTemperatureUnit, "Weather.TemperatureUnit", "\uE753")
        {
            Children =
            [
                new(MenuAction.WeatherTemperatureUnit, "Weather.Celsius", string.Empty)
                    { WeatherUnit = WeatherTemperatureUnit.Celsius },
                new(MenuAction.WeatherTemperatureUnit, "Weather.Fahrenheit", string.Empty)
                    { WeatherUnit = WeatherTemperatureUnit.Fahrenheit },
            ],
        },
        TileSizeAction(MemberSizeRules.TilePresets),
        Remove,
    ];

    internal static IReadOnlyList<WallMenuItemDefinition> CalendarActions(CalendarMember calendar)
    {
        if (!CalendarComponentRules.IsDualCalendar(CalendarComponentRules.GetSize(calendar.LocalBounds.Size)) ||
            CalendarSecondaryDates.Available.Count == 0)
            return [CalendarSize, Remove];

        return
        [
            CalendarSize,
            new(MenuAction.SecondaryCalendar, "Calendar.SecondaryCalendar", ActionIcon.Calendar)
            {
                Children = CalendarSecondaryDates.Available.Select(option =>
                    new WallMenuItemDefinition(MenuAction.SecondaryCalendar, option.ResourceKey, string.Empty)
                    { CalendarIdentifier = option.Identifier }).ToArray(),
            },
            Remove,
        ];
    }

    internal static IReadOnlyList<WallMenuItemDefinition> GroupActions { get; } =
    [
        new(MenuAction.RenameGroup, "Batch.Rename", ActionIcon.Edit),
        new(MenuAction.EditGroup, "Batch.Edit", ActionIcon.Edit),
        new(MenuAction.UnpinGroup, "Batch.UnpinAll", ActionIcon.Delete),
        new(MenuAction.RemoveRecentlyUsedGroup, "WallContextMenu.RemoveRecentlyUsedGroup.Text", ActionIcon.Delete),
        new(MenuAction.RemoveRecentlyAddedGroup, "WallContextMenu.RemoveRecentlyAddedGroup.Text", ActionIcon.Delete),
    ];

    internal static void AddItems(IList<MenuFlyoutItemBase> items, IReadOnlyList<WallMenuItemDefinition> definitions,
        MenuAction hidden, bool showUnavailable, Func<WallMenuItemDefinition, WallMenuCommand?> resolve)
    {
        if ((hidden & MenuAction.MenuHidden) != 0) return;
        foreach (var definition in definitions)
        {
            if ((hidden & definition.Id) != 0 || (definition.Id == MenuAction.NewWeather && !ShowWeatherEntries)) continue;
            if (definition.Children.Count > 0)
            {
                var submenu = new MenuFlyoutSubItem();
                // Preferences manage top-level entries. Older child bits do not filter the submenu.
                AddItems(submenu.Items, definition.Children, MenuAction.None, showUnavailable, resolve);
                if (submenu.Items.Count == 0) continue;
                var label = ProductStrings.Get(definition.ResourceKey);
                submenu.Text = label;
                submenu.Icon = ActionIcon.Glyph(definition.Glyph);
                SetDescription(submenu, definition.Id.ToString(), label, label);
                items.Add(submenu);
            }
            else if (resolve(definition) is { } command && (command.IsEnabled || showUnavailable))
            {
                var label = ProductStrings.Get(definition.ResourceKey);
                var automationId = definition.Id.ToString();
                var tooltip = label;
                if (definition.Size is { } size)
                {
                    automationId = $"Size-{size.Columns}x{size.Rows}";
                    if (definition.Id is not (MenuAction.SizeExtraLarge or MenuAction.SizeCalendar6x8))
                        tooltip = $"{label} ({size.Columns}×{size.Rows})";
                }
                if (definition.CalendarIdentifier is { } identifier)
                    automationId = $"SecondaryCalendar-{identifier}";
                if (definition.WeatherProvider is { } provider)
                    automationId = $"NewWeather-{provider}";
                if (definition.WeatherUnit is { } unit)
                    automationId = $"WeatherTemperatureUnit-{unit}";
                var item = new MenuFlyoutItem { Text = label, IsEnabled = command.IsEnabled };
                var glyph = command.IsChecked == true ? ActionIcon.Confirm : definition.Glyph;
                if (glyph.Length > 0) item.Icon = ActionIcon.Glyph(glyph);
                if (command.IsChecked == true)
                    AutomationProperties.SetItemStatus(item, ProductStrings.Get("Calendar.Selected"));
                if (command.HelpResourceKey is { } helpKey)
                {
                    tooltip = ProductStrings.Get(helpKey);
                    AutomationProperties.SetHelpText(item, tooltip);
                }
                SetDescription(item, automationId, label, tooltip);
                item.Click += (_, _) =>
                {
                    if (command.LogClick) AppLog.Info("WallContextMenu", $"Click action={label}");
                    command.Execute();
                };
                items.Add(item);
            }
        }
    }

    private static WallMenuItemDefinition SizeItem(MenuAction id, TileSizePreset preset, string glyph)
    {
        var bounds = MemberSizeRules.TileBounds(preset);
        return new(id, $"Editor.Preset{preset}", glyph) { Size = new(bounds.Width, bounds.Height) };
    }

    private static WallMenuItemDefinition TileSizeAction(IEnumerable<TileSizePreset> sizes) =>
        new(MenuAction.Size, "Wall.Size", ActionIcon.PresetMedium)
        {
            Children = sizes.Select(size => size switch
            {
                TileSizePreset.Small => SizeItem(MenuAction.SizeSmall, size, ActionIcon.PresetSmall),
                TileSizePreset.Medium => SizeItem(MenuAction.SizeMedium, size, ActionIcon.PresetMedium),
                TileSizePreset.Wide => SizeItem(MenuAction.SizeWide, size, ActionIcon.PresetWide),
                TileSizePreset.Large => SizeItem(MenuAction.SizeLarge, size, ActionIcon.PresetLarge),
                TileSizePreset.ExtraLarge => new WallMenuItemDefinition(MenuAction.SizeExtraLarge, "Calendar.Dual4x6", ActionIcon.PresetLarge)
                    { Size = CalendarComponentRules.Bounds(size).Size },
                TileSizePreset.Calendar6x8 => new WallMenuItemDefinition(MenuAction.SizeCalendar6x8, "Calendar.Dual6x8", ActionIcon.PresetLarge)
                    { Size = CalendarComponentRules.Bounds(size).Size },
                _ => throw new ArgumentOutOfRangeException(nameof(sizes)),
            }).ToArray(),
        };

    private static void SetDescription(MenuFlyoutItemBase item, string id, string label, string tooltip)
    {
        AutomationProperties.SetAutomationId(item, $"wall-menu-{id}");
        AutomationProperties.SetName(item, label);
        ActionIcon.SetTip(item, tooltip);
    }
}
