namespace TileWall.Core.Shell;

public enum MemberContextMenuScope
{
    PinnedWall,
    RecentlyUsed,
    RecentlyAdded,
    FolderGroup,
}

public sealed record MemberContextMenuTarget(
    MemberContextMenuScope Scope,
    bool HasEntry,
    bool EntryExists,
    bool IsPinned,
    bool HasImageGallery = false,
    string? LocalTargetPath = null,
    bool LocalTargetIsDirectory = false,
    bool IsUrl = false,
    string? PackageFamilyName = null,
    bool CanUninstallPackagedApp = false,
    bool IsInstalledDesktopApp = false,
    bool IsRecycleBin = false,
    bool IsRecycleBinFull = false,
    bool IsThisPc = false);

public sealed record MemberContextMenuCapabilities(
    bool CanNextImage,
    bool CanRunAsAdmin,
    bool CanOpenLocation,
    bool CanEmptyRecycleBin,
    bool CanOpenComputerManagement,
    bool CanOpenSystemProperties,
    bool CanOpenAppSettings,
    bool CanUninstallApp,
    bool IsPackagedAppUninstall,
    bool CanResize,
    bool CanEdit,
    bool CanRemove,
    bool CanPinToWall,
    string? AdminUnavailableReasonKey = null,
    bool IsRecycleBin = false);

/// <summary>Pure capability matrix and safe target classifiers for member context menus.</summary>
public static class MemberContextMenuRules
{
    public const string InstalledAppsSettingsUri = "ms-settings:appsfeatures";
    public const string SystemAboutSettingsUri = "ms-settings:about";
    public const string SettingsAppUserModelId = "windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel";
    private const string AppSettingsUriPrefix = "ms-settings:appsfeatures-app?";
    private const string AppSettingsActivationPrefix =
        "page=SettingsPageAppsSizes&target=SystemSettings_StorageSense_HiddenAppAdvancedPageLink&invoke=true&parameter=";
    private const string AppsFolderPrefix = "shell:AppsFolder\\";
    private const string RecycleBinClsid = "{645FF040-5081-101B-9F08-00AA002F954E}";
    private const string ThisPcClsid = "{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe",
        ".bat",
        ".cmd",
        ".com",
        ".msc",
        ".ps1",
        ".vbs",
    };

    public static bool IsExecutablePath(string? path, bool isDirectory = false)
    {
        if (isDirectory || string.IsNullOrWhiteSpace(path)) return false;
        var extension = Path.GetExtension(path.Trim());
        return extension.Length > 0 && ExecutableExtensions.Contains(extension);
    }

    public static bool IsRecycleBinTarget(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        return string.Equals(trimmed, "shell:RecycleBinFolder", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "::" + RecycleBinClsid, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "shell:::" + RecycleBinClsid, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsThisPcTarget(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        return string.Equals(trimmed, "shell:MyComputerFolder", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "::" + ThisPcClsid, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "shell:::" + ThisPcClsid, StringComparison.OrdinalIgnoreCase);
    }

    public static string? TryNormalizePackageFamilyName(string? familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName)) return null;
        var family = familyName.Trim();
        if (family.Length > 255) return null;
        var publisher = family.LastIndexOf('_');
        if (publisher <= 0 || family.Length - publisher - 1 != 13) return null;
        var packageName = family[..publisher];
        var publisherId = family[(publisher + 1)..];
        return packageName.All(IsPackageNameCharacter) && publisherId.All(char.IsAsciiLetterOrDigit)
            ? family : null;
    }

    public static string? TryExtractPackageFamilyName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[AppsFolderPrefix.Length..];

        var separator = trimmed.IndexOf('!');
        if (separator >= 0)
        {
            if (separator == 0 || separator != trimmed.LastIndexOf('!')) return null;
            var appId = trimmed[(separator + 1)..];
            if (appId.Length is < 1 or > 64 || !appId.All(IsApplicationIdCharacter)) return null;
            trimmed = trimmed[..separator];
        }
        return TryNormalizePackageFamilyName(trimmed);
    }

    public static string? TryExtractPackageFamilyNameFromFullName(string? packageFullName)
    {
        if (string.IsNullOrWhiteSpace(packageFullName)) return null;
        var parts = packageFullName.Trim().Split('_');
        if (parts.Length != 5) return null;
        return TryNormalizePackageFamilyName(parts[0] + "_" + parts[4]);
    }

    public static string? TryExtractPackageFamilyNameFromAppsFolderLaunchKey(string? launchKey)
    {
        const string prefix = "apps-folder:";
        if (string.IsNullOrWhiteSpace(launchKey) ||
            !launchKey.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var lengthStart = prefix.Length;
        var colon = launchKey.IndexOf(':', lengthStart);
        if (colon <= lengthStart ||
            !int.TryParse(launchKey.AsSpan(lengthStart, colon - lengthStart), out var length) ||
            length <= 0 || colon + 1 + length > launchKey.Length) return null;
        var appId = launchKey.Substring(colon + 1, length);
        return TryExtractPackageFamilyName(appId);
    }

    public static string? BuildAppSettingsUri(string? packageFamilyName) =>
        TryNormalizePackageFamilyName(packageFamilyName) is { } family
            ? AppSettingsUriPrefix + family : null;

    public static string? BuildAppSettingsActivationArguments(string? packageFamilyName) =>
        TryNormalizePackageFamilyName(packageFamilyName) is { } family
            ? AppSettingsActivationPrefix + family : null;

    public static MemberContextMenuCapabilities Evaluate(MemberContextMenuTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var isPinnedWall = target.Scope == MemberContextMenuScope.PinnedWall;
        var isFolderGroup = target.Scope == MemberContextMenuScope.FolderGroup;
        var hasUsableEntry = target.HasEntry && target.EntryExists;

        var packageFamilyName = hasUsableEntry && !isFolderGroup && !target.IsUrl
            ? TryExtractPackageFamilyName(target.PackageFamilyName)
            : null;
        var isPackagedApp = packageFamilyName is not null;

        // Folder-group entries are concrete files on disk (including .url files), so they retain local file location.
        var hasLocalTarget = hasUsableEntry && !isPackagedApp && (isFolderGroup || !target.IsUrl) &&
            !string.IsNullOrWhiteSpace(target.LocalTargetPath);

        var canRunAsAdmin = hasLocalTarget && !target.IsUrl &&
            IsExecutablePath(target.LocalTargetPath, target.LocalTargetIsDirectory);
        var canOpenLocation = hasLocalTarget;
        var canEmptyRecycleBin = hasUsableEntry && !isFolderGroup && target.IsRecycleBin && target.IsRecycleBinFull;
        var canOpenComputerManagement = hasUsableEntry && !isFolderGroup && target.IsThisPc;
        var canOpenSystemProperties = hasUsableEntry && !isFolderGroup && target.IsThisPc;
        var canOpenAppSettings = isPackagedApp;
        var isPackagedAppUninstall = isPackagedApp && target.CanUninstallPackagedApp;
        var isDesktopAppUninstall = hasLocalTarget && !isFolderGroup && !target.IsUrl &&
            !target.LocalTargetIsDirectory && target.IsInstalledDesktopApp;
        var canUninstallApp = isPackagedAppUninstall || isDesktopAppUninstall;

        var canNextImage = isPinnedWall && target.HasImageGallery;
        var canResize = isPinnedWall;
        var canEdit = isPinnedWall;
        var canRemove = isPinnedWall;
        var canPinToWall = !isPinnedWall && !target.IsPinned;

        string? adminUnavailableReasonKey = null;
        if (!canRunAsAdmin)
        {
            if (!target.HasEntry) adminUnavailableReasonKey = "Wall.NoManagedEntry";
            else if (!target.EntryExists) adminUnavailableReasonKey = "Wall.EntryMissing";
            else adminUnavailableReasonKey = "Wall.AdminNotExecutable";
        }

        return new MemberContextMenuCapabilities(
            CanNextImage: canNextImage,
            CanRunAsAdmin: canRunAsAdmin,
            CanOpenLocation: canOpenLocation,
            CanEmptyRecycleBin: canEmptyRecycleBin,
            CanOpenComputerManagement: canOpenComputerManagement,
            CanOpenSystemProperties: canOpenSystemProperties,
            CanOpenAppSettings: canOpenAppSettings,
            CanUninstallApp: canUninstallApp,
            IsPackagedAppUninstall: isPackagedAppUninstall,
            CanResize: canResize,
            CanEdit: canEdit,
            CanRemove: canRemove,
            CanPinToWall: canPinToWall,
            AdminUnavailableReasonKey: adminUnavailableReasonKey,
            IsRecycleBin: hasUsableEntry && !isFolderGroup && target.IsRecycleBin);
    }

    private static bool IsPackageNameCharacter(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '-';

    private static bool IsApplicationIdCharacter(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_';
}
