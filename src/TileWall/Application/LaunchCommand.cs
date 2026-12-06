using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using TileWall.Core.Wall;

namespace TileWall.ApplicationModel;

internal enum LaunchAction { Show, Background, Settings, Import, Export, Help, Version, ListMonitors }

internal sealed record LaunchCommand(
    LaunchAction Action,
    string? Monitor = null,
    WallThemeMode? Theme = null,
    WallBackgroundMode? Material = null,
    WallVisualStyle? Style = null,
    WallLanguageMode? Language = null)
{
    public bool HasSettings => Theme.HasValue || Material.HasValue || Style.HasValue || Language.HasValue;
    public bool NeedsDelivery => HasSettings || Monitor is not null ||
        Action is LaunchAction.Settings or LaunchAction.Import or LaunchAction.Export;

    public bool IsValidForDelivery()
    {
        return NeedsDelivery &&
            Action is LaunchAction.Show or LaunchAction.Background or LaunchAction.Settings or LaunchAction.Import or LaunchAction.Export &&
            (Monitor is null || (Action == LaunchAction.Show && NormalizeMonitor(Monitor) == Monitor)) &&
            (Theme is null || Enum.IsDefined(Theme.Value)) &&
            (Material is null or WallBackgroundMode.Acrylic or WallBackgroundMode.Mica) &&
            (Style is null || Enum.IsDefined(Style.Value)) &&
            (Language is null || Enum.IsDefined(Language.Value));
    }

    public static bool TryParse(IReadOnlyList<string> arguments, [NotNullWhen(true)] out LaunchCommand? command, out string? error)
    {
        command = null;
        error = null;
        LaunchAction? action = null;
        string? monitor = null;
        WallThemeMode? theme = null;
        WallBackgroundMode? material = null;
        WallVisualStyle? style = null;
        WallLanguageMode? language = null;

        for (var i = 0; i < arguments.Count; i++)
        {
            var option = arguments[i];
            var name = option.ToLowerInvariant();
            LaunchAction? requestedAction = name switch
            {
                "--show" => LaunchAction.Show,
                "--background" or "-b" => LaunchAction.Background,
                "--settings" or "-s" => LaunchAction.Settings,
                "import" or "-i" => LaunchAction.Import,
                "export" or "-e" => LaunchAction.Export,
                "--help" or "-h" => LaunchAction.Help,
                "--version" or "-v" => LaunchAction.Version,
                _ => null
            };

            string? value = null;
            if (name is "--monitor" or "-m" or "--theme" or "--material" or "--style" or "--language" or "--lang" or "-l")
            {
                if (i + 1 >= arguments.Count || arguments[i + 1].StartsWith('-'))
                {
                    error = $"{option} requires a value.";
                    return false;
                }
                value = arguments[++i].ToLowerInvariant();
            }

            switch (name)
            {
                case "--monitor":
                case "-m":
                    if (value == "list")
                    {
                        requestedAction = LaunchAction.ListMonitors;
                        break;
                    }
                    if (monitor is not null)
                    {
                        error = "Specify at most one monitor.";
                        return false;
                    }
                    monitor = NormalizeMonitor(value!);
                    if (monitor is null) error = $"Invalid monitor '{arguments[i]}'. Use --monitor list to see available displays.";
                    break;
                case "--theme":
                case "--dark":
                case "--light":
                    error = SetOption(ref theme, (value ?? name[2..]) switch
                    {
                        "system" => WallThemeMode.System,
                        "light" => WallThemeMode.Light,
                        "dark" => WallThemeMode.Dark,
                        _ => (WallThemeMode?)null
                    }, "theme", value);
                    break;
                case "--material":
                case "--mica":
                case "--acrylic":
                    error = SetOption(ref material, (value ?? name[2..]) switch
                    {
                        "mica" => WallBackgroundMode.Mica,
                        "acrylic" => WallBackgroundMode.Acrylic,
                        _ => (WallBackgroundMode?)null
                    }, "material", value);
                    break;
                case "--style":
                case "-w10":
                case "-w11":
                    error = SetOption(ref style, (value ?? "win" + name[2..]) switch
                    {
                        "win10" => WallVisualStyle.Win10,
                        "win11" => WallVisualStyle.Win11,
                        _ => (WallVisualStyle?)null
                    }, "style", value);
                    break;
                case "--language":
                case "--lang":
                case "-l":
                    error = SetOption(ref language, value switch
                    {
                        "system" => WallLanguageMode.System,
                        "en" or "en-us" => WallLanguageMode.English,
                        "zh" or "zh-cn" => WallLanguageMode.Chinese,
                        "zh-tw" => WallLanguageMode.TraditionalChinese,
                        "ja" or "ja-jp" => WallLanguageMode.Japanese,
                        "ko" or "ko-kr" => WallLanguageMode.Korean,
                        "de" or "de-de" => WallLanguageMode.German,
                        "fr" or "fr-fr" => WallLanguageMode.French,
                        "es" or "es-es" => WallLanguageMode.Spanish,
                        _ => (WallLanguageMode?)null
                    }, "language", value);
                    break;
                default:
                    if (requestedAction is null) error = $"Unknown argument '{option}'. See --help.";
                    break;
            }

            if (error is not null) return false;
            if (requestedAction is null) continue;
            if (action is not null)
            {
                error = "Specify only one launch action or query.";
                return false;
            }
            action = requestedAction;
        }

        var parsed = new LaunchCommand(action ?? LaunchAction.Show, monitor, theme, material, style, language);
        if (parsed.Action is LaunchAction.Help or LaunchAction.Version or LaunchAction.ListMonitors)
        {
            if (parsed.NeedsDelivery) error = "Run each query by itself.";
        }
        else if (monitor is not null && parsed.Action != LaunchAction.Show)
        {
            error = "--monitor can only be used to show the wall.";
        }
        if (error is not null) return false;
        command = parsed;
        return true;
    }

    private static string? SetOption<T>(ref T? current, T? requested, string name, string? value) where T : struct, Enum
    {
        if (!requested.HasValue) return $"Invalid {name} '{value}'. See --help.";
        if (current.HasValue && !current.Value.Equals(requested.Value)) return $"Conflicting {name} options.";
        current = requested;
        return null;
    }

    private static string? NormalizeMonitor(string monitor)
    {
        var name = monitor.ToLowerInvariant();
        if (name is "primary" or "cursor" or "all") return name;
        if (name.StartsWith(@"\\.\display", StringComparison.Ordinal)) name = name[4..];
        if (name.StartsWith("display", StringComparison.Ordinal)) name = name[7..];
        return int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? $"DISPLAY{number.ToString(CultureInfo.InvariantCulture)}"
            : null;
    }
}
