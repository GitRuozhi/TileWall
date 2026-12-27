using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TileWall.Core.Notifications;

/// <summary>Safe XML parser for Windows Toast payloads (ToastGeneric and legacy Toast templates).</summary>
public static class ToastXmlParser
{
    public const int MaxPayloadLength = 65536;
    private const int MaxDepth = 6;
    private const int MaxNodes = 64;
    private const int MaxTextLength = 1024;

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxPayloadLength,
        MaxCharactersFromEntities = 1024,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
    };

    public readonly record struct ParsedToastContent(string? Title, string? Body)
    {
        public bool IsEmpty => string.IsNullOrWhiteSpace(Title) && string.IsNullOrWhiteSpace(Body);
    }

    public static ParsedToastContent Parse(string? xml, IReadOnlyDictionary<string, string>? data = null)
    {
        var doc = TryLoadXml(xml);
        if (doc?.Root is not { } root || !NameEquals(root, "toast"))
            return default;

        var visual = root.Elements().FirstOrDefault(e => NameEquals(e, "visual"));
        if (visual is null)
            return default;

        var binding = visual.Elements().FirstOrDefault(e =>
                          NameEquals(e, "binding") &&
                          string.Equals(Attr(e, "template")?.Trim(), "ToastGeneric", StringComparison.OrdinalIgnoreCase))
                      ?? visual.Elements().FirstOrDefault(e => NameEquals(e, "binding"));
        if (binding is null)
            return default;

        var texts = new List<string>();
        string? attribution = null;
        string? progressFallback = null;
        var nodeCount = 0;

        CollectBindingContent(binding, data, depth: 0, texts, ref attribution, ref progressFallback, ref nodeCount);

        string? title = texts.Count > 0 ? texts[0] : null;
        string? body = null;
        if (texts.Count > 1)
        {
            body = string.Join("\n", texts.Skip(1));
        }
        else if (!string.IsNullOrWhiteSpace(progressFallback))
        {
            body = progressFallback;
        }
        else if (!string.IsNullOrWhiteSpace(attribution))
        {
            body = attribution;
        }

        if (title is null && body is not null)
        {
            title = body;
            body = null;
        }

        return new ParsedToastContent(Truncate(title), Truncate(body));
    }

    private static void CollectBindingContent(
        XElement parent,
        IReadOnlyDictionary<string, string>? data,
        int depth,
        List<string> texts,
        ref string? attribution,
        ref string? progressFallback,
        ref int nodeCount)
    {
        if (depth >= MaxDepth || nodeCount >= MaxNodes) return;

        foreach (var element in parent.Elements())
        {
            if (nodeCount >= MaxNodes) break;

            // Explicitly ignore interactive action elements and non-visual audio/command nodes.
            if (NameEquals(element, "actions") || NameEquals(element, "audio") || NameEquals(element, "commands"))
                continue;

            if (NameEquals(element, "text"))
            {
                nodeCount++;
                var resolved = ResolveText(element.Value, data);
                if (string.IsNullOrWhiteSpace(resolved)) continue;
                var placement = Attr(element, "placement")?.Trim();
                if (string.Equals(placement, "attribution", StringComparison.OrdinalIgnoreCase))
                {
                    attribution ??= resolved;
                    continue;
                }
                texts.Add(resolved);
            }
            else if (NameEquals(element, "progress"))
            {
                nodeCount++;
                var parts = new List<string>(3);
                if (ResolveText(Attr(element, "title"), data) is { } pTitle) parts.Add(pTitle);
                if (ResolveText(Attr(element, "status"), data) is { } pStatus) parts.Add(pStatus);
                if (ResolveText(Attr(element, "valueStringOverride"), data) is { } pValue) parts.Add(pValue);
                if (parts.Count > 0)
                    progressFallback ??= string.Join(" · ", parts);
            }
            else if (NameEquals(element, "group") || NameEquals(element, "subgroup"))
            {
                nodeCount++;
                CollectBindingContent(element, data, depth + 1, texts, ref attribution, ref progressFallback, ref nodeCount);
            }
        }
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
        var text = NormalizeWhitespace(raw);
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
            text = NormalizeWhitespace(sb.ToString());
        }
        return text.Length == 0 ? null : Truncate(text);
    }

    private static string NormalizeWhitespace(string value)
    {
        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        return normalized;
    }

    private static string? Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        return value.Length <= MaxTextLength ? value : value[..MaxTextLength];
    }

    private static bool NameEquals(XElement element, string localName) =>
        string.Equals(element.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase);

    private static string? Attr(XElement element, string name) =>
        element.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;
}
