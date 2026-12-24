using TileWall.Core.Application;
using Xunit;

namespace TileWall.Core.Tests.Application;

public sealed class RecentDesktopAppRulesTests
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

    private static readonly DesktopEnvironmentPaths TestEnv = new(
        WindowsDirectory: @"C:\Windows",
        SystemDirectory: @"C:\Windows\System32",
        SystemX86Directory: @"C:\Windows\SysWOW64",
        TempDirectory: @"C:\Users\Alice\AppData\Local\Temp",
        ProgramFilesDirectory: @"C:\Program Files",
        ProgramFilesX86Directory: @"C:\Program Files (x86)",
        CommonProgramFilesDirectory: @"C:\Program Files\Common Files",
        CommonProgramFilesX86Directory: @"C:\Program Files (x86)\Common Files",
        ProgramDataDirectory: @"C:\ProgramData",
        LocalAppDataDirectory: @"C:\Users\Alice\AppData\Local",
        RoamingAppDataDirectory: @"C:\Users\Alice\AppData\Roaming",
        UserProfileDirectory: @"C:\Users\Alice",
        ExpandEnvironmentVariables: static value => value
            .Replace("%LOCALAPPDATA%", @"C:\Users\Alice\AppData\Local", StringComparison.OrdinalIgnoreCase)
            .Replace("%ProgramFiles%", @"C:\Program Files", StringComparison.OrdinalIgnoreCase));

    [Theory]
    [InlineData("20261223", 2026, 12, 23)]
    [InlineData("  20260105  ", 2026, 1, 5)]
    public void ParseInstallDateAcceptsStandardYyyyMmDd(string raw, int year, int month, int day)
    {
        Assert.Equal(new DateOnly(year, month, day), RecentDesktopAppRules.ParseInstallDate(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2026-12-23")]
    [InlineData("2026/12/23")]
    [InlineData("20260230")]
    [InlineData("00000000")]
    [InlineData("19891231")]
    [InlineData("21010101")]
    [InlineData("invalid")]
    public void ParseInstallDateRejectsInvalidValues(string? raw)
    {
        Assert.Null(RecentDesktopAppRules.ParseInstallDate(raw));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\MyApp\\unins000.exe\" /SILENT", @"C:\Program Files\MyApp")]
    [InlineData("C:\\Program Files (x86)\\My Company\\My App\\uninstall.exe /S", @"C:\Program Files (x86)\My Company\My App")]
    [InlineData("\"C:\\Users\\Alice\\AppData\\Local\\Programs\\Clash Verge\\Uninstall Clash Verge.exe\" /currentuser", @"C:\Users\Alice\AppData\Local\Programs\Clash Verge")]
    [InlineData("\"C:\\Users\\Alice\\AppData\\Local\\Discord\\Update.exe\" --uninstall", @"C:\Users\Alice\AppData\Local\Discord")]
    [InlineData("D:\\Tools\\Everything\\Uninstall.exe", @"D:\Tools\Everything")]
    [InlineData("\"%LOCALAPPDATA%\\Programs\\Obsidian\\Uninstall Obsidian.exe\" /S", @"C:\Users\Alice\AppData\Local\Programs\Obsidian")]
    [InlineData("C:/Program Files/Git/unins000.exe /VERYSILENT", @"C:\Program Files\Git")]
    [InlineData("C:\\Apps\\folder.exe\\MyApp\\unins000.exe /S", @"C:\Apps\folder.exe\MyApp")]
    public void ExtractUninstallDirectoryHandlesQuotedAndUnquotedInstallers(string command, string expected)
    {
        Assert.Equal(expected, RecentDesktopAppRules.ExtractUninstallDirectoryFromCommand(command, TestEnv));
    }

    [Fact]
    public void ExtractUninstallDirectoryFallsBackToQuietUninstallString()
    {
        var directory = RecentDesktopAppRules.ExtractUninstallDirectory(
            "MsiExec.exe /I{11111111-2222-3333-4444-555555555555}",
            "\"C:\\Program Files\\NSISApp\\uninstall.exe\" /S",
            TestEnv);

        Assert.Equal(@"C:\Program Files\NSISApp", directory);
    }

    [Theory]
    [InlineData("MsiExec.exe /X{11111111-2222-3333-4444-555555555555}")]
    [InlineData("\"C:\\Windows\\System32\\msiexec.exe\" /X{11111111-2222-3333-4444-555555555555}")]
    [InlineData("\"C:\\Windows\\System32\\cmd.exe\" /c \"C:\\Program Files\\MyApp\\unins000.exe\"")]
    [InlineData("\"C:\\Program Files\\Custom\\cmd.exe\" /c cleanup.bat")]
    [InlineData("\"C:\\Windows\\System32\\rundll32.exe\" \"C:\\Program Files\\MyApp\\setup.dll\",Uninstall")]
    [InlineData("\"C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -File remove.ps1")]
    [InlineData("\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -File remove.ps1")]
    [InlineData("\"C:\\Windows\\System32\\wscript.exe\" uninstall.vbs")]
    [InlineData("\"C:\\Windows\\System32\\cscript.exe\" uninstall.js")]
    [InlineData("\"C:\\Windows\\MyApp\\unins000.exe\"")]
    [InlineData("\"C:\\Windows\\System32\\MyApp\\unins000.exe\"")]
    [InlineData("\"C:\\Windows\\SysWOW64\\MyApp\\unins000.exe\"")]
    [InlineData("\"C:\\Windows\\Temp\\MyApp\\unins000.exe\"")]
    [InlineData("\"C:\\Users\\Alice\\AppData\\Local\\Temp\\MyApp\\unins000.exe\"")]
    [InlineData("\"C:\\unins000.exe\"")]
    [InlineData("\"D:\\unins000.exe\"")]
    [InlineData("\"C:\\Program Files\\unins000.exe\"")]
    [InlineData("\"C:\\Program Files (x86)\\unins000.exe\"")]
    [InlineData("\"C:\\Program Files\\MyApp\\..\\unins000.exe\"")]
    [InlineData("\"C:\\ProgramData\\unins000.exe\"")]
    [InlineData("\"C:\\Users\\Alice\\AppData\\Local\\unins000.exe\"")]
    [InlineData("\"C:\\Users\\Alice\\AppData\\Local\\Programs\\unins000.exe\"")]
    [InlineData("\"C:\\Users\\Alice\\AppData\\Roaming\\unins000.exe\"")]
    [InlineData("\"C:\\Users\\Alice\\unins000.exe\"")]
    [InlineData("\\\\server\\share\\MyApp\\unins000.exe")]
    [InlineData("unins000.exe /S")]
    [InlineData("\"C:\\Program Files\\MyApp\\uninstall.bat\"")]
    public void ExtractUninstallDirectoryRejectsUnsafeLaunchersAndSharedDirectories(string command)
    {
        Assert.Null(RecentDesktopAppRules.ExtractUninstallDirectoryFromCommand(command, TestEnv));
    }

    [Theory]
    [InlineData("7-Zip 24.09 (x64)", "7-Zip")]
    [InlineData("7-Zip 24.09 (x64 edition)", "7-Zip")]
    [InlineData("Git version 2.47.1.windows.1", "Git")]
    [InlineData("Visual Studio Code (User)", "Visual Studio Code")]
    [InlineData("Notepad++ (64-bit x64)", "Notepad++")]
    [InlineData("Mozilla Firefox (x64 zh-CN)", "Mozilla Firefox")]
    [InlineData("PotPlayer-64 bit", "PotPlayer")]
    [InlineData("Blender 4.3.0 LTS", "Blender")]
    [InlineData("FooApp v2.1.0-beta.1 (ARM64)", "FooApp")]
    [InlineData("微信 3.9.12 (64-bit)", "微信")]
    [InlineData("Node.js", "Node.js")]
    [InlineData("Microsoft Edge WebView2 Runtime", "Microsoft Edge WebView2 Runtime")]
    public void NormalizeProductNameStripsTrailingVersionArchAndEditionSuffixes(string raw, string expected)
    {
        Assert.Equal(expected, RecentDesktopAppRules.NormalizeProductName(raw));
    }

    [Fact]
    public void MatchPathFollowsPriorityChainAndRejectsAmbiguousUninstallDirectories()
    {
        var regs = new[]
        {
            new DesktopRegistrationDescriptor("reg-exact", "Exact App",
                @"C:\Program Files\Suite\AppA\app.exe", @"C:\Program Files\Suite", null, false),
            new DesktopRegistrationDescriptor("reg-install", "Install App",
                null, @"C:\Program Files\Suite\AppB", null, false),
            new DesktopRegistrationDescriptor("reg-inno", "Inno App",
                null, null, @"C:\Users\Alice\AppData\Local\Programs\InnoApp", false),
            new DesktopRegistrationDescriptor("reg-inno-patch", "Inno App Patch",
                null, null, @"C:\Users\Alice\AppData\Local\Programs\InnoApp", true),
            new DesktopRegistrationDescriptor("reg-shared-1", "Shared One",
                null, null, @"C:\Tools\SharedSuite", false),
            new DesktopRegistrationDescriptor("reg-shared-2", "Shared Two",
                null, null, @"C:\Tools\SharedSuite", false),
        };

        var index = RecentDesktopAppRules.CreatePathIndex(regs);

        // Tier 1 beats Tier 2
        Assert.Equal("reg-exact", RecentDesktopAppRules.MatchPath(index, @"C:\Program Files\Suite\AppA\app.exe"));
        // Tier 2 matches nested executable under InstallLocation
        Assert.Equal("reg-install", RecentDesktopAppRules.MatchPath(index, @"C:\Program Files\Suite\AppB\bin\run.exe"));
        // Tier 3 matches Inno/NSIS/Electron when DisplayIcon & InstallLocation are missing; patch does not cause ambiguity
        Assert.Equal("reg-inno", RecentDesktopAppRules.MatchPath(index, @"C:\Users\Alice\AppData\Local\Programs\InnoApp\bin\inno.exe"));
        // Tier 3 rejects ambiguous UninstallDirectory shared by two non-patch registrations
        Assert.Null(RecentDesktopAppRules.MatchPath(index, @"C:\Tools\SharedSuite\one.exe"));
    }

    [Fact]
    public void MatchUnmatchedByUniqueNameMatchesGloballyUnambiguousAndRejectsAmbiguity()
    {
        var regs = new[]
        {
            new DesktopRegistrationDescriptor("reg-fastcopy", "FastCopy 5.7.1 (x64)", null, null, null, false),
            new DesktopRegistrationDescriptor("reg-fastcopy-patch", "FastCopy 5.7.1 (x64)", null, null, null, true),
            new DesktopRegistrationDescriptor("reg-py312", "Python 3.12.1 (64-bit)", null, null, null, false),
            new DesktopRegistrationDescriptor("reg-py313", "Python 3.13.0 (64-bit)", null, null, null, false),
            new DesktopRegistrationDescriptor("reg-foobar", "FooBar 2.0", null, null, null, false),
            new DesktopRegistrationDescriptor("reg-already", "AlreadyMatched 1.0", null, null, null, false),
            new DesktopRegistrationDescriptor("reg-claimed", "ClaimedApp 1.0", null, null, null, false),
        };

        var shortcuts = new[]
        {
            // Two shortcuts (user + common Start Menu) with identical TargetKey -> still unambiguous
            new DesktopShortcutDescriptor("lnk-fastcopy-user", "FastCopy", @"D:\Tools\FastCopy\FastCopy.exe", "target:fastcopy"),
            new DesktopShortcutDescriptor("lnk-fastcopy-common", "FastCopy (x64)", @"D:\Tools\FastCopy\FastCopy.exe", "target:fastcopy"),
            // Ambiguous registrations ("Python")
            new DesktopShortcutDescriptor("lnk-python", "Python", @"C:\Python313\python.exe", "target:python"),
            // Ambiguous shortcuts ("FooBar" pointing to two different targets)
            new DesktopShortcutDescriptor("lnk-foobar-a", "FooBar", @"C:\FooBar\foo.exe", "target:foo-a"),
            new DesktopShortcutDescriptor("lnk-foobar-b", "FooBar (64-bit)", @"C:\FooBar64\foo64.exe", "target:foo-b"),
            // Already matched registration
            new DesktopShortcutDescriptor("lnk-already", "AlreadyMatched", @"C:\Already\app.exe", "target:already"),
            // Target already claimed by another matched shortcut
            new DesktopShortcutDescriptor("lnk-claimed", "ClaimedApp", @"C:\Claimed\app.exe", "target:claimed"),
        };

        var matches = RecentDesktopAppRules.MatchUnmatchedByUniqueName(
            regs,
            matchedRegistrationKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "reg-already" },
            allEligibleShortcuts: shortcuts,
            matchedShortcutKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            claimedTargetKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "target:claimed" });

        Assert.Equal(2, matches.Count);
        Assert.Equal("reg-fastcopy", matches["lnk-fastcopy-user"]);
        Assert.Equal("reg-fastcopy", matches["lnk-fastcopy-common"]);
        Assert.False(matches.ContainsKey("lnk-python"));
        Assert.False(matches.ContainsKey("lnk-foobar-a"));
        Assert.False(matches.ContainsKey("lnk-foobar-b"));
        Assert.False(matches.ContainsKey("lnk-already"));
        Assert.False(matches.ContainsKey("lnk-claimed"));
    }

    [Fact]
    public void ResolveRecentAtPrefersInstallDateAndRefinesWithSameLocalDayPrecision()
    {
        var utcPlus8 = TimeSpan.FromHours(8);
        // Now is 2026-12-23 17:00+08:00 (09:00Z)
        var installDate = new DateOnly(2026, 12, 20);
        var expectedLocalMidnightUtc = new DateTimeOffset(2026, 12, 20, 0, 0, 0, utcPlus8).ToUniversalTime();

        // InstallDate alone -> local midnight UTC
        var dateOnlyInput = new DesktopRecencyInput(
            IsPatch: false, InstallDate: installDate, LastWriteUtc: null, MsiCompletionTime: null);
        Assert.Equal(expectedLocalMidnightUtc,
            RecentDesktopAppRules.ResolveRecentAt(dateOnlyInput, Now, Retention, utcPlus8));

        // LastWriteUtc on a different local calendar day does NOT overwrite InstallDate
        var differentDayWrite = new DateTimeOffset(2026, 12, 22, 15, 0, 0, utcPlus8).ToUniversalTime();
        Assert.Equal(expectedLocalMidnightUtc,
            RecentDesktopAppRules.ResolveRecentAt(dateOnlyInput with { LastWriteUtc = differentDayWrite }, Now, Retention, utcPlus8));

        // LastWriteUtc on the exact same local calendar day refines precision for intra-day ordering
        var sameDayWrite = new DateTimeOffset(2026, 12, 20, 14, 30, 15, utcPlus8).ToUniversalTime();
        Assert.Equal(sameDayWrite,
            RecentDesktopAppRules.ResolveRecentAt(dateOnlyInput with { LastWriteUtc = sameDayWrite }, Now, Retention, utcPlus8));

        // Timezone boundary: 2026-12-23 00:30+08:00 == 2026-12-22 16:30Z matches local InstallDate 2026-12-23
        var midnightWrite = new DateTimeOffset(2026, 12, 22, 16, 30, 0, TimeSpan.Zero);
        var localToday = new DesktopRecencyInput(
            IsPatch: false, InstallDate: new DateOnly(2026, 12, 23), LastWriteUtc: midnightWrite, MsiCompletionTime: null);
        Assert.Equal(midnightWrite,
            RecentDesktopAppRules.ResolveRecentAt(localToday, Now, Retention, utcPlus8));

        // Same-day LastWriteUtc in the future is ignored; falls back to valid local midnight UTC
        var futureSameDayWrite = Now.AddHours(2);
        var localTodayFuture = localToday with { LastWriteUtc = futureSameDayWrite };
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 0, 0, 0, utcPlus8).ToUniversalTime(),
            RecentDesktopAppRules.ResolveRecentAt(localTodayFuture, Now, Retention, utcPlus8));
    }

    [Fact]
    public void ResolveRecentAtFallsBackToLastWriteUtcWhenInstallDateMissingAndRejectsInvalidRanges()
    {
        var twoDaysAgo = Now.AddDays(-2);

        // Missing InstallDate (NSIS/Electron/Inno apps) falls back directly to Uninstall subkey LastWriteUtc
        var fallback = new DesktopRecencyInput(
            IsPatch: false, InstallDate: null, LastWriteUtc: twoDaysAgo, MsiCompletionTime: null);
        Assert.Equal(twoDaysAgo, RecentDesktopAppRules.ResolveRecentAt(fallback, Now, Retention, TimeSpan.Zero));

        // Future LastWriteUtc rejected
        Assert.Null(RecentDesktopAppRules.ResolveRecentAt(fallback with { LastWriteUtc = Now.AddMinutes(5) },
            Now, Retention, TimeSpan.Zero));

        // Future InstallDate rejected
        Assert.Null(RecentDesktopAppRules.ResolveRecentAt(
            new DesktopRecencyInput(IsPatch: false, InstallDate: new DateOnly(2026, 12, 24), LastWriteUtc: null, MsiCompletionTime: null),
            Now, Retention, TimeSpan.Zero));

        // Expired LastWriteUtc rejected
        Assert.Null(RecentDesktopAppRules.ResolveRecentAt(fallback with { LastWriteUtc = Now - Retention },
            Now, Retention, TimeSpan.Zero));

        // Expired InstallDate rejected
        Assert.Null(RecentDesktopAppRules.ResolveRecentAt(
            new DesktopRecencyInput(IsPatch: false, InstallDate: new DateOnly(2026, 11, 20), LastWriteUtc: null, MsiCompletionTime: null),
            Now, Retention, TimeSpan.Zero));

        // Both missing -> null
        Assert.Null(RecentDesktopAppRules.ResolveRecentAt(
            new DesktopRecencyInput(IsPatch: false, InstallDate: null, LastWriteUtc: null, MsiCompletionTime: null),
            Now, Retention, TimeSpan.Zero));
    }

    [Fact]
    public void ResolveRecentAtHandlesMsiCompletionTimeAndAlwaysExcludesPatches()
    {
        var installDate = new DateOnly(2026, 12, 10);
        var msiSameDay = new DateTimeOffset(2026, 12, 10, 11, 15, 0, TimeSpan.Zero);
        var msiUpgradeLater = new DateTimeOffset(2026, 12, 22, 8, 45, 0, TimeSpan.Zero);

        // MSI completion time refines same-day InstallDate
        var msiSameDayInput = new DesktopRecencyInput(
            IsPatch: false, InstallDate: installDate, LastWriteUtc: null, MsiCompletionTime: msiSameDay);
        Assert.Equal(msiSameDay,
            RecentDesktopAppRules.ResolveRecentAt(msiSameDayInput, Now, Retention, TimeSpan.Zero));

        // Newer in-window MSI completion time (e.g. upgrade) wins over older InstallDate
        var msiUpgradeInput = msiSameDayInput with { MsiCompletionTime = msiUpgradeLater };
        Assert.Equal(msiUpgradeLater,
            RecentDesktopAppRules.ResolveRecentAt(msiUpgradeInput, Now, Retention, TimeSpan.Zero));

        // Future MSI completion time is ignored
        var futureMsiInput = msiSameDayInput with { MsiCompletionTime = Now.AddMinutes(30) };
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero),
            RecentDesktopAppRules.ResolveRecentAt(futureMsiInput, Now, Retention, TimeSpan.Zero));

        // Patches are always excluded regardless of timestamps
        var patchInput = new DesktopRecencyInput(
            IsPatch: true, InstallDate: new DateOnly(2026, 12, 23), LastWriteUtc: Now.AddMinutes(-5), MsiCompletionTime: Now.AddMinutes(-2));
        Assert.Null(RecentDesktopAppRules.ResolveRecentAt(patchInput, Now, Retention, TimeSpan.Zero));
    }
}
