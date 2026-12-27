using TileWall.Core.Entries;
using TileWall.Core.Settings;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Settings;

public sealed class MemberContextMenuRulesTests
{
    [Fact]
    public void ExistingContextMenuActionBitsStayStableAndNewBitsDoNotOverlap()
    {
        Assert.Equal(0ul, (ulong)WallContextMenuActions.None);
        Assert.Equal(1ul << 0, (ulong)WallContextMenuActions.NewTile);
        Assert.Equal(1ul << 1, (ulong)WallContextMenuActions.AddComponent);
        Assert.Equal(1ul << 2, (ulong)WallContextMenuActions.NewClock);
        Assert.Equal(1ul << 3, (ulong)WallContextMenuActions.Import);
        Assert.Equal(1ul << 4, (ulong)WallContextMenuActions.Settings);
        Assert.Equal(1ul << 5, (ulong)WallContextMenuActions.NextImage);
        Assert.Equal(1ul << 7, (ulong)WallContextMenuActions.Admin);
        Assert.Equal(1ul << 8, (ulong)WallContextMenuActions.Location);
        Assert.Equal(1ul << 9, (ulong)WallContextMenuActions.Size);
        Assert.Equal(1ul << 14, (ulong)WallContextMenuActions.Edit);
        Assert.Equal(1ul << 15, (ulong)WallContextMenuActions.Remove);
        Assert.Equal(1ul << 16, (ulong)WallContextMenuActions.MenuHidden);
        Assert.Equal(1ul << 32, (ulong)WallContextMenuActions.PinToWall);
        Assert.Equal(1ul << 33, (ulong)WallContextMenuActions.NewRecentlyAddedGroup);
        Assert.Equal(1ul << 34, (ulong)WallContextMenuActions.RemoveRecentlyAddedGroup);
        Assert.Equal(1ul << 35, (ulong)WallContextMenuActions.EditAutomaticGroup);

        Assert.Equal(1ul << 36, (ulong)WallContextMenuActions.NewFolderGroup);
        Assert.Equal(1ul << 37, (ulong)WallContextMenuActions.SpecialActions);
        Assert.Equal(1ul << 38, (ulong)WallContextMenuActions.AppSettings);
        Assert.Equal(1ul << 39, (ulong)WallContextMenuActions.UninstallApp);
        Assert.Equal(1ul << 40, (ulong)WallContextMenuActions.EmptyRecycleBin);
        Assert.Equal(1ul << 41, (ulong)WallContextMenuActions.ComputerManagement);
        Assert.Equal(1ul << 42, (ulong)WallContextMenuActions.SystemProperties);
        Assert.Equal(1ul << 44, (ulong)WallContextMenuActions.AddLiveTileApp);

        var assigned = new HashSet<ulong>();
        foreach (var value in Enum.GetValues<WallContextMenuActions>())
        {
            var raw = (ulong)value;
            if (raw == 0) continue;
            Assert.Equal(0ul, raw & (raw - 1));
            Assert.True(assigned.Add(raw), $"Duplicate bitmask value for {value}.");
        }
    }

    [Fact]
    public void LegacyHiddenMemberMenuActionsKeepNewActionsVisibleByDefault()
    {
        var legacyHidden = WallContextMenuActions.Admin | WallContextMenuActions.Location;
        var snapshot = UserDataSnapshotJson.Prepare(WallDocument.Empty(1, 4) with
        {
            Settings = new() { HiddenMemberMenuActions = legacyHidden },
        });
        var restored = UserDataSnapshotJson.Read(snapshot.Manifest, name => snapshot.Files[name],
            _ => throw new InvalidOperationException());

        Assert.Equal(legacyHidden, restored.Settings.HiddenMemberMenuActions);
        Assert.Equal(WallContextMenuActions.None, restored.Settings.HiddenMemberMenuActions & WallContextMenuActions.SpecialActions);
        Assert.Equal(WallContextMenuActions.None, restored.Settings.HiddenMemberMenuActions & WallContextMenuActions.AppSettings);
        Assert.Equal(WallContextMenuActions.None, restored.Settings.HiddenMemberMenuActions & WallContextMenuActions.UninstallApp);
        Assert.Equal(WallContextMenuActions.None, restored.Settings.HiddenMemberMenuActions & WallContextMenuActions.EmptyRecycleBin);
        Assert.Equal(WallContextMenuActions.None, restored.Settings.HiddenMemberMenuActions & WallContextMenuActions.ComputerManagement);
        Assert.Equal(WallContextMenuActions.None, restored.Settings.HiddenMemberMenuActions & WallContextMenuActions.SystemProperties);
    }

    [Fact]
    public void PinnedExeShortcutOnlyShowsUninstallWhenRegisteredInstalledApp()
    {
        var portable = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.PinnedWall,
            HasEntry: true,
            EntryExists: true,
            IsPinned: true,
            HasImageGallery: true,
            LocalTargetPath: @"C:\Portable\demo.exe",
            IsInstalledDesktopApp: false));

        Assert.True(portable.CanNextImage);
        Assert.True(portable.CanRunAsAdmin);
        Assert.True(portable.CanOpenLocation);
        Assert.False(portable.CanUninstallApp);
        Assert.False(portable.IsPackagedAppUninstall);

        var installed = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.PinnedWall,
            HasEntry: true,
            EntryExists: true,
            IsPinned: true,
            LocalTargetPath: @"C:\Program Files\Demo\demo.exe",
            IsInstalledDesktopApp: true));

        Assert.True(installed.CanRunAsAdmin);
        Assert.True(installed.CanOpenLocation);
        Assert.True(installed.CanUninstallApp);
        Assert.False(installed.IsPackagedAppUninstall);
        Assert.False(installed.CanOpenAppSettings);
    }

    [Theory]
    [InlineData(@"C:\Tools\run.bat")]
    [InlineData(@"C:\Tools\run.cmd")]
    [InlineData(@"C:\Tools\legacy.com")]
    [InlineData(@"C:\Windows\System32\services.msc")]
    [InlineData(@"C:\Tools\script.ps1")]
    [InlineData(@"C:\Tools\script.vbs")]
    public void ExecutableScriptsAllowAdminAndLocation(string path)
    {
        var caps = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.PinnedWall,
            HasEntry: true,
            EntryExists: true,
            IsPinned: true,
            LocalTargetPath: path));

        Assert.True(caps.CanRunAsAdmin);
        Assert.True(caps.CanOpenLocation);
        Assert.False(caps.CanOpenAppSettings);
        Assert.False(caps.CanUninstallApp);
    }

    [Fact]
    public void PackagedMsixAppRespectsRemovabilityForUninstall()
    {
        var removable = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.PinnedWall,
            HasEntry: true,
            EntryExists: true,
            IsPinned: true,
            PackageFamilyName: @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App",
            CanUninstallPackagedApp: true));

        Assert.False(removable.CanNextImage);
        Assert.False(removable.CanRunAsAdmin);
        Assert.False(removable.CanOpenLocation);
        Assert.False(removable.CanEmptyRecycleBin);
        Assert.False(removable.CanOpenComputerManagement);
        Assert.False(removable.CanOpenSystemProperties);
        Assert.True(removable.CanOpenAppSettings);
        Assert.True(removable.CanUninstallApp);
        Assert.True(removable.IsPackagedAppUninstall);

        var inbox = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.PinnedWall,
            HasEntry: true,
            EntryExists: true,
            IsPinned: true,
            PackageFamilyName: @"shell:AppsFolder\Microsoft.WindowsStore_8wekyb3d8bbwe!App",
            CanUninstallPackagedApp: false));

        Assert.True(inbox.CanOpenAppSettings);
        Assert.False(inbox.CanUninstallApp);
        Assert.False(inbox.IsPackagedAppUninstall);
    }

    [Fact]
    public void RecycleBinAndThisPcEnableDedicatedSystemActions()
    {
        Assert.True(MemberContextMenuRules.IsRecycleBinTarget("shell:RecycleBinFolder"));
        Assert.True(MemberContextMenuRules.IsRecycleBinTarget("::{645FF040-5081-101B-9F08-00AA002F954E}"));
        Assert.True(MemberContextMenuRules.IsThisPcTarget("shell:MyComputerFolder"));
        Assert.True(MemberContextMenuRules.IsThisPcTarget("shell:::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"));

        var fullBin = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.PinnedWall,
            HasEntry: true,
            EntryExists: true,
            IsPinned: true,
            IsRecycleBin: true,
            IsRecycleBinFull: true));
        Assert.True(fullBin.IsRecycleBin);
        Assert.True(fullBin.CanEmptyRecycleBin);
        Assert.False(fullBin.CanOpenComputerManagement);
        Assert.False(fullBin.CanRunAsAdmin);
        Assert.False(fullBin.CanOpenLocation);

        var emptyBin = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.PinnedWall,
            HasEntry: true,
            EntryExists: true,
            IsPinned: true,
            IsRecycleBin: true,
            IsRecycleBinFull: false));
        Assert.True(emptyBin.IsRecycleBin);
        Assert.False(emptyBin.CanEmptyRecycleBin);

        var thisPc = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.PinnedWall,
            HasEntry: true,
            EntryExists: true,
            IsPinned: true,
            IsThisPc: true));
        Assert.True(thisPc.CanOpenComputerManagement);
        Assert.True(thisPc.CanOpenSystemProperties);
        Assert.False(thisPc.CanEmptyRecycleBin);
        Assert.False(thisPc.CanRunAsAdmin);
        Assert.False(thisPc.CanOpenLocation);
    }

    [Fact]
    public void LocalFolderAndDocumentsEnableLocationOnly()
    {
        var folderCaps = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.PinnedWall,
            HasEntry: true,
            EntryExists: true,
            IsPinned: true,
            LocalTargetPath: @"C:\Users\Admin\Documents",
            LocalTargetIsDirectory: true));

        Assert.False(folderCaps.CanRunAsAdmin);
        Assert.True(folderCaps.CanOpenLocation);
        Assert.False(folderCaps.CanOpenAppSettings);
        Assert.False(folderCaps.CanUninstallApp);

        var docCaps = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.PinnedWall,
            HasEntry: true,
            EntryExists: true,
            IsPinned: true,
            LocalTargetPath: @"C:\Users\Admin\notes.txt"));

        Assert.False(docCaps.CanRunAsAdmin);
        Assert.True(docCaps.CanOpenLocation);
        Assert.False(docCaps.CanUninstallApp);
    }

    [Fact]
    public void HttpUrlDisablesTargetActionsWhileKeepingTileManagement()
    {
        var caps = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.PinnedWall,
            HasEntry: true,
            EntryExists: true,
            IsPinned: true,
            IsUrl: true));

        Assert.False(caps.CanRunAsAdmin);
        Assert.False(caps.CanOpenLocation);
        Assert.False(caps.CanEmptyRecycleBin);
        Assert.False(caps.CanOpenComputerManagement);
        Assert.False(caps.CanOpenAppSettings);
        Assert.False(caps.CanUninstallApp);
        Assert.True(caps.CanResize);
        Assert.True(caps.CanEdit);
        Assert.True(caps.CanRemove);
    }

    [Fact]
    public void FolderGroupAllowsLocationEvenForLocalUrlFilesAndDisablesManagement()
    {
        var exeCaps = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.FolderGroup,
            HasEntry: true,
            EntryExists: true,
            IsPinned: false,
            LocalTargetPath: @"D:\Tools\portable.exe"));

        Assert.True(exeCaps.CanRunAsAdmin);
        Assert.True(exeCaps.CanOpenLocation);
        Assert.False(exeCaps.CanOpenAppSettings);
        Assert.False(exeCaps.CanUninstallApp);
        Assert.True(exeCaps.CanPinToWall);
        Assert.False(exeCaps.CanResize);
        Assert.False(exeCaps.CanEdit);
        Assert.False(exeCaps.CanRemove);

        var urlFileCaps = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.FolderGroup,
            HasEntry: true,
            EntryExists: true,
            IsPinned: false,
            LocalTargetPath: @"C:\Users\Admin\Desktop\Game.url",
            IsUrl: true));

        Assert.False(urlFileCaps.CanRunAsAdmin);
        Assert.True(urlFileCaps.CanOpenLocation);
        Assert.True(urlFileCaps.CanPinToWall);
    }

    [Fact]
    public void RecentlyAddedSupportsMsixUninstallAndDesktopPinning()
    {
        var desktopCaps = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.RecentlyAdded,
            HasEntry: true,
            EntryExists: true,
            IsPinned: false,
            LocalTargetPath: @"C:\Program Files\Tool\tool.exe"));

        Assert.True(desktopCaps.CanRunAsAdmin);
        Assert.True(desktopCaps.CanOpenLocation);
        Assert.False(desktopCaps.CanUninstallApp);
        Assert.True(desktopCaps.CanPinToWall);

        var msixCaps = MemberContextMenuRules.Evaluate(new MemberContextMenuTarget(
            Scope: MemberContextMenuScope.RecentlyAdded,
            HasEntry: true,
            EntryExists: true,
            IsPinned: false,
            PackageFamilyName: "Microsoft.Paint_8wekyb3d8bbwe!App",
            CanUninstallPackagedApp: true));

        Assert.False(msixCaps.CanRunAsAdmin);
        Assert.False(msixCaps.CanOpenLocation);
        Assert.True(msixCaps.CanOpenAppSettings);
        Assert.True(msixCaps.CanUninstallApp);
        Assert.True(msixCaps.CanPinToWall);
    }

    [Fact]
    public void PackageFamilyNameAndAppSettingsUriParsingRejectsMalformedValues()
    {
        Assert.Equal("Microsoft.WindowsCalculator_8wekyb3d8bbwe",
            MemberContextMenuRules.TryExtractPackageFamilyName(@"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"));
        Assert.Equal("Microsoft.WindowsCalculator_8wekyb3d8bbwe",
            MemberContextMenuRules.TryExtractPackageFamilyNameFromFullName("Microsoft.WindowsCalculator_11.2405.2.0_x64__8wekyb3d8bbwe"));

        var appsFolderKey = LaunchIdentityService.Key("apps-folder",
            "MICROSOFT.WINDOWSCALCULATOR_8WEKYB3D8BBWE!APP", "", "");
        Assert.Equal("MICROSOFT.WINDOWSCALCULATOR_8WEKYB3D8BBWE",
            MemberContextMenuRules.TryExtractPackageFamilyNameFromAppsFolderLaunchKey(appsFolderKey));

        Assert.Equal("ms-settings:appsfeatures-app?Microsoft.WindowsCalculator_8wekyb3d8bbwe",
            MemberContextMenuRules.BuildAppSettingsUri("Microsoft.WindowsCalculator_8wekyb3d8bbwe"));
        Assert.Equal(
            "page=SettingsPageAppsSizes&target=SystemSettings_StorageSense_HiddenAppAdvancedPageLink&invoke=true&parameter=Microsoft.WindowsCalculator_8wekyb3d8bbwe",
            MemberContextMenuRules.BuildAppSettingsActivationArguments("Microsoft.WindowsCalculator_8wekyb3d8bbwe"));

        Assert.Null(MemberContextMenuRules.TryExtractPackageFamilyName(@"C:\Windows\notepad.exe"));
        Assert.Null(MemberContextMenuRules.TryExtractPackageFamilyName(@"shell:AppsFolder\{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\notepad.exe"));
        Assert.Null(MemberContextMenuRules.TryExtractPackageFamilyName(@"shell:AppsFolder\Microsoft.Calc_8wekyb3d8bbwe!App&evil=1"));
        Assert.Null(MemberContextMenuRules.BuildAppSettingsUri("invalid_short"));
        Assert.Null(MemberContextMenuRules.BuildAppSettingsActivationArguments("invalid_short"));
    }
}
