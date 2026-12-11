using System.Globalization;
using System.Security.Principal;

namespace TileWall.ApplicationModel;

internal sealed record AppxInstallCompletion(string PackageFullName, DateTimeOffset CompletedAt);

internal static class AppxInstallHistory
{
    private const string Channel = "Microsoft-Windows-AppXDeploymentServer/Operational";
    private const string Provider = "Microsoft-Windows-AppXDeployment-Server";
    private const int CompletionEvent = 400;
    private const int BundlePayloadEvent = 478;
    private const int DeploymentListEvent = 855;
    private const string Add = "1";
    private const string Register = "6";
    private const int MainPackage = 0x1;
    private const int BundlePackage = 0x8;

    internal static IReadOnlyList<AppxInstallCompletion> Read(DateTimeOffset since, DateTimeOffset through,
        CancellationToken token)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not { } user) return [];

        var query = $"*[System[Provider[@Name='{Provider}'] and (EventID={CompletionEvent} or " +
            $"EventID={BundlePayloadEvent} or EventID={DeploymentListEvent}) and Security[@UserID='{user.Value}'] " +
            $"and {WindowsInstallEventLog.TimeRange(since, through)}]]";
        var events = WindowsInstallEventLog.Read(Channel, query, token);
        var activities = events.Where(entry => entry.Id != CompletionEvent && entry.ActivityId.HasValue)
            .ToLookup(entry => entry.ActivityId.GetValueOrDefault());
        var completions = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

        foreach (var completion in events)
        {
            token.ThrowIfCancellationRequested();
            if (completion.Id != CompletionEvent || !completion.Fields.TryGetValue("DeploymentOperation", out var operation) ||
                operation is not (Add or Register)) continue;

            IEnumerable<WindowsInstallEvent> activity = completion.ActivityId is { } id ? activities[id] : [];
            var changedPackages = operation == Register ? ReadChangedPackages(activity) : null;
            foreach (var package in ReadMainPackages(completion, operation, activity))
            {
                if (changedPackages is not null && !changedPackages.Contains(package)) continue;
                if (!completions.TryGetValue(package, out var previous) || completion.CompletedAt > previous)
                    completions[package] = completion.CompletedAt;
            }
        }

        return completions.Select(pair => new AppxInstallCompletion(pair.Key, pair.Value)).ToArray();
    }

    private static IEnumerable<string> ReadMainPackages(WindowsInstallEvent completion, string operation,
        IEnumerable<WindowsInstallEvent> activity)
    {
        if (ReadPackage(completion) is not { } package) yield break;
        if (package.Type == MainPackage)
        {
            yield return package.Identity.FullName;
            yield break;
        }
        if (package.Type != BundlePackage) yield break;

        foreach (var entry in activity)
        {
            if (entry.Id == BundlePayloadEvent && entry.Fields.GetValueOrDefault("DeploymentOperation") == operation &&
                ReadPackage(entry) is { } payload && payload.Type == MainPackage &&
                StringComparer.OrdinalIgnoreCase.Equals(package.Identity.Family, payload.Identity.Family))
                yield return payload.Identity.FullName;
        }
    }

    private static (int Type, PackageIdentity Identity)? ReadPackage(WindowsInstallEvent entry)
    {
        if (entry.Fields.GetValueOrDefault("IsOptional") != "false" ||
            entry.Fields.GetValueOrDefault("PackageType") is not { } type ||
            !type.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(type.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsedType) ||
            ReadIdentity(entry.Fields.GetValueOrDefault("PackageFullName")) is not { } package)
            return null;

        return (parsedType, package);
    }

    private static HashSet<string> ReadChangedPackages(IEnumerable<WindowsInstallEvent> activity)
    {
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in activity)
        {
            if (entry.Id != DeploymentListEvent || entry.Fields.GetValueOrDefault("PackageMoniker") is not { } list)
                continue;

            // Event 855 carries deployment action lists as event data. A Register operation
            // only qualifies when the exact package was added or replaced in this activity.
            var section = string.Empty;
            PackageIdentity? oldPackage = null;
            foreach (var word in list.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (word.EndsWith(':'))
                {
                    section = word;
                    oldPackage = null;
                }
                else if (section == "addPackageList:" && ReadIdentity(word) is { } added)
                {
                    packages.Add(added.FullName);
                }
                else if (section == "updateList:" && ReadIdentity(word) is { } updated)
                {
                    if (oldPackage is null)
                    {
                        oldPackage = updated;
                        continue;
                    }

                    if (StringComparer.OrdinalIgnoreCase.Equals(oldPackage.Family, updated.Family) &&
                        StringComparer.OrdinalIgnoreCase.Equals(oldPackage.ResourceId, updated.ResourceId) &&
                        oldPackage.Version != updated.Version)
                        packages.Add(updated.FullName);
                    oldPackage = null;
                }
            }
        }

        return packages;
    }

    private static PackageIdentity? ReadIdentity(string? fullName)
    {
        if (string.IsNullOrEmpty(fullName)) return null;
        var parts = fullName.Split('_');
        if (parts.Length != 5 || parts[0].Length == 0 || parts[2].Length == 0 || parts[4].Length == 0 ||
            !Version.TryParse(parts[1], out var version) || version.Revision < 0)
            return null;

        return new PackageIdentity(fullName, $"{parts[0]}_{parts[4]}", parts[3], version);
    }

    private sealed record PackageIdentity(string FullName, string Family, string ResourceId, Version Version);
}
