using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TileWall.Core.LiveTiles;

/// <summary>Safe XML parser for Windows Adaptive/Legacy Live Tile, Badge, and Toast payloads.</summary>
public static class LiveTileXmlParser
{
    public const int MaxPayloadLength = 65536;
    private const int MaxDepth = 16;
    private const int MaxNodes = 128;
    private const int MaxTextLength = 2048;

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxPayloadLength,
        MaxCharactersFromEntities = 1024,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
    };

    public static IReadOnlyList<LiveTileBinding> ParseTileXml(
        string? xml,
        IReadOnlyDictionary<string, string>? data = null)
    {
        var doc = TryLoadXml(xml);
        if (doc?.Root is not { } root || !NameEquals(root, "tile")) return [];
        var visual = root.Elements().FirstOrDefault(e => NameEquals(e, "visual"));
        if (visual is null) return [];

        var visualBranding = ParseBranding(Attr(visual, "branding"));
        var visualDisplayName = ResolveText(Attr(visual, "displayName"), data);
        var visualBaseUri = Attr(visual, "baseUri");

        var results = new List<LiveTileBinding>();
        var seenSizes = new HashSet<LiveTileSize>();
        foreach (var bindingElement in visual.Elements().Where(e => NameEquals(e, "binding")))
        {
            var template = Attr(bindingElement, "template")?.Trim();
            if (string.IsNullOrEmpty(template)) continue;
            if (!TryClassifyTemplate(template, out var size, out var isLegacy, out var legacyPeek, out var legacyImageFirst))
                continue;
            if (!seenSizes.Add(size)) continue;

            var branding = ParseBranding(Attr(bindingElement, "branding"));
            if (branding == LiveTileBranding.Auto) branding = visualBranding;
            var displayName = ResolveText(Attr(bindingElement, "displayName"), data) ?? visualDisplayName;
            var baseUri = Attr(bindingElement, "baseUri") ?? visualBaseUri;
            var textStacking = ParseStacking(Attr(bindingElement, "hint-textStacking"));
            var overlay = ParseOverlay(Attr(bindingElement, "hint-overlay"));
            var hintPresentation = Attr(bindingElement, "hint-presentation")?.Trim();

            LiveTileImageNode? background = null;
            LiveTileImageNode? peek = null;
            var children = new List<LiveTileNode>();
            var nodeCount = 0;

            if (isLegacy)
            {
                ParseLegacyBinding(bindingElement, data, baseUri, legacyPeek, legacyImageFirst,
                    ref background, ref peek, children, ref nodeCount);
            }
            else
            {
                ParseAdaptiveChildren(bindingElement, data, baseUri, depth: 0,
                    allowSpecialPlacements: true, ref background, ref peek, children, ref nodeCount);
            }

            if (overlay is null && background?.Overlay is { } bgOverlay)
                overlay = bgOverlay;

            var binding = new LiveTileBinding(
                Size: size,
                DisplayName: displayName,
                Branding: branding,
                TextStacking: textStacking,
                Overlay: overlay,
                BackgroundImage: background,
                PeekImage: peek,
                Children: children,
                HintPresentation: string.IsNullOrEmpty(hintPresentation) ? null : hintPresentation);
            if (binding.HasContent)
                results.Add(binding);
        }
        return results;
    }

    public static LiveTileBadge ParseBadgeXml(string? xml)
    {
        var doc = TryLoadXml(xml);
        if (doc?.Root is not { } root || !NameEquals(root, "badge"))
            return LiveTileBadge.Empty;
        var raw = Attr(root, "value")?.Trim();
        if (string.IsNullOrEmpty(raw)) return LiveTileBadge.Empty;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric))
            return numeric <= 0 ? LiveTileBadge.Empty : new LiveTileBadge(numeric, LiveTileBadgeGlyph.None);

        var glyph = raw.ToLowerInvariant() switch
        {
            "none" => LiveTileBadgeGlyph.None,
            "activity" => LiveTileBadgeGlyph.Activity,
            "alert" => LiveTileBadgeGlyph.Alert,
            "alarm" => LiveTileBadgeGlyph.Alarm,
            "available" => LiveTileBadgeGlyph.Available,
            "away" => LiveTileBadgeGlyph.Away,
            "busy" => LiveTileBadgeGlyph.Busy,
            "newmessage" => LiveTileBadgeGlyph.NewMessage,
            "paused" => LiveTileBadgeGlyph.Paused,
            "playing" => LiveTileBadgeGlyph.Playing,
            "unavailable" => LiveTileBadgeGlyph.Unavailable,
            "error" => LiveTileBadgeGlyph.Error,
            "attention" => LiveTileBadgeGlyph.Attention,
            _ => LiveTileBadgeGlyph.None,
        };
        return glyph == LiveTileBadgeGlyph.None ? LiveTileBadge.Empty : new LiveTileBadge(null, glyph);
    }

    private static void ParseAdaptiveChildren(
        XElement parent,
        IReadOnlyDictionary<string, string>? data,
        string? baseUri,
        int depth,
        bool allowSpecialPlacements,
        ref LiveTileImageNode? background,
        ref LiveTileImageNode? peek,
        List<LiveTileNode> children,
        ref int nodeCount)
    {
        if (depth >= MaxDepth || nodeCount >= MaxNodes) return;
        foreach (var element in parent.Elements())
        {
            if (nodeCount >= MaxNodes) break;
            if (NameEquals(element, "text"))
            {
                var text = ResolveText(element.Value, data);
                if (string.IsNullOrEmpty(text)) continue;
                nodeCount++;
                children.Add(new LiveTileTextNode(
                    Text: text,
                    Style: ParseTextStyle(Attr(element, "hint-style")),
                    Wrap: ParseBool(Attr(element, "hint-wrap")),
                    MaxLines: ParsePositiveInt(Attr(element, "hint-maxLines"), 12),
                    MinLines: ParsePositiveInt(Attr(element, "hint-minLines"), 12),
                    Align: ParseAlign(Attr(element, "hint-align"))));
            }
            else if (NameEquals(element, "image"))
            {
                var src = CombineSource(baseUri, ResolveText(Attr(element, "src"), data));
                if (string.IsNullOrEmpty(src)) continue;
                nodeCount++;
                var placement = allowSpecialPlacements
                    ? ParseImagePlacement(Attr(element, "placement"))
                    : LiveTileImagePlacement.Inline;
                var crop = string.Equals(Attr(element, "hint-crop"), "circle", StringComparison.OrdinalIgnoreCase)
                    ? LiveTileImageCrop.Circle : LiveTileImageCrop.Default;
                var img = new LiveTileImageNode(
                    Source: src,
                    Placement: placement,
                    Crop: crop,
                    RemoveMargin: ParseBool(Attr(element, "hint-removeMargin")),
                    Overlay: ParseOverlay(Attr(element, "hint-overlay")),
                    Align: ParseAlign(Attr(element, "hint-align")),
                    Alt: ResolveText(Attr(element, "alt"), data));
                if (placement == LiveTileImagePlacement.Background)
                    background ??= img;
                else if (placement == LiveTileImagePlacement.Peek)
                    peek ??= img;
                else
                    children.Add(img);
            }
            else if (NameEquals(element, "group"))
            {
                nodeCount++;
                var subgroups = new List<LiveTileSubgroup>();
                foreach (var sub in element.Elements().Where(e => NameEquals(e, "subgroup")))
                {
                    if (nodeCount >= MaxNodes) break;
                    nodeCount++;
                    var subChildren = new List<LiveTileNode>();
                    LiveTileImageNode? unusedBg = null;
                    LiveTileImageNode? unusedPeek = null;
                    ParseAdaptiveChildren(sub, data, baseUri, depth + 1,
                        allowSpecialPlacements: false, ref unusedBg, ref unusedPeek, subChildren, ref nodeCount);
                    subgroups.Add(new LiveTileSubgroup(
                        Weight: ParsePositiveInt(Attr(sub, "hint-weight"), 100),
                        TextStacking: ParseStacking(Attr(sub, "hint-textStacking")),
                        Children: subChildren));
                }
                if (subgroups.Count > 0)
                    children.Add(new LiveTileGroupNode(subgroups));
            }
        }
    }

    private static void ParseLegacyBinding(
        XElement bindingElement,
        IReadOnlyDictionary<string, string>? data,
        string? baseUri,
        bool legacyPeek,
        bool legacyImageFirst,
        ref LiveTileImageNode? background,
        ref LiveTileImageNode? peek,
        List<LiveTileNode> children,
        ref int nodeCount)
    {
        var images = new List<LiveTileImageNode>();
        var texts = new List<string>();
        foreach (var element in bindingElement.Elements())
        {
            if (nodeCount >= MaxNodes) break;
            if (NameEquals(element, "image"))
            {
                var src = CombineSource(baseUri, ResolveText(Attr(element, "src"), data));
                if (string.IsNullOrEmpty(src)) continue;
                nodeCount++;
                images.Add(new LiveTileImageNode(src, LiveTileImagePlacement.Inline, Alt: ResolveText(Attr(element, "alt"), data)));
            }
            else if (NameEquals(element, "text"))
            {
                var text = ResolveText(element.Value, data);
                if (string.IsNullOrEmpty(text)) continue;
                nodeCount++;
                texts.Add(text);
            }
        }

        if (legacyPeek && images.Count > 0)
        {
            peek = images[0] with { Placement = LiveTileImagePlacement.Peek };
        }
        else if (images.Count > 0 && texts.Count == 0)
        {
            background = images[0] with { Placement = LiveTileImagePlacement.Background };
        }
        else if (images.Count > 0 && legacyImageFirst)
        {
            background = images[0] with { Placement = LiveTileImagePlacement.Background, Overlay = 35 };
        }
        else if (images.Count > 0)
        {
            children.Add(images[0]);
        }

        for (var i = 0; i < texts.Count; i++)
        {
            var style = i == 0 ? LiveTileTextStyle.Base : LiveTileTextStyle.CaptionSubtle;
            children.Add(new LiveTileTextNode(texts[i], style, Wrap: true, MaxLines: i == 0 ? 2 : 3));
        }
    }

    private static bool TryClassifyTemplate(
        string template,
        out LiveTileSize size,
        out bool isLegacy,
        out bool legacyPeek,
        out bool legacyImageFirst)
    {
        isLegacy = false;
        legacyPeek = false;
        legacyImageFirst = false;

        if (template.Equals("TileSmall", StringComparison.OrdinalIgnoreCase)) { size = LiveTileSize.Small; return true; }
        if (template.Equals("TileMedium", StringComparison.OrdinalIgnoreCase)) { size = LiveTileSize.Medium; return true; }
        if (template.Equals("TileWide", StringComparison.OrdinalIgnoreCase)) { size = LiveTileSize.Wide; return true; }
        if (template.Equals("TileLarge", StringComparison.OrdinalIgnoreCase)) { size = LiveTileSize.Large; return true; }

        isLegacy = true;
        legacyPeek = template.Contains("Peek", StringComparison.OrdinalIgnoreCase);
        legacyImageFirst = template.Contains("Image", StringComparison.OrdinalIgnoreCase);

        if (template.StartsWith("TileSquare71x71", StringComparison.OrdinalIgnoreCase))
        { size = LiveTileSize.Small; return true; }
        if (template.StartsWith("TileSquare150x150", StringComparison.OrdinalIgnoreCase) ||
            template.StartsWith("TileSquare", StringComparison.OrdinalIgnoreCase) &&
            !template.StartsWith("TileSquare310x310", StringComparison.OrdinalIgnoreCase))
        { size = LiveTileSize.Medium; return true; }
        if (template.StartsWith("TileWide", StringComparison.OrdinalIgnoreCase))
        { size = LiveTileSize.Wide; return true; }
        if (template.StartsWith("TileSquare310x310", StringComparison.OrdinalIgnoreCase))
        { size = LiveTileSize.Large; return true; }

        size = default;
        return false;
    }

    private static XDocument? TryLoadXml(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml) || xml.Length > MaxPayloadLength) return null;
        try
        {
            using var stringReader = new StringReader(xml);
            using var reader = XmlReader.Create(stringReader, ReaderSettings);
            return XDocument.Load(reader, LoadOptions.None);
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    internal static string? ResolveText(string? raw, IReadOnlyDictionary<string, string>? data)
    {
        if (raw is null) return null;
        var text = raw.Trim();
        if (text.Length == 0) return null;
        if (data is { Count: > 0 } && text.Contains('{'))
        {
            var sb = new StringBuilder(text.Length);
            var index = 0;
            while (index < text.Length)
            {
                var open = text.IndexOf('{', index);
                if (open < 0)
                {
                    sb.Append(text, index, text.Length - index);
                    break;
                }
                sb.Append(text, index, open - index);
                var close = text.IndexOf('}', open + 1);
                if (close < 0)
                {
                    sb.Append(text, open, text.Length - open);
                    break;
                }
                var key = text.Substring(open + 1, close - open - 1);
                if (key.Length > 0 && data.TryGetValue(key, out var replacement))
                    sb.Append(replacement);
                else
                    sb.Append(text, open, close - open + 1);
                index = close + 1;
            }
            text = sb.ToString().Trim();
        }
        if (text.Length == 0) return null;
        return text.Length <= MaxTextLength ? text : text[..MaxTextLength];
    }

    private static string? CombineSource(string? baseUri, string? src)
    {
        if (string.IsNullOrWhiteSpace(src)) return null;
        var trimmed = src.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal) || Path.IsPathFullyQualified(trimmed))
            return trimmed;
        if (string.IsNullOrWhiteSpace(baseUri))
            return trimmed;
        var prefix = baseUri.Trim();
        return prefix.EndsWith('/') || prefix.EndsWith('\\')
            ? prefix + trimmed.TrimStart('/', '\\')
            : prefix + "/" + trimmed.TrimStart('/', '\\');
    }

    private static bool NameEquals(XElement element, string localName) =>
        string.Equals(element.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase);

    private static string? Attr(XElement element, string name) =>
        element.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static bool ParseBool(string? raw) =>
        string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase) || raw?.Trim() == "1";

    private static int? ParsePositiveInt(string? raw, int max) =>
        int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? Math.Min(value, max) : null;

    private static int? ParseOverlay(string? raw) =>
        int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, 0, 100) : null;

    private static LiveTileBranding ParseBranding(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "none" => LiveTileBranding.None,
        "name" => LiveTileBranding.Name,
        "logo" => LiveTileBranding.Logo,
        "nameandlogo" => LiveTileBranding.NameAndLogo,
        _ => LiveTileBranding.Auto,
    };

    private static LiveTileStacking ParseStacking(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "center" => LiveTileStacking.Center,
        "bottom" => LiveTileStacking.Bottom,
        _ => LiveTileStacking.Top,
    };

    private static LiveTileTextAlign ParseAlign(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "left" => LiveTileTextAlign.Left,
        "center" => LiveTileTextAlign.Center,
        "right" => LiveTileTextAlign.Right,
        _ => LiveTileTextAlign.Auto,
    };

    private static LiveTileImagePlacement ParseImagePlacement(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "background" => LiveTileImagePlacement.Background,
        "peek" => LiveTileImagePlacement.Peek,
        _ => LiveTileImagePlacement.Inline,
    };

    private static LiveTileTextStyle ParseTextStyle(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "caption" => LiveTileTextStyle.Caption,
        "captionsubtle" => LiveTileTextStyle.CaptionSubtle,
        "body" => LiveTileTextStyle.Body,
        "bodysubtle" => LiveTileTextStyle.BodySubtle,
        "base" => LiveTileTextStyle.Base,
        "basesubtle" => LiveTileTextStyle.BaseSubtle,
        "subtitle" => LiveTileTextStyle.Subtitle,
        "subtitlesubtle" => LiveTileTextStyle.SubtitleSubtle,
        "title" => LiveTileTextStyle.Title,
        "titlesubtle" => LiveTileTextStyle.TitleSubtle,
        "titlenumeral" => LiveTileTextStyle.TitleNumeral,
        "subheader" => LiveTileTextStyle.Subheader,
        "subheadersubtle" => LiveTileTextStyle.SubheaderSubtle,
        "subheadernumeral" => LiveTileTextStyle.SubheaderNumeral,
        "header" => LiveTileTextStyle.Header,
        "headersubtle" => LiveTileTextStyle.HeaderSubtle,
        "headernumeral" => LiveTileTextStyle.HeaderNumeral,
        _ => LiveTileTextStyle.Body,
    };
}
