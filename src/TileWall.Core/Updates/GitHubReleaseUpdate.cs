using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace TileWall.Core.Updates;

internal static class GitHubReleaseUpdate
{
    internal const int MaxResponseBytes = 256 * 1024;
    internal static readonly Uri LatestRelease = new("https://api.github.com/repos/GitRuozhi/TileWall/releases/latest");
    private const string ReleaseUrl = "https://github.com/GitRuozhi/TileWall/releases/tag/";

    internal static Version? ParseTag(string? tag)
    {
        if (tag is null || tag.Length is < 5 or > 13 || tag[0] != 'V') return null;
        var dot = tag.IndexOf('.');
        if (dot < 2 || !int.TryParse(tag.AsSpan(1, dot - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(tag.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var minorAndPatch) ||
            major > ushort.MaxValue || minorAndPatch / 10 > ushort.MaxValue ||
            tag != FormattableString.Invariant($"V{major}.{minorAndPatch:D2}")) return null;
        return new Version(major, minorAndPatch / 10, minorAndPatch % 10, 0);
    }

    internal static Uri? ReleasePage(string? tag) => ParseTag(tag) is null ? null : new Uri(ReleaseUrl + tag);

    internal static async Task<UpdateNotice?> CheckAsync(HttpClient client, Version installed, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestRelease);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("TileWall", null));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxResponseBytes) return null;

        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[MaxResponseBytes + 1];
        var length = 0;
        while (length < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
        }
        if (length > MaxResponseBytes) return null;

        try { return NewerRelease(bytes.AsMemory(0, length), installed); }
        catch (JsonException) { return null; }
    }

    private static UpdateNotice? NewerRelease(ReadOnlyMemory<byte> bytes, Version installed)
    {
        using var json = JsonDocument.Parse(bytes);
        var release = json.RootElement;
        if (release.ValueKind != JsonValueKind.Object ||
            release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True ||
            release.TryGetProperty("prerelease", out var prerelease) && prerelease.ValueKind == JsonValueKind.True ||
            !release.TryGetProperty("tag_name", out var field) || field.ValueKind != JsonValueKind.String) return null;

        var tag = field.GetString();
        return ParseTag(tag) is { } version && version > installed ? new UpdateNotice(UpdateChannel.GitHub, tag) : null;
    }
}
