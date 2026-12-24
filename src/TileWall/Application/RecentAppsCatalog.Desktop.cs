using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using TileWall.Core.Application;
using TileWall.Core.Configuration;
using TileWall.Core.Entries;
using TileWall.Core.Import;
using TileWall.Core.Shell;
using TileWall.Core.Storage;

namespace TileWall.ApplicationModel;

internal sealed partial class RecentAppsCatalog
{
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly RegistrationRoot[] RegistrationRoots = Environment.Is64BitOperatingSystem
        ? [new(RegistryHive.CurrentUser, RegistryView.Default), new(RegistryHive.LocalMachine, RegistryView.Registry64),
            new(RegistryHive.LocalMachine, RegistryView.Registry32)]
        : [new(RegistryHive.CurrentUser, RegistryView.Default), new(RegistryHive.LocalMachine, RegistryView.Default)];

    private readonly Dictionary<RegistrationRoot, Registration[]> _registrations = [];
    private readonly Dictionary<string, ShortcutOwnership> _shortcutOwners = new(IdentityComparer);

    private (bool Ready, DesktopObservation[] Products) ObserveDesktop(Snapshot previous,
        StartMenuCatalogSnapshot programs, IReadOnlyList<NativeImportEntry> apps, bool appsComplete,
        CancellationToken token)
    {
        ReadChangedRegistrations(token);
        if (_registrations.Count != RegistrationRoots.Length || programs.Refreshing && !programs.IconPreparing ||
            programs.ErrorCode == "RefreshFailed" || programs.Roots.Count == 0 ||
            programs.Roots.Any(root => !root.Complete))
            return (previous.DesktopReady, previous.Desktop);

        var now = DateTimeOffset.UtcNow;
        var localUtcOffset = TimeZoneInfo.Local.GetUtcOffset(now.UtcDateTime);

        var registrations = _registrations.Values.SelectMany(items => items)
            .ToDictionary(item => item.Key, IdentityComparer);
        var previousByKey = previous.Desktop.ToDictionary(item => item.Registration.Key, IdentityComparer);
        var removed = previous.Desktop.Where(item => !registrations.ContainsKey(item.Registration.Key)).ToArray();
        var byProductCode = registrations.Values.Where(item => item.ProductCode is not null)
            .ToLookup(item => item.ProductCode!.Value);
        var registrationDescriptors = registrations.Values.Select(item => new DesktopRegistrationDescriptor(
            item.Key, item.DisplayName, item.DisplayExecutable, item.InstallLocation, item.UninstallDirectory,
            item.ParentKeyName is not null)).ToArray();
        var pathIndex = RecentDesktopAppRules.CreatePathIndex(registrationDescriptors);

        var candidates = new Dictionary<string, List<DesktopEntry>>(IdentityComparer);
        var seenShortcuts = new HashSet<string>(IdentityComparer);
        var eligibleShortcuts = new List<(DesktopShortcutDescriptor Descriptor, DesktopEntry Entry)>();
        var matchedShortcutKeys = new HashSet<string>(IdentityComparer);
        var claimedTargetKeys = new HashSet<string>(IdentityComparer);
        var shortcuts = programs.Sources.Where(IsLaunchShortcut).ToArray();
        ReadShortcutOwners(shortcuts, token);
        foreach (var source in shortcuts)
        {
            token.ThrowIfCancellationRequested();
            var candidate = source.Candidate;
            var identity = source.Identity!;
            seenShortcuts.Add(candidate.SourceKey);
            var owner = source.MsiAdvertised ? _shortcutOwners.GetValueOrDefault(candidate.SourceKey) : null;
            var executable = owner?.Executable ?? ExecutablePath(identity.Target);
            if (executable is null || (owner?.Executable is null && source.TargetAvailability != ImportTargetAvailability.Available) ||
                source.TargetIsDirectory) continue;
            var entry = new NativeImportEntry(candidate.SourceKey, candidate.DisplayName, candidate.FullPath,
                NativeImportTarget.Shortcut, candidate.RelativeDir, false, false, candidate.FullPath,
                source.SourceSha256, Identity: identity, Availability: ImportTargetAvailability.Available)
            { LinkedTargetPath = executable };
            var owners = owner?.ProductCode is { } code ? byProductCode[code] : null;
            Registration? registration = owners is null ? MatchPath(executable) : owners
                .OrderByDescending(item => item.Root.Hive == (candidate.Source == SourceKind.User
                    ? RegistryHive.CurrentUser : RegistryHive.LocalMachine)).FirstOrDefault();
            var dependency = source.Dependencies.FirstOrDefault(item => item.Available && IdentityComparer.Equals(item.Path, executable));
            var shortcutStamp = dependency is null ? null : new ExecutableStamp(dependency.Length, dependency.LastWriteUtcTicks);
            if (TryCreateDesktopEntry(entry, executable, shortcutStamp) is not { } desktopEntry) continue;
            eligibleShortcuts.Add((new DesktopShortcutDescriptor(entry.Key, entry.Name, executable, desktopEntry.TargetKey), desktopEntry));
            if (AddCandidate(registration, desktopEntry))
            {
                matchedShortcutKeys.Add(entry.Key);
                claimedTargetKeys.Add(desktopEntry.TargetKey);
            }
            else if (owner?.ProductCode is not null)
            {
                // Advertised MSI shortcut with an authoritative ProductCode must not be re-bound by name.
                matchedShortcutKeys.Add(entry.Key);
            }
        }
        foreach (var stale in _shortcutOwners.Keys.Where(key => !seenShortcuts.Contains(key)).ToArray())
            _shortcutOwners.Remove(stale);
        if (appsComplete)
            foreach (var app in apps)
            {
                token.ThrowIfCancellationRequested();
                if (app is not { Stale: false, Error: null, AppSource: not null, PackageFullName: null,
                        Identity: { IsUrl: false }, Directory: false, TargetIsDirectory: false,
                        Availability: ImportTargetAvailability.Available, Exclusion: StartMenuExclusion.None }) continue;
                var executable = ExecutablePath(app.LinkedTargetPath ?? app.Identity.Target);
                if (executable is not null && TryCreateDesktopEntry(app, executable, null) is { } desktopEntry &&
                    AddCandidate(MatchPath(executable), desktopEntry))
                    claimedTargetKeys.Add(desktopEntry.TargetKey);
            }

        var matchedRegistrationKeys = candidates.Keys.ToHashSet(IdentityComparer);
        var nameMatches = RecentDesktopAppRules.MatchUnmatchedByUniqueName(
            registrationDescriptors,
            matchedRegistrationKeys,
            eligibleShortcuts.Select(item => item.Descriptor),
            matchedShortcutKeys,
            claimedTargetKeys);
        if (nameMatches.Count != 0)
            foreach (var (descriptor, desktopEntry) in eligibleShortcuts)
                if (nameMatches.TryGetValue(descriptor.Key, out var registrationKey) &&
                    registrations.TryGetValue(registrationKey, out var matchedRegistration))
                    AddCandidate(matchedRegistration, desktopEntry);

        var result = new List<DesktopObservation>(registrations.Count);
        var entries = new Dictionary<string, NativeImportEntry>(IdentityComparer);
        var executables = new HashSet<string>(IdentityComparer);
        var changedExecutables = TakeDirtyExecutables();
        foreach (var registration in registrations.Values.OrderBy(item => item.Key, IdentityComparer))
        {
            token.ThrowIfCancellationRequested();
            var prior = previousByKey.GetValueOrDefault(registration.Key);
            var main = PickMainEntry(registration, candidates.GetValueOrDefault(registration.Key), prior?.EntryKey);
            var upgradeCode = prior is null || prior.Registration.DisplayVersion != registration.DisplayVersion
                ? null : prior.UpgradeCode;
            if (upgradeCode is null && main is not null && registration.ProductCode is { } product)
                upgradeCode = ReadUpgradeCode(product);
            if (prior is null && previous.DesktopReady)
                prior = FindPredecessor(registration, upgradeCode, main, removed);

            var sameExecutable = main is not null && prior is not null &&
                IdentityComparer.Equals(main.Executable, prior.ExecutablePath);
            var stamp = main is null ? null : changedExecutables.Contains(main.Executable) ||
                main.Stamp is null || sameExecutable && main.Stamp != prior!.Stamp
                ? ObserveExecutable(main.Executable) : main.Stamp;
            var productVersion = main is not null && stamp is not null
                ? sameExecutable && stamp == prior!.Stamp && prior.ProductVersion is not null
                    ? prior.ProductVersion : ReadExecutableVersion(main.Executable, stamp)
                : null;
            var displayVersion = registration.DisplayVersion ?? prior?.Registration.DisplayVersion;
            var msiTime = main is not null ? MsiCompletionTime(registration, registrations.Values) : null;
            var timestamp = RecentDesktopAppRules.ResolveRecentAt(
                new DesktopRecencyInput(
                    IsPatch: registration.ParentKeyName is not null,
                    InstallDate: registration.InstallDate,
                    LastWriteUtc: registration.LastWriteUtc,
                    MsiCompletionTime: msiTime),
                now,
                Retention,
                localUtcOffset);
            result.Add(new(registration with { DisplayVersion = displayVersion }, upgradeCode,
                main?.Entry.Key ?? prior?.EntryKey, main?.Executable ?? prior?.ExecutablePath,
                productVersion ?? (sameExecutable || main is null ? prior?.ProductVersion : null),
                productVersion is not null ? stamp : sameExecutable || main is null ? prior?.Stamp : null,
                timestamp));
            if (main is not null)
            {
                executables.Add(main.Executable);
                entries[registration.Key] = main.Entry.AppSource is null && stamp is not null ? main.Entry with
                {
                    CompanyStamp = FormattableString.Invariant($"{stamp.Length}:{stamp.LastWriteUtcTicks}"),
                } : main.Entry;
            }
        }

        lock (_monitorGate) _registeredExecutables = executables;
        _desktopEntries.Clear();
        foreach (var entry in entries) _desktopEntries.Add(entry.Key, entry.Value);
        return (true, result.OrderBy(item => item.Registration.Key, IdentityComparer).ToArray());

        Registration? MatchPath(string path) =>
            RecentDesktopAppRules.MatchPath(pathIndex, path) is { } key ? registrations.GetValueOrDefault(key) : null;

        bool AddCandidate(Registration? registration, DesktopEntry desktopEntry)
        {
            if (registration is null) return false;
            if (registration.ParentKeyName is { } parent)
            {
                if (!registrations.TryGetValue(RegistrationKey(registration.Root, parent), out var parentRegistration) ||
                    parentRegistration.ParentKeyName is not null) return false;
                registration = parentRegistration;
            }
            if (!candidates.TryGetValue(registration.Key, out var group)) candidates.Add(registration.Key, group = []);
            group.Add(desktopEntry);
            return true;
        }
    }

    private static DesktopEntry? TryCreateDesktopEntry(NativeImportEntry entry, string executable, ExecutableStamp? stamp)
    {
        var identity = entry.Identity!;
        var actual = LaunchIdentityService.ForPath(executable, identity.Arguments, identity.WorkingDirectory);
        if (StartMenuSelectionRules.Classify(entry.Name, actual, false) != StartMenuExclusion.None ||
            AuxiliaryEntry().IsMatch(entry.Name) || AuxiliaryExecutable().IsMatch(Path.GetFileNameWithoutExtension(executable)))
            return null;
        return new(entry, executable, actual.ComparisonTarget(null), stamp);
    }

    private static bool IsLaunchShortcut(StartMenuCachedSource source) =>
        source is { Stale: false, ErrorCode: null, Identity.IsUrl: false, Candidate.Kind: EntryKind.Lnk,
            Candidate.IsImportable: true } && StartMenuSourceCache.IsHash(source.SourceSha256) &&
        !source.Candidate.RelativeDir.Split('\\', '/').Any(segment => IdentityComparer.Equals(segment, "Startup"));

    private static DesktopEntry? PickMainEntry(Registration product, List<DesktopEntry>? candidates, string? priorEntry)
    {
        if (candidates is null) return null;
        var productName = ProductDisplayName(product.DisplayName);
        var ranked = candidates.Select(candidate => (
                Candidate: candidate,
                Score: Score(candidate),
                NoArgs: string.IsNullOrWhiteSpace(candidate.Entry.Identity?.Arguments),
                Depth: RelativeDepth(Path.GetDirectoryName(candidate.Entry.SourcePath ?? candidate.Entry.Target)),
                NameLength: candidate.Entry.Name.Length))
            .GroupBy(item => item.Candidate.TargetKey, IdentityComparer)
            .Select(group => group.OrderByDescending(item => item.Score)
                .ThenByDescending(item => item.Candidate.Entry.Kind == NativeImportTarget.Shortcut)
                .ThenByDescending(item => item.NoArgs)
                .ThenBy(item => item.Depth)
                .ThenBy(item => item.NameLength)
                .ThenBy(item => item.Candidate.Entry.Key, IdentityComparer).First())
            .OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.NoArgs)
            .ThenBy(item => item.Depth)
            .ThenBy(item => item.NameLength)
            .Take(2).ToArray();
        if (ranked.Length == 0) return null;
        if (ranked.Length == 1) return ranked[0].Candidate;
        var first = ranked[0];
        var second = ranked[1];
        if (first.Score != second.Score ||
            first.NoArgs != second.NoArgs ||
            first.Depth != second.Depth ||
            first.NameLength != second.NameLength)
            return first.Candidate;
        return null;

        int Score(DesktopEntry candidate)
        {
            if (IdentityComparer.Equals(candidate.Executable, product.DisplayExecutable)) return 4;
            if (IdentityComparer.Equals(ProductDisplayName(candidate.Entry.Name), productName)) return 3;
            if (IdentityComparer.Equals(candidate.Entry.Key, priorEntry)) return 2;
            return 1;
        }

        static int RelativeDepth(string? relativeDir) =>
            string.IsNullOrWhiteSpace(relativeDir)
                ? 0
                : relativeDir.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static DesktopObservation? FindPredecessor(
        Registration current, Guid? upgradeCode, DesktopEntry? main, DesktopObservation[] removed)
    {
        var possible = removed.Where(old => old.Registration.Root == current.Root &&
            (upgradeCode is not null && old.UpgradeCode == upgradeCode ||
             IdentityComparer.Equals(ProductDisplayName(old.Registration.DisplayName), ProductDisplayName(current.DisplayName)) &&
             !string.IsNullOrWhiteSpace(current.Publisher) && IdentityComparer.Equals(current.Publisher, old.Registration.Publisher) ||
             main is not null && IdentityComparer.Equals(main.Executable, old.ExecutablePath))).ToArray();
        if (possible.Length != 1) return null;
        var prior = possible[0];
        var sameMain = main is not null && IdentityComparer.Equals(main.Executable, prior.ExecutablePath);
        return upgradeCode is not null && prior.UpgradeCode == upgradeCode ||
            sameMain && !string.IsNullOrWhiteSpace(current.Publisher) &&
            IdentityComparer.Equals(current.Publisher, prior.Registration.Publisher) ? prior : null;
    }

    private void ReadChangedRegistrations(CancellationToken token)
    {
        foreach (var root in DirtyRegistrationRoots())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var hive = RegistryKey.OpenBaseKey(root.Hive, root.View);
                using var uninstall = hive.OpenSubKey(UninstallPath);
                var records = new List<Registration>();
                if (uninstall is not null)
                    foreach (var key in uninstall.GetSubKeyNames())
                    {
                        token.ThrowIfCancellationRequested();
                        using var entry = uninstall.OpenSubKey(key) ?? throw new IOException("Install registrations changed during enumeration.");
                        if (RegistrationString(entry, "DisplayName") is not { } displayName ||
                            RegistrationString(entry, "ReleaseType") is not null) continue;
                        var productCode = entry.GetValue("WindowsInstaller") is 1 && Guid.TryParse(key, out var product)
                            ? product : (Guid?)null;
                        var installDate = RecentDesktopAppRules.ParseInstallDate(RegistrationString(entry, "InstallDate"));
                        var lastWriteUtc = ReadKeyLastWriteUtc(entry);
                        var uninstallDirectory = RecentDesktopAppRules.ExtractUninstallDirectory(
                            RegistrationString(entry, "UninstallString"),
                            RegistrationString(entry, "QuietUninstallString"));
                        records.Add(new(root, key, displayName, RegistrationString(entry, "Publisher"),
                            RegistrationString(entry, "DisplayVersion"), productCode,
                            InstallationDirectory(RegistrationString(entry, "InstallLocation")),
                            DisplayExecutable(RegistrationString(entry, "DisplayIcon")),
                            RegistrationString(entry, "ParentKeyName"),
                            installDate,
                            lastWriteUtc,
                            uninstallDirectory));
                    }
                _registrations[root] = records.ToArray();
            }
            catch (Exception ex) when (SourceReadFailure(ex))
            {
                MarkRegistryDirty(root);
                AppLog.Warn("RecentApps", $"Install registration read deferred: {ex.GetType().Name}");
            }
        }
    }

    private static string? RegistrationString(RegistryKey key, string name) =>
        key.GetValue(name) is string text && text.Trim() is { Length: > 0 and <= 32768 } value &&
        !value.Contains('\0') ? value : null;

    private static string RegistrationKey(RegistrationRoot root, string name) => $"{(int)root.Hive}:{(int)root.View}:{name}";

    private static string? DisplayExecutable(string? icon)
    {
        if (icon is null) return null;
        var separator = icon.LastIndexOf(',');
        if (separator >= 0 && int.TryParse(icon.AsSpan(separator + 1), out _)) icon = icon[..separator];
        return ExecutablePath(icon.Trim().Trim('"'));
    }

    private static string? ExecutablePath(string? path) =>
        LocalPath(path) is { } full && Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase) ? full : null;

    private static string? InstallationDirectory(string? path)
    {
        var full = LocalPath(path?.Trim('"'));
        if (full is null) return null;
        full = Path.TrimEndingDirectorySeparator(full);
        var parent = Path.GetDirectoryName(full);
        if (parent is null || IdentityComparer.Equals(parent, Path.GetPathRoot(full))) return null;
        return full;
    }

    private static string? LocalPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var path = Environment.ExpandEnvironmentVariables(value).Replace('/', '\\');
            return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
                ? Path.GetFullPath(path) : null;
        }
        catch (ArgumentException) { return null; }
    }

    private static ExecutableStamp? ObserveExecutable(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
            return new(info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch (Exception ex) when (SourceReadFailure(ex)) { return null; }
    }

    private static string? ReadExecutableVersion(string path, ExecutableStamp stamp)
    {
        try
        {
            var parent = Path.GetDirectoryName(path)!;
            var paths = new WallStoragePaths(new LocalFileStore(), parent);
            paths.Guard(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != stamp.Length || ObserveExecutable(path) != stamp) return null;
            var version = FileVersionInfo.GetVersionInfo(path);
            paths.Guard(path);
            if (ObserveExecutable(path) != stamp || version.ProductVersion is null) return null;
            return ParseVersion(version.ProductVersion)?.ToString() ??
                new Version(version.ProductMajorPart, version.ProductMinorPart, version.ProductBuildPart, version.ProductPrivatePart).ToString();
        }
        catch (Exception ex) when (SourceReadFailure(ex)) { return null; }
    }

    private static string ProductDisplayName(string name) => RecentDesktopAppRules.NormalizeProductName(name);

    private static DateTimeOffset? ReadKeyLastWriteUtc(RegistryKey key)
    {
        if (RegQueryInfoKeyW(key.Handle, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, out var fileTime) != 0 || fileTime <= 0)
            return null;
        try { return new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime)); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegQueryInfoKeyW(SafeRegistryHandle hKey, nint lpClass, nint lpcchClass,
        nint lpReserved, nint lpcSubKeys, nint lpcbMaxSubKeyLen, nint lpcbMaxClassLen, nint lpcValues,
        nint lpcbMaxValueNameLen, nint lpcbMaxValueLen, nint lpcbSecurityDescriptor, out long lpftLastWriteTime);

    [GeneratedRegex(@"(?:\b(?:license manager|activation|diagnostics?|configuration|settings|task scheduler|queue manager|network monitor|background downloader|safe mode|support assistant)\b|诊断|許可管理|许可管理|后台下载|设置向导|設定精靈|性能测试|效能測試|快速启动|快速啟動)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuxiliaryEntry();
    [GeneratedRegex(@"^(?:setup|install|installer|uninstall(?:er)?|unins\d*|update|updater|repair|diagnostics?|licen[cs]e(?:manager)?)(?:[-_. ].*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuxiliaryExecutable();

    private readonly record struct RegistrationRoot(RegistryHive Hive, RegistryView View);
    private sealed record Registration(RegistrationRoot Root, string Subkey, string DisplayName, string? Publisher,
        string? DisplayVersion, Guid? ProductCode, string? InstallLocation, string? DisplayExecutable, string? ParentKeyName,
        DateOnly? InstallDate = null, DateTimeOffset? LastWriteUtc = null, string? UninstallDirectory = null)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string Key => RegistrationKey(Root, Subkey);
    }
    private sealed record ShortcutOwnership(string Sha256, Guid? ProductCode, string? Executable);
    private sealed record DesktopEntry(NativeImportEntry Entry, string Executable, string TargetKey, ExecutableStamp? Stamp);
    private sealed record ExecutableStamp(long Length, long LastWriteUtcTicks);
    private sealed record DesktopObservation(Registration Registration, Guid? UpgradeCode, string? EntryKey,
        string? ExecutablePath, string? ProductVersion, ExecutableStamp? Stamp, DateTimeOffset? RecentAt);
}
