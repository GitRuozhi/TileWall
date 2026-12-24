using System.Buffers;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TileWall.Core.Application;

internal sealed record DesktopEnvironmentPaths(
    string? WindowsDirectory,
    string? SystemDirectory,
    string? SystemX86Directory,
    string? TempDirectory,
    string? ProgramFilesDirectory,
    string? ProgramFilesX86Directory,
    string? CommonProgramFilesDirectory,
    string? CommonProgramFilesX86Directory,
    string? ProgramDataDirectory,
    string? LocalAppDataDirectory,
    string? RoamingAppDataDirectory,
    string? UserProfileDirectory,
    Func<string, string>? ExpandEnvironmentVariables = null)
{
    public static DesktopEnvironmentPaths Current { get; } = CreateCurrent();

    private static DesktopEnvironmentPaths CreateCurrent() => new(
        SafeSpecialFolder(Environment.SpecialFolder.Windows),
        SafeSpecialFolder(Environment.SpecialFolder.System),
        SafeSpecialFolder(Environment.SpecialFolder.SystemX86),
        SafeTempPath(),
        SafeSpecialFolder(Environment.SpecialFolder.ProgramFiles),
        SafeSpecialFolder(Environment.SpecialFolder.ProgramFilesX86),
        SafeSpecialFolder(Environment.SpecialFolder.CommonProgramFiles),
        SafeSpecialFolder(Environment.SpecialFolder.CommonProgramFilesX86),
        SafeSpecialFolder(Environment.SpecialFolder.CommonApplicationData),
        SafeSpecialFolder(Environment.SpecialFolder.LocalApplicationData),
        SafeSpecialFolder(Environment.SpecialFolder.ApplicationData),
        SafeSpecialFolder(Environment.SpecialFolder.UserProfile),
        Environment.ExpandEnvironmentVariables);

    private static string? SafeSpecialFolder(Environment.SpecialFolder folder)
    {
        try
        {
            var value = Environment.GetFolderPath(folder);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (Exception ex) when (ex is ArgumentException or PlatformNotSupportedException) { return null; }
    }

    private static string? SafeTempPath()
    {
        try
        {
            var value = Path.GetTempPath();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException) { return null; }
    }
}

internal sealed record DesktopRegistrationDescriptor(
    string Key,
    string DisplayName,
    string? DisplayExecutable,
    string? InstallLocation,
    string? UninstallDirectory,
    bool IsPatch);

internal sealed record DesktopShortcutDescriptor(
    string Key,
    string DisplayName,
    string Executable,
    string TargetKey);

internal sealed record DesktopPathIndex(
    ILookup<string, string> ByExecutable,
    ILookup<string, string> ByInstallLocation,
    ILookup<string, string> ByUninstallDirectory);

internal sealed record DesktopRecencyInput(
    bool IsPatch,
    DateOnly? InstallDate,
    DateTimeOffset? LastWriteUtc,
    DateTimeOffset? MsiCompletionTime);

/// <summary>Pure matching, UninstallString safety filtering, and system-aligned recency rules for desktop Uninstall registrations.</summary>
internal static partial class RecentDesktopAppRules
{
    private static readonly StringComparer IdentityComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly SearchValues<char> InvalidLocalPathChars = SearchValues.Create(['"', '<', '>', '|', '*', '?', '\0']);
    private static readonly HashSet<string> RejectedUninstallExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "msiexec.exe",
        "cmd.exe",
        "rundll32.exe",
        "powershell.exe",
        "pwsh.exe",
        "wscript.exe",
        "cscript.exe",
    };

    public static DateOnly? ParseInstallDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length != 8) return null;
        if (!DateOnly.TryParseExact(trimmed, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return null;
        return date.Year is >= 1990 and <= 2100 ? date : null;
    }

    public static string? ExtractUninstallDirectory(
        string? uninstallString,
        string? quietUninstallString,
        DesktopEnvironmentPaths? environment = null) =>
        ExtractUninstallDirectoryFromCommand(uninstallString, environment) ??
        ExtractUninstallDirectoryFromCommand(quietUninstallString, environment);

    public static string? ExtractUninstallDirectoryFromCommand(
        string? command,
        DesktopEnvironmentPaths? environment = null)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var env = environment ?? DesktopEnvironmentPaths.Current;
        var expanded = Expand(command.Trim(), env);
        var exeToken = ExtractFirstExecutableToken(expanded);
        if (exeToken is null) return null;

        var fullExe = NormalizeLocalPath(exeToken, env);
        if (fullExe is null || !Path.GetExtension(fullExe).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        var fileName = Path.GetFileName(fullExe);
        if (string.IsNullOrEmpty(fileName) || RejectedUninstallExecutables.Contains(fileName))
            return null;

        var rawDir = Path.GetDirectoryName(fullExe);
        if (string.IsNullOrWhiteSpace(rawDir)) return null;
        var dir = Path.TrimEndingDirectorySeparator(rawDir);

        // Reject drive roots (e.g. "C:\").
        if (Path.GetDirectoryName(dir) is null) return null;

        if (IsUnsafeUninstallDirectory(dir, env)) return null;
        return dir;
    }

    public static string NormalizeProductName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var value = MultiWhitespace().Replace(name.Trim(), " ");
        while (true)
        {
            var updated = TrailingMetadataSuffix().Replace(value, string.Empty).TrimEnd(' ', '-', '_', '–', '—');
            if (updated.Length == value.Length || updated.Length == 0) break;
            value = updated;
        }
        return value;
    }

    public static DesktopPathIndex CreatePathIndex(IEnumerable<DesktopRegistrationDescriptor> registrations)
    {
        var list = registrations as IReadOnlyCollection<DesktopRegistrationDescriptor> ?? registrations.ToArray();
        var byExecutable = list
            .Where(item => !string.IsNullOrWhiteSpace(item.DisplayExecutable))
            .ToLookup(item => item.DisplayExecutable!, item => item.Key, IdentityComparer);
        var byInstallLocation = list
            .Where(item => !string.IsNullOrWhiteSpace(item.InstallLocation))
            .ToLookup(item => Path.TrimEndingDirectorySeparator(item.InstallLocation!), item => item.Key, IdentityComparer);
        var byUninstallDirectory = list
            .Where(item => !item.IsPatch && !string.IsNullOrWhiteSpace(item.UninstallDirectory))
            .ToLookup(item => Path.TrimEndingDirectorySeparator(item.UninstallDirectory!), item => item.Key, IdentityComparer);
        return new(byExecutable, byInstallLocation, byUninstallDirectory);
    }

    public static string? MatchPath(DesktopPathIndex index, string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;

        // Tier 1: DisplayExecutable (exact path).
        var exact = index.ByExecutable[executablePath].Take(2).ToArray();
        if (exact.Length != 0) return exact.Length == 1 ? exact[0] : null;

        // Tier 2: InstallLocation (directory containment).
        for (var dir = Path.GetDirectoryName(executablePath); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            var normalizedDir = Path.TrimEndingDirectorySeparator(dir);
            var matching = index.ByInstallLocation[normalizedDir].Take(2).ToArray();
            if (matching.Length != 0) return matching.Length == 1 ? matching[0] : null;
        }

        // Tier 3: Unambiguous UninstallDirectory (directory containment).
        for (var dir = Path.GetDirectoryName(executablePath); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            var normalizedDir = Path.TrimEndingDirectorySeparator(dir);
            var matching = index.ByUninstallDirectory[normalizedDir].Take(2).ToArray();
            if (matching.Length != 0) return matching.Length == 1 ? matching[0] : null;
        }

        return null;
    }

    /// <summary>
    /// Tier 4 fallback: matches unmatched Start Menu shortcuts to unmatched non-patch registrations
    /// only when the normalized product name is globally unambiguous across both sides.
    /// Returns a map of shortcut key -> registration key.
    /// </summary>
    public static IReadOnlyDictionary<string, string> MatchUnmatchedByUniqueName(
        IEnumerable<DesktopRegistrationDescriptor> registrations,
        IReadOnlySet<string> matchedRegistrationKeys,
        IEnumerable<DesktopShortcutDescriptor> allEligibleShortcuts,
        IReadOnlySet<string> matchedShortcutKeys,
        IReadOnlySet<string> claimedTargetKeys)
    {
        var regsByName = new Dictionary<string, (string? Key, int Count)>(IdentityComparer);
        foreach (var registration in registrations)
        {
            if (registration.IsPatch) continue;
            var normalized = NormalizeProductName(registration.DisplayName);
            if (!IsValidMatchName(normalized)) continue;
            if (regsByName.TryGetValue(normalized, out var existing))
                regsByName[normalized] = (null, existing.Count + 1);
            else
                regsByName[normalized] = (registration.Key, 1);
        }

        var shortcutsByName = new Dictionary<string, ShortcutNameBucket>(IdentityComparer);
        foreach (var shortcut in allEligibleShortcuts)
        {
            var normalized = NormalizeProductName(shortcut.DisplayName);
            if (!IsValidMatchName(normalized)) continue;
            if (!shortcutsByName.TryGetValue(normalized, out var bucket))
            {
                bucket = new ShortcutNameBucket(shortcut.TargetKey);
                shortcutsByName[normalized] = bucket;
            }
            else if (!IdentityComparer.Equals(bucket.TargetKey, shortcut.TargetKey))
            {
                bucket.Ambiguous = true;
            }
            if (!matchedShortcutKeys.Contains(shortcut.Key))
                bucket.UnmatchedShortcutKeys.Add(shortcut.Key);
        }

        var result = new Dictionary<string, string>(IdentityComparer);
        foreach (var (normalizedName, entry) in regsByName)
        {
            if (entry.Count != 1 || entry.Key is not { } registrationKey ||
                matchedRegistrationKeys.Contains(registrationKey))
                continue;
            if (!shortcutsByName.TryGetValue(normalizedName, out var bucket) ||
                bucket.Ambiguous ||
                bucket.UnmatchedShortcutKeys.Count == 0 ||
                claimedTargetKeys.Contains(bucket.TargetKey))
                continue;
            foreach (var shortcutKey in bucket.UnmatchedShortcutKeys)
                result[shortcutKey] = registrationKey;
        }
        return result;
    }

    /// <summary>
    /// Computes the desktop registration install timestamp directly from Windows system truth:
    /// prefers valid InstallDate (refined by same-local-day MsiCompletionTime or LastWriteUtc when newer and not in the future),
    /// prefers newer in-window MsiCompletionTime for MSI upgrades, and falls back to the Uninstall subkey LastWriteUtc when InstallDate is absent.
    /// </summary>
    public static DateTimeOffset? ResolveRecentAt(
        DesktopRecencyInput input,
        DateTimeOffset now,
        TimeSpan retention,
        TimeSpan localUtcOffset)
    {
        if (input.IsPatch) return null;

        var cutoff = now - retention;
        DateTimeOffset? candidate = null;

        if (input.InstallDate is { } installDate)
        {
            var localStart = new DateTimeOffset(
                installDate.Year, installDate.Month, installDate.Day, 0, 0, 0, localUtcOffset).ToUniversalTime();
            var localEnd = localStart.AddDays(1);
            candidate = localStart;

            if (input.MsiCompletionTime is { } msiSameDay &&
                msiSameDay >= localStart && msiSameDay < localEnd && msiSameDay <= now &&
                msiSameDay > candidate)
                candidate = msiSameDay;

            if (input.LastWriteUtc is { } lastWriteSameDay &&
                lastWriteSameDay >= localStart && lastWriteSameDay < localEnd && lastWriteSameDay <= now &&
                lastWriteSameDay > candidate)
                candidate = lastWriteSameDay;
        }
        else if (input.LastWriteUtc is { } lastWrite && lastWrite <= now)
        {
            candidate = lastWrite;
        }

        if (input.MsiCompletionTime is { } msiTime &&
            msiTime > cutoff && msiTime <= now &&
            (candidate is null || msiTime > candidate))
            candidate = msiTime;

        return candidate is { } at && at > cutoff && at <= now ? at : null;
    }

    private static bool IsValidMatchName(string normalized) =>
        normalized.Length >= 2 && normalized.Any(char.IsLetter);

    private static string Expand(string value, DesktopEnvironmentPaths env) =>
        env.ExpandEnvironmentVariables is { } expand ? expand(value) : value;

    private static string? ExtractFirstExecutableToken(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var trimmed = command.Trim();
        if (trimmed[0] == '"')
        {
            var close = trimmed.IndexOf('"', 1);
            if (close <= 1) return null;
            var inside = trimmed[1..close].Trim();
            if (inside.Length == 0) return null;
            if (inside.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return inside;
            return ExtractUnquotedExecutable(inside);
        }
        return ExtractUnquotedExecutable(trimmed);
    }

    private static string? ExtractUnquotedExecutable(string text)
    {
        var searchFrom = 0;
        while (searchFrom < text.Length)
        {
            var index = text.IndexOf(".exe", searchFrom, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return null;
            var end = index + 4;
            if (end == text.Length || char.IsWhiteSpace(text[end]))
            {
                var candidate = text[..end].Trim();
                return candidate.Length > 0 ? candidate : null;
            }
            searchFrom = end;
        }
        return null;
    }

    private static string? NormalizeLocalPath(string? value, DesktopEnvironmentPaths env)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var path = Expand(value.Trim().Trim('"'), env).Replace('/', '\\');
            if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                path.AsSpan().IndexOfAny(InvalidLocalPathChars) >= 0)
                return null;
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return null; }
    }

    private static bool IsUnsafeUninstallDirectory(string dir, DesktopEnvironmentPaths env)
    {
        // Reject Windows / System32 / SysWOW64 / Temp and any of their descendants.
        var windows = NormalizeDir(env.WindowsDirectory, env);
        var system = NormalizeDir(env.SystemDirectory, env);
        var systemX86 = NormalizeDir(env.SystemX86Directory, env);
        var temp = NormalizeDir(env.TempDirectory, env);
        var localAppData = NormalizeDir(env.LocalAppDataDirectory, env);

        if (IsSameOrDescendant(dir, windows) ||
            IsSameOrDescendant(dir, system) ||
            IsSameOrDescendant(dir, systemX86) ||
            IsSameOrDescendant(dir, temp) ||
            (windows is not null && (
                IsSameOrDescendant(dir, Path.Combine(windows, "System32")) ||
                IsSameOrDescendant(dir, Path.Combine(windows, "SysWOW64")) ||
                IsSameOrDescendant(dir, Path.Combine(windows, "Temp")))) ||
            (localAppData is not null && IsSameOrDescendant(dir, Path.Combine(localAppData, "Temp"))))
            return true;

        // Reject shared parent directories themselves (descendants like "Program Files\MyApp" are allowed).
        var programFiles = NormalizeDir(env.ProgramFilesDirectory, env);
        var programFilesX86 = NormalizeDir(env.ProgramFilesX86Directory, env);
        var commonProgramFiles = NormalizeDir(env.CommonProgramFilesDirectory, env);
        var commonProgramFilesX86 = NormalizeDir(env.CommonProgramFilesX86Directory, env);
        var programData = NormalizeDir(env.ProgramDataDirectory, env);
        var roamingAppData = NormalizeDir(env.RoamingAppDataDirectory, env);
        var userProfile = NormalizeDir(env.UserProfileDirectory, env);
        var usersRoot = userProfile is not null ? NormalizeDir(Path.GetDirectoryName(userProfile), env) : null;
        var appDataRoot = userProfile is not null ? Path.Combine(userProfile, "AppData") : null;
        var localPrograms = localAppData is not null ? Path.Combine(localAppData, "Programs") : null;

        return IsSameDir(dir, programFiles) ||
            IsSameDir(dir, programFilesX86) ||
            IsSameDir(dir, commonProgramFiles) ||
            IsSameDir(dir, commonProgramFilesX86) ||
            IsSameDir(dir, programData) ||
            IsSameDir(dir, localAppData) ||
            IsSameDir(dir, localPrograms) ||
            IsSameDir(dir, roamingAppData) ||
            IsSameDir(dir, appDataRoot) ||
            IsSameDir(dir, userProfile) ||
            IsSameDir(dir, usersRoot);
    }

    private static string? NormalizeDir(string? value, DesktopEnvironmentPaths env) =>
        NormalizeLocalPath(value, env) is { } full ? Path.TrimEndingDirectorySeparator(full) : null;

    private static bool IsSameDir(string dir, string? target) =>
        target is not null && IdentityComparer.Equals(dir, target);

    private static bool IsSameOrDescendant(string dir, string? root)
    {
        if (root is null) return false;
        if (IdentityComparer.Equals(dir, root)) return true;
        var prefix = root.EndsWith('\\') ? root : root + "\\";
        return dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ShortcutNameBucket(string targetKey)
    {
        public string TargetKey { get; } = targetKey;
        public bool Ambiguous { get; set; }
        public List<string> UnmatchedShortcutKeys { get; } = [];
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex MultiWhitespace();

    [GeneratedRegex(
        @"(?:" +
            @"\s+\((?:" +
                @"(?:(?:64|32)[- ]?bit|x64|x86|amd64|arm64|win64|win32|edition|user|current user|per-user|all users|machine|system|" +
                @"community|standard|professional|pro|enterprise|home|free|lite|portable|lts|stable|beta|preview|" +
                @"[a-z]{2}-[a-z]{2,4}|[vV]?\d+(?:\.\d+)*)" +
                @"(?:\s+(?:(?:64|32)[- ]?bit|x64|x86|amd64|arm64|win64|win32|edition|user|current user|per-user|all users|machine|system|" +
                @"community|standard|professional|pro|enterprise|home|free|lite|portable|lts|stable|beta|preview|" +
                @"[a-z]{2}-[a-z]{2,4}|[vV]?\d+(?:\.\d+)*)){0,3}" +
            @")\)" +
            @"|" +
            @"(?:\s*[-–—]\s*|\s+)(?:(?:64|32)[- ]?bit|x64|x86|amd64|arm64|win64|win32|lts|edition)" +
            @"|" +
            @"\s+(?:(?:version|ver\.?)\s+)?(?:SP\s*\d+|[vV]?\d+(?:\.\d+)*(?:[-._](?:alpha|beta|rc|preview|pre|dev|lts|windows|win|x64|x86|arm64)\d*(?:\.\d+)*)*)" +
        @")$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingMetadataSuffix();
}
