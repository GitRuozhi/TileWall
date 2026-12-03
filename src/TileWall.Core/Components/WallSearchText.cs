using TinyPinyin;

namespace TileWall.Core.Components;

internal sealed class WallSearchText(string title, string target)
{
    private readonly string[] _fields = [title, target];
    private string[]? _phonetic;

    internal bool Matches(string query, string compactQuery)
    {
        if (_fields.Any(field => field.Contains(query, StringComparison.OrdinalIgnoreCase))) return true;
        if (compactQuery.Length == 0) return false;
        _phonetic ??= _fields.Where(field => field.Any(PinyinHelper.IsChinese)).SelectMany(field => new[]
        {
            Compact(PinyinHelper.GetPinyin(field, string.Empty)),
            Compact(PinyinHelper.GetPinyinInitials(field)),
        }).ToArray();
        return _phonetic.Any(field => field.Contains(compactQuery, StringComparison.OrdinalIgnoreCase));
    }

    internal static string PhoneticQuery(string query)
    {
        var compact = Compact(query);
        return compact.All(char.IsAsciiLetterOrDigit) ? compact : string.Empty;
    }

    private static string Compact(string value) => string.Concat(value.Where(character => !char.IsWhiteSpace(character)));
}
