using System.Text;

namespace TileWall.ApplicationModel;

internal sealed record MsiInstallCompletion(string ProductName, string Version, string Publisher,
    DateTimeOffset CompletedAt, Guid? ProductCode, int EventId)
{
    internal string? UserId { get; init; }
}

internal static class MsiInstallHistory
{
    internal static IReadOnlyList<MsiInstallCompletion> Read(DateTimeOffset since, DateTimeOffset through, CancellationToken token)
    {
        if (through < since) return [];
        var time = WindowsInstallEventLog.TimeRange(since, through);
        var events = WindowsInstallEventLog.Read("Application",
            $"*[System[Provider[@Name='MsiInstaller'] and (EventID=1033 or EventID=1036) and {time}]]", token);
        var results = new List<MsiInstallCompletion>(events.Count);
        foreach (var entry in events)
        {
            token.ThrowIfCancellationRequested();
            // The documented insertion strings place the result code before the manufacturer.
            // Patch completion has one additional insertion string before the result code.
            var statusIndex = entry.Id == 1036 ? 4 : 3;
            if (entry.Values.Count <= statusIndex + 1 || entry.Values[statusIndex] != "0") continue;
            var name = entry.Values[0].Trim();
            var version = entry.Values[1].Trim();
            var publisher = entry.Values[statusIndex + 1].Trim();
            var productCode = ProductCode(entry);
            if (name.Length == 0 || version.Length == 0 || publisher.Length == 0 && productCode is null) continue;
            results.Add(new(name, version, publisher, entry.CompletedAt, productCode, entry.Id) { UserId = entry.UserId });
        }
        return results;
    }

    private static Guid? ProductCode(WindowsInstallEvent entry)
    {
        if (Guid.TryParse(entry.Fields.GetValueOrDefault("ProductCode"), out var explicitCode)) return explicitCode;
        // Classic MsiInstaller events can begin their binary payload with the braced ASCII product code.
        const int guidHexLength = 38 * 2;
        if (entry.Binary is not { Length: >= guidHexLength } binary ||
            !binary.StartsWith("7B", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var candidate = Encoding.ASCII.GetString(Convert.FromHexString(binary.AsSpan(0, guidHexLength)));
            return Guid.TryParseExact(candidate, "B", out var code) ? code : null;
        }
        catch (FormatException) { return null; }
    }
}
