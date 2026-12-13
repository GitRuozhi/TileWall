using System.Globalization;
using TileWall.Core.Wall;

namespace TileWall.Core.Settings;

/// <summary>The supported product language identities; independent of XAML and persisted storage.</summary>
public static class WallLanguages
{
    public static IReadOnlyList<WallLanguageMode> Supported { get; } = Array.AsReadOnly(new[]
    {
        WallLanguageMode.English, WallLanguageMode.Chinese, WallLanguageMode.TraditionalChinese,
        WallLanguageMode.Japanese, WallLanguageMode.Korean, WallLanguageMode.German,
        WallLanguageMode.French, WallLanguageMode.Spanish, WallLanguageMode.PortugueseBrazilian,
        WallLanguageMode.Russian, WallLanguageMode.Polish, WallLanguageMode.Italian,
        WallLanguageMode.Turkish, WallLanguageMode.Vietnamese, WallLanguageMode.Indonesian,
        WallLanguageMode.Thai, WallLanguageMode.Malay, WallLanguageMode.Filipino,
    });

    public static string ResolveTag(WallLanguageMode mode, string? systemLanguage = null) => mode switch
    {
        WallLanguageMode.System => ResolveSystemTag(systemLanguage ?? CultureInfo.CurrentUICulture.Name),
        WallLanguageMode.Chinese => "zh-CN", WallLanguageMode.TraditionalChinese => "zh-TW",
        WallLanguageMode.Japanese => "ja-JP", WallLanguageMode.Korean => "ko-KR",
        WallLanguageMode.German => "de-DE", WallLanguageMode.French => "fr-FR",
        WallLanguageMode.Spanish => "es-ES", WallLanguageMode.PortugueseBrazilian => "pt-BR",
        WallLanguageMode.Russian => "ru-RU", WallLanguageMode.Polish => "pl-PL",
        WallLanguageMode.Italian => "it-IT", WallLanguageMode.Turkish => "tr-TR",
        WallLanguageMode.Vietnamese => "vi-VN", WallLanguageMode.Indonesian => "id-ID",
        WallLanguageMode.Thai => "th-TH", WallLanguageMode.Malay => "ms-MY",
        WallLanguageMode.Filipino => "fil-PH", _ => "en-US",
    };

    public static string ResolveSystemTag(string? language)
    {
        var parts = (language ?? string.Empty).Split('-');
        var family = parts[0].ToLowerInvariant();
        if (family == "zh")
            return parts.Skip(1).Any(part => part.Equals("Hant", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("TW", StringComparison.OrdinalIgnoreCase) || part.Equals("HK", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("MO", StringComparison.OrdinalIgnoreCase)) ? "zh-TW" : "zh-CN";
        return family switch
        {
            "ja" => "ja-JP", "ko" => "ko-KR", "de" => "de-DE", "fr" => "fr-FR", "es" => "es-ES",
            "pt" => "pt-BR", "ru" => "ru-RU", "pl" => "pl-PL", "it" => "it-IT", "tr" => "tr-TR",
            "vi" => "vi-VN", "id" => "id-ID", "th" => "th-TH", "ms" => "ms-MY", "fil" => "fil-PH", _ => "en-US",
        };
    }

    // Command-line tags are a whitelist, not a culture name parser. Accept every
    // supported primary subtag plus the full product tags.
    public static bool TryParseTag(string? tag, out WallLanguageMode mode)
    {
        mode = tag?.ToLowerInvariant() switch
        {
            "zh" or "zh-cn" => WallLanguageMode.Chinese, "en" or "en-us" => WallLanguageMode.English,
            "zh-tw" => WallLanguageMode.TraditionalChinese,
            "ja" or "ja-jp" => WallLanguageMode.Japanese,
            "ko" or "ko-kr" => WallLanguageMode.Korean,
            "de" or "de-de" => WallLanguageMode.German,
            "fr" or "fr-fr" => WallLanguageMode.French,
            "es" or "es-es" => WallLanguageMode.Spanish,
            "pt" or "pt-br" => WallLanguageMode.PortugueseBrazilian,
            "ru" or "ru-ru" => WallLanguageMode.Russian,
            "pl" or "pl-pl" => WallLanguageMode.Polish,
            "it" or "it-it" => WallLanguageMode.Italian,
            "tr" or "tr-tr" => WallLanguageMode.Turkish,
            "vi" or "vi-vn" => WallLanguageMode.Vietnamese,
            "id" or "id-id" => WallLanguageMode.Indonesian,
            "th" or "th-th" => WallLanguageMode.Thai,
            "ms" or "ms-my" => WallLanguageMode.Malay,
            "fil" or "fil-ph" => WallLanguageMode.Filipino,
            _ => WallLanguageMode.System,
        };
        return mode != WallLanguageMode.System;
    }

    public static string NativeName(WallLanguageMode mode) => mode switch
    {
        WallLanguageMode.Chinese => "简体中文", WallLanguageMode.TraditionalChinese => "繁體中文",
        WallLanguageMode.Japanese => "日本語", WallLanguageMode.Korean => "한국어",
        WallLanguageMode.German => "Deutsch", WallLanguageMode.French => "Français",
        WallLanguageMode.Spanish => "Español", WallLanguageMode.PortugueseBrazilian => "Português (Brasil)",
        WallLanguageMode.Russian => "Русский", WallLanguageMode.Polish => "Polski",
        WallLanguageMode.Italian => "Italiano", WallLanguageMode.Turkish => "Türkçe",
        WallLanguageMode.Vietnamese => "Tiếng Việt", WallLanguageMode.Indonesian => "Bahasa Indonesia",
        WallLanguageMode.Thai => "ไทย", WallLanguageMode.Malay => "Bahasa Melayu",
        WallLanguageMode.Filipino => "Filipino", _ => "English",
    };
}
