using System.Text.Json;
using TileWall.Core.Storage;
using TileWall.Core.Wall;

namespace TileWall.Core.Exchange;

/// <summary>The portable settings fields. Machine-specific paths and viewport sizes stay in the local store.</summary>
internal static class WallPackageSettings
{
    internal const string Path = "settings/settings.json";
    internal const string Purpose = "settings";

    internal static byte[] Write(WallSettings settings)
    {
        var fields = new Dictionary<string, object?>
        {
            ["anchorCorner"] = settings.AnchorCorner,
            ["fullScreen"] = settings.FullScreen,
            ["expandColumns"] = settings.ExpandColumns,
            ["layoutLocked"] = settings.LayoutLocked,
            ["menuStart"] = settings.MenuStart,
            ["visualStyle"] = settings.VisualStyle,
            ["themeMode"] = settings.ThemeMode,
            ["backgroundMode"] = settings.BackgroundMode,
            ["backgroundTransparency"] = settings.BackgroundTransparency,
            ["alwaysOnTop"] = settings.AlwaysOnTop,
            ["stayVisibleOnFocusLoss"] = settings.StayVisibleOnFocusLoss,
            ["multiDisplaySummon"] = settings.MultiDisplaySummon,
            ["showGrid"] = settings.ShowGrid,
            ["showUnavailableControls"] = settings.ShowUnavailableControls,
            ["hiddenWallMenuActions"] = settings.HiddenWallMenuActions,
            ["hiddenMemberMenuActions"] = settings.HiddenMemberMenuActions,
            ["hiddenGroupMenuActions"] = settings.HiddenGroupMenuActions,
            ["defaultTileSize"] = settings.DefaultTileSize,
            ["defaultTileBackground"] = settings.DefaultTileBackground,
            ["defaultTileBackgroundColor"] = settings.DefaultTileBackgroundColor,
            ["defaultIconFitPercent"] = settings.DefaultIconFitPercent,
            ["languageMode"] = settings.LanguageMode,
            ["hotKey"] = settings.HotKey,
            ["secondaryHotKey"] = settings.SecondaryHotKey,
            ["replaceStartMenu"] = settings.ReplaceStartMenu,
            ["redirectTaskbarStartButton"] = settings.RedirectTaskbarStartButton,
            ["activateTaskbar"] = settings.ActivateTaskbar,
            ["runAtLogin"] = settings.RunAtLogin,
            ["liveTilesEnabled"] = settings.LiveTilesEnabled,
            ["systemNotificationsEnabled"] = settings.SystemNotificationsEnabled,
            ["showNotificationBadges"] = settings.ShowNotificationBadges,
            ["showNotificationSummaries"] = settings.ShowNotificationSummaries,
        };
        if (settings.BackgroundColor is { } color)
            fields.Add("backgroundColor", color);
        if (settings.BackgroundMode == WallBackgroundMode.Custom)
            fields.Add("backgroundMedia", settings.BackgroundMedia);
        return WallPackageJson.Serialize(fields);
    }

    internal static WallSettings Apply(byte[] bytes, WallSettings recipient,
        out ManagedMediaReference? packageBackground, out bool hasRunAtLogin)
    {
        using var json = WallPackageJson.ReadJson(bytes);
        var fields = json.RootElement;
        if (fields.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid package settings object.");

        T Read<T>(string name, T fallback) => fields.TryGetProperty(name, out var value)
            ? value.Deserialize<T>(WallPackageJson.Options)! : fallback;

        var settings = recipient with
        {
            AnchorCorner = Read("anchorCorner", recipient.AnchorCorner),
            FullScreen = Read("fullScreen", recipient.FullScreen),
            ExpandColumns = Read("expandColumns", recipient.ExpandColumns),
            LayoutLocked = Read("layoutLocked", recipient.LayoutLocked),
            MenuStart = Read("menuStart", recipient.MenuStart),
            VisualStyle = Read("visualStyle", recipient.VisualStyle),
            ThemeMode = Read("themeMode", recipient.ThemeMode),
            BackgroundMode = Read("backgroundMode", recipient.BackgroundMode),
            BackgroundColor = Read("backgroundColor", recipient.BackgroundColor),
            BackgroundTransparency = Read("backgroundTransparency", recipient.BackgroundTransparency),
            AlwaysOnTop = Read("alwaysOnTop", recipient.AlwaysOnTop),
            StayVisibleOnFocusLoss = Read("stayVisibleOnFocusLoss", recipient.StayVisibleOnFocusLoss),
            MultiDisplaySummon = Read("multiDisplaySummon", recipient.MultiDisplaySummon),
            ShowGrid = Read("showGrid", recipient.ShowGrid),
            ShowUnavailableControls = Read("showUnavailableControls", recipient.ShowUnavailableControls),
            HiddenWallMenuActions = Read("hiddenWallMenuActions", recipient.HiddenWallMenuActions),
            HiddenMemberMenuActions = Read("hiddenMemberMenuActions", recipient.HiddenMemberMenuActions),
            HiddenGroupMenuActions = Read("hiddenGroupMenuActions", recipient.HiddenGroupMenuActions),
            DefaultTileSize = Read("defaultTileSize", recipient.DefaultTileSize),
            DefaultTileBackground = Read("defaultTileBackground", recipient.DefaultTileBackground),
            DefaultTileBackgroundColor = Read("defaultTileBackgroundColor", recipient.DefaultTileBackgroundColor),
            DefaultIconFitPercent = Read("defaultIconFitPercent", recipient.DefaultIconFitPercent),
            LanguageMode = Read("languageMode", recipient.LanguageMode),
            HotKey = Read("hotKey", recipient.HotKey),
            SecondaryHotKey = Read("secondaryHotKey", recipient.SecondaryHotKey),
            ReplaceStartMenu = Read("replaceStartMenu", recipient.ReplaceStartMenu),
            RedirectTaskbarStartButton = Read("redirectTaskbarStartButton", recipient.RedirectTaskbarStartButton),
            ActivateTaskbar = Read("activateTaskbar", recipient.ActivateTaskbar),
            RunAtLogin = Read("runAtLogin", recipient.RunAtLogin),
            LiveTilesEnabled = Read("liveTilesEnabled", recipient.LiveTilesEnabled),
            SystemNotificationsEnabled = Read("systemNotificationsEnabled", recipient.SystemNotificationsEnabled),
            ShowNotificationBadges = Read("showNotificationBadges", recipient.ShowNotificationBadges),
            ShowNotificationSummaries = Read("showNotificationSummaries", recipient.ShowNotificationSummaries),
        };
        settings = settings.NormalizeStartInputPreferences();
        if (settings.BackgroundMode == WallBackgroundMode.SolidColor && fields.TryGetProperty("backgroundMode", out _) &&
            !fields.TryGetProperty("backgroundColor", out _))
            throw new InvalidDataException("Package settings require an explicit solid wall background color.");
        packageBackground = null;
        if (fields.TryGetProperty("backgroundMedia", out var background))
        {
            packageBackground = background.Deserialize<ManagedMediaReference>(WallPackageJson.Options);
            if (packageBackground is not null && (settings.BackgroundMode != WallBackgroundMode.Custom ||
                !PreparedMediaAsset.IsValidReference(packageBackground)))
                throw new InvalidDataException("Invalid package background original reference.");
            settings = settings with { BackgroundMedia = packageBackground, BackgroundImagePath = null };
        }
        if (settings.BackgroundMode == WallBackgroundMode.Custom && settings.BackgroundMedia is null)
            throw new InvalidDataException("Package settings require a verified custom background.");
        var errors = WallLayoutEngine.Validate(WallDocument.Empty(1, 1) with { Settings = settings });
        if (errors.Count != 0) throw new InvalidDataException("Invalid package settings: " + string.Join(", ", errors));
        hasRunAtLogin = fields.TryGetProperty("runAtLogin", out _);
        return settings;
    }
}
