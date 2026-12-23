using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using TileWall.Core.Settings;
using TileWall.Core.Wall;

namespace TileWall.ApplicationModel;

internal enum LaunchAction { Show, Background, Settings, Import, Export, Help, Version, ListMonitors }

internal sealed record LaunchCommand(
    LaunchAction Action,
    string? Monitor = null,
    WallThemeMode? Theme = null,
    WallBackgroundMode? Material = null,
    WallVisualStyle? Style = null,
    WallLanguageMode? Language = null,
    string? BackgroundColor = null,
    string? BackgroundImagePath = null,
    int? BackgroundOpacity = null)
{
    public bool HasSettings => Theme.HasValue || Material.HasValue || Style.HasValue || Language.HasValue ||
        BackgroundColor is not null || BackgroundImagePath is not null || BackgroundOpacity.HasValue;

    public bool NeedsDelivery => HasSettings || Monitor is not null ||
        Action is LaunchAction.Settings or LaunchAction.Import or LaunchAction.Export;

    public bool IsValidForDelivery()
    {
        if (!NeedsDelivery || Action is not (LaunchAction.Show or LaunchAction.Background or
            LaunchAction.Settings or LaunchAction.Import or LaunchAction.Export)) return false;
        if (Monitor is { } monitor && (Action != LaunchAction.Show ||
            !string.Equals(NormalizeMonitor(monitor), monitor, StringComparison.Ordinal))) return false;
        if (Theme is { } theme && !Enum.IsDefined(theme)) return false;
        if (Material is { } material && material is not (WallBackgroundMode.Acrylic or WallBackgroundMode.Mica or
            WallBackgroundMode.SolidColor or WallBackgroundMode.Custom)) return false;
        if (Style is { } style && !Enum.IsDefined(style)) return false;
        if (Language is { } language && !Enum.IsDefined(language)) return false;
        if (BackgroundOpacity is < 0 or > 100) return false;
        if (BackgroundColor is { } color && !string.Equals(NormalizeColor(color), color, StringComparison.Ordinal)) return false;
        if (BackgroundImagePath is { } image &&
            (!Path.IsPathFullyQualified(image) || Material != WallBackgroundMode.Custom)) return false;
        if (BackgroundColor is not null && Material != WallBackgroundMode.SolidColor) return false;
        if (Material == WallBackgroundMode.SolidColor && BackgroundImagePath is not null) return false;
        if (Material == WallBackgroundMode.Custom && BackgroundColor is not null) return false;
        return true;
    }

    public static bool TryParse(IReadOnlyList<string> arguments, [NotNullWhen(true)] out LaunchCommand? command, out string? error)
    {
        command = null;
        string? failure = null;
        try
        {
        LaunchAction? action = null;
        string? monitor = null;
        WallThemeMode? theme = null;
        WallBackgroundMode? material = null;
        WallVisualStyle? style = null;
        WallLanguageMode? language = null;
        string? backgroundColor = null;
        string? backgroundImage = null;
        int? backgroundOpacity = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        bool SetAction(LaunchAction requested, string token, string? inline)
        {
            if (inline is not null)
            {
                failure = $"{token} does not take a value.";
                return false;
            }
            if (action is not null)
            {
                failure = "Specify only one launch action or query.";
                return false;
            }
            action = requested;
            return true;
        }

        bool Mark(string option)
        {
            if (seen.Add(option)) return true;
            failure = $"Specify {option} at most once.";
            return false;
        }

        bool ApplyOption(string option, string value, string token)
        {
            switch (option)
            {
                case "monitor":
                    monitor = NormalizeMonitor(value);
                    if (monitor is null)
                    {
                        failure = $"Invalid monitor '{value}'. Use --lm to list displays.";
                        return false;
                    }
                    return true;
                case "theme":
                    theme = value.ToLowerInvariant() switch
                    {
                        "system" => WallThemeMode.System,
                        "light" => WallThemeMode.Light,
                        "dark" => WallThemeMode.Dark,
                        _ => null,
                    };
                    if (theme is null) failure = $"Invalid theme '{value}'. Expected system, light, or dark.";
                    return theme is not null;
                case "material":
                    material = value.ToLowerInvariant() switch
                    {
                        "acrylic" => WallBackgroundMode.Acrylic,
                        "mica" => WallBackgroundMode.Mica,
                        "solid" => WallBackgroundMode.SolidColor,
                        "custom" => WallBackgroundMode.Custom,
                        _ => null,
                    };
                    if (material is null) failure = $"Invalid material '{value}'. Expected acrylic, mica, solid, or custom.";
                    return material is not null;
                case "style":
                    style = value.ToLowerInvariant() switch
                    {
                        "win10" => WallVisualStyle.Win10,
                        "win11" => WallVisualStyle.Win11,
                        _ => null,
                    };
                    if (style is null) failure = $"Invalid style '{value}'. Expected win10 or win11.";
                    return style is not null;
                case "language":
                    if (value.Equals("system", StringComparison.OrdinalIgnoreCase))
                    {
                        language = WallLanguageMode.System;
                        return true;
                    }
                    if (WallLanguages.TryParseTag(value, out var parsedLanguage))
                    {
                        language = parsedLanguage;
                        return true;
                    }
                    failure = $"Invalid language '{value}'. See tilewall --help for supported tags.";
                    return false;
                case "background-color":
                    backgroundColor = NormalizeColor(value);
                    if (backgroundColor is null)
                    {
                        failure = $"Invalid background color '{value}'. Expected #RRGGBB or RRGGBB.";
                        return false;
                    }
                    return true;
                case "background-image":
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        failure = $"{token} requires a file path.";
                        return false;
                    }
                    try { backgroundImage = Path.GetFullPath(value); }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        failure = $"{token} requires a valid file path.";
                        return false;
                    }
                    return true;
                case "background-opacity":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var opacity) ||
                        opacity is < 0 or > 100)
                    {
                        failure = $"Invalid background opacity '{value}'. Expected an integer from 0 to 100.";
                        return false;
                    }
                    backgroundOpacity = opacity;
                    return true;
                default:
                    failure = $"Unknown option '{token}'.";
                    return false;
            }
        }

        for (var i = 0; i < arguments.Count; i++)
        {
            var token = arguments[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var body = token[2..];
                var equals = body.IndexOf('=');
                var name = (equals >= 0 ? body[..equals] : body).ToLowerInvariant();
                var inline = equals >= 0 ? body[(equals + 1)..] : null;
                if (TryLongAction(name, out var requested))
                {
                    if (!SetAction(requested, token, inline)) return false;
                    continue;
                }
                if (!TryLongOption(name, out var option))
                {
                    failure = $"Unknown option '{token}'.";
                    return false;
                }
                if (!Mark(option)) return false;
                var value = inline;
                if (value is null)
                {
                    if (i + 1 >= arguments.Count || arguments[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        failure = $"{token} requires a value.";
                        return false;
                    }
                    value = arguments[++i];
                }
                if (value.Length == 0)
                {
                    failure = $"{token} requires a value.";
                    return false;
                }
                if (!ApplyOption(option, value, token)) return false;
                continue;
            }

            if (token.Length == 2 && token[0] == '-')
            {
                var shortName = token[1];
                if (TryShortAction(shortName, out var requested))
                {
                    if (!SetAction(requested, token, null)) return false;
                    continue;
                }
                var option = shortName switch { 'm' => "monitor", 'l' => "language", _ => null };
                if (option is null)
                {
                    failure = $"Unknown option '{token}'.";
                    return false;
                }
                if (!Mark(option)) return false;
                if (i + 1 >= arguments.Count)
                {
                    failure = $"{token} requires a value.";
                    return false;
                }
                var value = arguments[++i];
                if (!ApplyOption(option, value, token)) return false;
                continue;
            }

            var suggestion = token.Length > 2 && token[0] == '-' && token[1] != '-'
                ? "--" + token[1..] : null;
            if (suggestion is not null &&
                (TryLongAction(suggestion[2..], out _) || TryLongOption(suggestion[2..], out _)))
                failure = $"Unknown argument '{token}'. Did you mean '{suggestion}'?";
            else
                failure = $"Unknown argument '{token}'.";
            return false;
        }

        var parsed = new LaunchCommand(action ?? LaunchAction.Show, monitor, theme, material, style, language,
            backgroundColor, backgroundImage, backgroundOpacity);
        if (parsed.Action is LaunchAction.Help or LaunchAction.Version or LaunchAction.ListMonitors)
        {
            if (parsed.NeedsDelivery)
            {
                failure = "Run each query by itself.";
                return false;
            }
        }
        else if (monitor is not null && parsed.Action != LaunchAction.Show)
        {
            failure = "--monitor can only be used to show the wall.";
            return false;
        }
        else if (backgroundColor is not null && backgroundImage is not null)
        {
            failure = "Specify at most one background source.";
            return false;
        }
        else if (backgroundColor is not null && material != WallBackgroundMode.SolidColor)
        {
            failure = "--background-color requires --material solid.";
            return false;
        }
        else if (backgroundImage is not null && material != WallBackgroundMode.Custom)
        {
            failure = "--background-image requires --material custom.";
            return false;
        }
        if (failure is not null) return false;
        command = parsed;
        return true;
        }
        finally
        {
            error = failure;
        }
    }

    private static bool TryLongAction(string name, out LaunchAction action)
    {
        action = name switch
        {
            "show" => LaunchAction.Show,
            "tray" => LaunchAction.Background,
            "settings" => LaunchAction.Settings,
            "import" => LaunchAction.Import,
            "export" => LaunchAction.Export,
            "help" => LaunchAction.Help,
            "version" => LaunchAction.Version,
            "list-monitors" or "lm" => LaunchAction.ListMonitors,
            _ => LaunchAction.Show,
        };
        return name is "show" or "tray" or "settings" or "import" or "export" or "help" or "version" or
            "list-monitors" or "lm";
    }

    private static bool TryShortAction(char name, out LaunchAction action)
    {
        action = name switch
        {
            't' => LaunchAction.Background,
            's' => LaunchAction.Settings,
            'i' => LaunchAction.Import,
            'e' => LaunchAction.Export,
            'h' => LaunchAction.Help,
            'v' => LaunchAction.Version,
            _ => LaunchAction.Show,
        };
        return name is 't' or 's' or 'i' or 'e' or 'h' or 'v';
    }

    private static bool TryLongOption(string name, out string option)
    {
        option = name switch
        {
            "monitor" => "monitor",
            "theme" or "th" => "theme",
            "material" or "mt" => "material",
            "background-color" or "bgc" => "background-color",
            "background-image" or "bgi" => "background-image",
            "background-opacity" or "bgo" => "background-opacity",
            "style" or "st" => "style",
            "language" or "lan" => "language",
            _ => string.Empty,
        };
        return option.Length != 0;
    }

    private static string? NormalizeMonitor(string monitor)
    {
        var name = monitor.Trim().ToLowerInvariant();
        if (name is "primary" or "cursor" or "all") return name;
        if (name.StartsWith("display", StringComparison.Ordinal)) name = name[7..];
        return int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? $"DISPLAY{number.ToString(CultureInfo.InvariantCulture)}"
            : null;
    }

    private static string? NormalizeColor(string value)
    {
        var hex = value.StartsWith('#') ? value[1..] : value;
        return hex.Length == 6 && hex.All(Uri.IsHexDigit)
            ? "#" + hex.ToUpperInvariant()
            : null;
    }
}
